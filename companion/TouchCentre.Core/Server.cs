    using System.Globalization;
    using System.Net;
    using System.Net.NetworkInformation;
    using System.Net.Sockets;
    using System.Text;
    using System.Security.Cryptography;

    namespace TouchCentre.Core;

    /// <summary>Discovery responder and session server. See docs/protocol.md.</summary>
    public sealed class TouchServer : IAsyncDisposable
    {
        private const int MaxLine = 512;
        private const int MaxProfileBase64Chars = 1_400_000; // ~1 MB decoded JSON
        private const int MaxConnections = 4;
        private const int MaxPinAttempts = 3;
        private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(3);

        private readonly InputController _controller;
        private readonly PairingManager _pairing;
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Task> _tasks = [];
        private readonly object _gate = new();

        private AppConfig _config;
        private string _profileName = "Default";
        private bool _darkTheme = true;
        private TcpListener? _listener;
        private UdpClient? _discovery;
        private Session? _active;
        private int _connections;
        private volatile bool _keyboardOpen;

        /// <summary>Name of the connected console, or null when none is connected.</summary>
        public event Action<string?>? ClientChanged;

        public event Action<string>? Error;

        /// <summary>Connection diagnostics. Never contains tokens, PINs or input.</summary>
        public event Action<string>? Log;

        public event Action<int>? PageRequested;
        public event Action<int>? ProfileRequested;
        public event Action<string>? ProfilesReceived;
        public int Port { get; private set; }
        public string? SessionToken { get; set; }
        

        public TouchServer(InputController controller, PairingManager pairing, AppConfig config)
        {
            _controller = controller;
            _pairing = pairing;
            _config = config.Clone().Normalize();
            _controller.Error += message => Error?.Invoke(message);
        }

        /// <summary>Port 0 picks a free port, which the tests use.</summary>
        public void Start(int port, bool enableDiscovery = true)
        {
            _listener = new TcpListener(IPAddress.Any, port);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _tasks.Add(AcceptAsync(_listener));
            _tasks.Add(TickAsync());

            if (!enableDiscovery) return;
            try
            {
                // Consoles always search on the default port; the reply carries the real one.
                _discovery = new UdpClient(new IPEndPoint(IPAddress.Any, AppConfig.DefaultPort));
                _tasks.Add(DiscoverAsync(_discovery));
            }
            catch (SocketException e)
            {
                Error?.Invoke($"Automatic discovery is unavailable ({e.Message}). Enter the IP address on the 3DS instead.");
            }
        }

        public void UpdateConfig(AppConfig config, string? profileName = null, bool? darkTheme = null)
        {
            var copy = config.Clone().Normalize();
            _controller.UpdateConfig(copy);
            Session? active;
            lock (_gate)
            {
                _config = copy;
                if (profileName is not null) _profileName = profileName;
                if (darkTheme is { } dark) _darkTheme = dark;
                active = _active;
            }

            if (active is not null) _ = SendLayoutAsync(active);
        }

        public void DisconnectClient()
        {
            lock (_gate) _active?.Close();
        }

        public void RequestProfilesFromConsole()
        {
            Session? active;
            lock (_gate) active = _active;
            if (active is not null) _ = SendSafeAsync(active, "PLOAD\n");
        }

        public void SaveProfilesToConsole(string json)
        {
            Session? active;
            lock (_gate) active = _active;
            if (active is null) return;

            var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
            var sb = new StringBuilder("PSAVE_BEGIN\n");
            for (var i = 0; i < b64.Length; i += 160)
            {
                var len = Math.Min(160, b64.Length - i);
                sb.Append("PSAVE_CHUNK ").Append(b64, i, len).Append('\n');
            }
            sb.Append("PSAVE_END\n");
            _ = SendSafeAsync(active, sb.ToString());
        }

        private static async Task SendSafeAsync(Session session, string payload)
        {
            try { await session.SendAsync(payload, WriteTimeout); }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                session.Close();
            }
        }

        public static IEnumerable<string> LocalAddresses() =>
            NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                // Adapters with a gateway first: virtual machine adapters usually have none.
                .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Count > 0)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && IsLocal(a) && !a.ToString().StartsWith("169.254."))
                .Select(a => a.ToString())
                .Distinct();

        /// <summary>Loopback, private and link-local IPv4 only.</summary>
        public static bool IsLocal(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (IPAddress.IsLoopback(address)) return true;
            if (address.AddressFamily != AddressFamily.InterNetwork) return false;
            var b = address.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254);
        }

        private async Task DiscoverAsync(UdpClient udp)
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    var request = await udp.ReceiveAsync(_stop.Token);
                    if (!IsLocal(request.RemoteEndPoint.Address)) continue;
                    var text = Encoding.ASCII.GetString(request.Buffer).TrimEnd('\r', '\n');
                    if (text == "3DSTC?1")
                    {
                        Log?.Invoke($"discovery packet from {request.RemoteEndPoint}, {request.Buffer.Length} bytes");
                        var reply = Encoding.UTF8.GetBytes($"3DSTC!1 {Port} {Environment.MachineName}");
                        await udp.SendAsync(reply, request.RemoteEndPoint, _stop.Token);
                        continue;
                    }

                    lock (_gate)
                    {
                        if (_active is not null && Equals(_active.RemoteAddress, request.RemoteEndPoint.Address))
                        {
                            string payload = text;
                            if (_active.Cipher is not null && !_active.Cipher.TryVerifyUdp(text, out payload))
                                continue;

                            try
                            {
                                Dispatch(payload);
                            }
                            catch (Exception e)
                            {
                                Error?.Invoke($"Input failed: {e.Message}");
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { return; }
                catch (ObjectDisposedException) { return; }
                catch (SocketException)
                {
                    await Task.Delay(200);
                }
            }
        }

        private async Task AcceptAsync(TcpListener listener)
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    var client = await listener.AcceptTcpClientAsync(_stop.Token);
                    var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                    Log?.Invoke($"TCP connection from {remote}");
                    if (remote is null || !IsLocal(remote) || Interlocked.Increment(ref _connections) > MaxConnections)
                    {
                        if (remote is not null && IsLocal(remote)) Interlocked.Decrement(ref _connections);
                        client.Dispose();
                        continue;
                    }

                    _ = ServeAsync(client);
                }
                catch (OperationCanceledException) { return; }
                catch (ObjectDisposedException) { return; }
                catch (SocketException e)
                {
                    Error?.Invoke(e.Message);
                    await Task.Delay(200);
                }
            }
        }

        private async Task TickAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
            try
            {
                while (await timer.WaitForNextTickAsync(_stop.Token))
                {
                    try
                    {
                        lock (_gate)
                            if (_active is not null) _controller.Tick();
                    }
                    catch (Exception e)
                    {
                        Error?.Invoke($"Input failed: {e.Message}");
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            var session = new Session(client, _stop.Token);
            try
            {
                client.NoDelay = true;
                var handshake = await HandshakeAsync(session);
                Log?.Invoke(handshake is null ? "handshake did not complete" : $"authenticated: {handshake.Value.Name}");
                if (handshake is null) return;
                var (name, pendingCipher) = handshake.Value;

                lock (_gate)
                {
                    _active?.Close();
                    _controller.ReleaseAll();
                    _active = session;
                }

                await session.SendAsync($"OK {Clean(Environment.MachineName, 40)}\n", WriteTimeout);
                session.Cipher = pendingCipher;
                await SendLayoutAsync(session);
                ClientChanged?.Invoke(name);

                StringBuilder? incomingProfiles = null;
                while (await session.ReadLineAsync(_keyboardOpen ? Timeout.InfiniteTimeSpan : IdleTimeout) is { } rawLine)
                {
                    string line;
                    if (session.Cipher is not null)
                    {
                        if (!session.Cipher.TryDecryptLine(rawLine, out line))
                            throw new InvalidDataException("Encrypted frame rejected");
                    }
                    else
                    {
                        line = rawLine;
                    }
                    
                    if (line == "PING")
                    {
                        await session.SendAsync("PONG\n", WriteTimeout);
                        continue;
                    }

                    if (line.StartsWith("PAGE ", StringComparison.Ordinal) &&
                        int.TryParse(line.AsSpan(5), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var delta))
                    {
                        PageRequested?.Invoke(delta);
                        continue;
                    }

                    if (line.StartsWith("PROF ", StringComparison.Ordinal) &&
                        int.TryParse(line.AsSpan(5), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var profDelta))
                    {
                        ProfileRequested?.Invoke(profDelta);    
                        continue;
                    }

                    if (line.StartsWith("PLOAD_CHUNK ", StringComparison.Ordinal))
                    {
                        var chunk = line.AsSpan(12);
                        incomingProfiles ??= new StringBuilder();
                        if (incomingProfiles.Length + chunk.Length > MaxProfileBase64Chars)
                        {
                            Log?.Invoke("PLOAD aborted: exceeded max profile sync size");
                            incomingProfiles = null;
                            continue;
                        }
                        incomingProfiles.Append(chunk);
                        continue;
                    }

                    if (line == "PLOAD_END")
                    {
                        var json = "";
                        if (incomingProfiles is { Length: > 0 })
                        {
                            try
                            {
                                var bytes = Convert.FromBase64String(incomingProfiles.ToString());
                                json = Encoding.UTF8.GetString(bytes);
                            }
                            catch { }
                        }
                        incomingProfiles = null;
                        ProfilesReceived?.Invoke(json);
                        continue;
                    }

                    string? reply = null;
                    lock (_gate)
                    {
                        if (_active != session) break;
                        try
                        {
                            reply = Dispatch(line);
                        }
                        catch (Exception e)
                        {
                            Error?.Invoke($"Input failed: {e.Message}");
                        }
                    }

                    if (reply is not null) await session.SendAsync(reply, WriteTimeout);
                }
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException or InvalidDataException)
            {
                // A console that sleeps or leaves Wi-Fi range ends up here; that is normal.
                Log?.Invoke($"connection ended: {e.GetType().Name}: {e.Message}");
            }
            finally
            {
                var wasActive = false;
                lock (_gate)
                {
                    if (_active == session)
                        {
                            _active = null;
                            _keyboardOpen = false;
                            wasActive = true;
                            _controller.ReleaseAll();
                        }
                }

                if (wasActive)
                {
                    SessionToken = null;
                    ClientChanged?.Invoke(null);
                }
                Log?.Invoke("connection closed");
                session.Dispose();
                Interlocked.Decrement(ref _connections);
            }
        }

        /// <summary>Returns the console's name once authenticated, or null if refused.</summary>
        private async Task<(string Name, SessionCipher? Cipher)?> HandshakeAsync(Session session)
        {
            var hello = (await session.ReadLineAsync(IdleTimeout))?.Split(' ', 3);
            Log?.Invoke(hello is null ? "closed before HELLO" : $"first message: {hello[0]}, {hello.Length} fields");
            if (hello is not ["HELLO", "2", var name])
            {
                await session.SendAsync("DENY unsupported version\n", WriteTimeout);
                return null;
            }

            name = Clean(name, 40);

            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            await session.SendAsync($"CHALLENGE {nonce}\n", WriteTimeout);

            var auth = await session.ReadLineAsync(IdleTimeout);
            if (auth is null || !auth.StartsWith("AUTH ", StringComparison.Ordinal)) return null;
            if (_pairing.VerifyChallengeToken(nonce, auth[5..].Trim()) is { } matchedToken)
            {
                SessionToken = matchedToken;
                return (name, new SessionCipher(matchedToken, nonce));
            }

            for (var attempt = 0; attempt < MaxPinAttempts; attempt++)
            {
                if (_pairing.IsLockedOut) break;
                await session.SendAsync("NEEDPIN\n", WriteTimeout);
                Log?.Invoke("asked for the PIN");
                var answer = await session.ReadLineAsync(HandshakeTimeout);
                if (answer is null || !answer.StartsWith("PINAUTH ", StringComparison.Ordinal)) return null;
                if (_pairing.TryPairChallenge(nonce, answer[8..].Trim()) is { } paired)
                {
                    SessionToken = paired.Token;
                    var pinCipher = new SessionCipher(paired.MatchedPin, nonce);
                    var encryptedToken = pinCipher.EncryptLine($"TOKEN {paired.Token}");
                    await session.SendAsync($"PAIR_OK {encryptedToken}\n", WriteTimeout);
                    return (name, new SessionCipher(paired.Token, nonce));
                }
            }

            await session.SendAsync(
                _pairing.IsLockedOut ? "DENY too many wrong PINs, wait 30 seconds\n" : "DENY wrong PIN\n", WriteTimeout);
            return null;
        }

        /// <summary>Applies one input message and returns the reply to send, if any.</summary>
        private string? Dispatch(string line)
        {
            if (line.StartsWith("S ", StringComparison.Ordinal) && line.Length > 2)
            {
                _controller.TypeText(line[2..]);
                return null;
            }
            
            var p = line.Split(' ');
            switch (p)
            {
                case ["M", "game" or "pad"]:
                    var problem = _controller.SetGamepadMode(p[1] == "game");
                    Log?.Invoke(problem is null ? $"mode: {p[1]}" : $"mode {p[1]} failed: {problem}");
                    return $"MODE {p[1]} {(problem is null ? "ok" : Clean(problem, 80))}\n";
                case ["R", var rx, var ry] when Int(rx, out var px) && Int(ry, out var py):
                    _controller.TouchStick(Math.Clamp(px, -100, 100), Math.Clamp(py, -100, 100));
                    break;
                case ["T", "P" or "S", var x, var y] when Int(x, out var tx) && Int(y, out var ty):
                    _controller.Touch(p[1][0], Math.Clamp(tx, 0, 319), Math.Clamp(ty, 0, 239));
                    break;
                case ["U"]:
                    _controller.TouchEnd();
                    break;
                case ["K", var mask] when uint.TryParse(mask, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var bits):
                    _controller.SetButtonMask(bits);
                    break;
                case ["V", var id, "0" or "1"] when Int(id, out var button):
                    _controller.VirtualButton(button, p[2] == "1");
                    break;
                case ["A", var a, var b, var c, var d] when Int(a, out var cx) && Int(b, out var cy) && Int(c, out var sx) && Int(d, out var sy):
                    _controller.Sticks(Stick(cx), Stick(cy), Stick(sx), Stick(sy));
                    break;
                case ["G", var ax, var ay, var az, var gx, var gy, var gz]
                    when Int(ax, out var iax) && Int(ay, out var iay) && Int(az, out var iaz)
                    && Int(gx, out var igx) && Int(gy, out var igy) && Int(gz, out var igz):
                    _controller.Motion(
                        iax / 512f, iay / 512f, iaz / 512f,
                        igx / 14.375f, igy / 14.375f, igz / 14.375f);
                    break;
                case ["KEY", var keyName]:
                    _controller.TapChord(keyName);
                    break;
                case ["KB", "0" or "1"]:
                    _keyboardOpen = p[1] == "1";
                    if (_keyboardOpen) _controller.ReleaseAll();
                    return null;
            }

            return null;

            static bool Int(string s, out int value) =>
                int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
            static int Stick(int v) => Math.Clamp(v, -160, 160);
        }

        public static string BuildLayout(AppConfig config, string profileName = "Default", bool darkTheme = true)
        {
            var text = new StringBuilder("CFG\n");
            text.Append("PROF ").Append(Clean(profileName, 30)).Append('\n');
            text.Append("THEME ").Append(darkTheme ? "dark" : "light").Append('\n');
            for (var i = 0; i < config.Deck.Count; i++)
            {
                var slot = config.Deck[i];
                var color = slot.Color.TrimStart('#');
                if (color.Length != 6 || !color.All(Uri.IsHexDigit)) color = "FFFFFF";
                text.Append("BTN ").Append(i).Append(' ').Append(color).Append(' ').Append(Clean(slot.Label, 20)).Append('\n');
            }

            return text.Append("END\n").ToString();
        }

        /// <summary>Strips line breaks and keeps whole characters, so a label cannot forge protocol lines.</summary>
        private static string Clean(string text, int maxRunes)
        {
            var result = new StringBuilder();
            foreach (var rune in text.EnumerateRunes().Where(r => !Rune.IsControl(r)).Take(maxRunes))
                result.Append(rune.ToString());
            return result.ToString().Trim();
        }

        private async Task SendLayoutAsync(Session session)
        {
            string layout;
            lock (_gate) layout = BuildLayout(_config, _profileName, _darkTheme);
            try
            {
                await session.SendAsync(layout, WriteTimeout);
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                session.Close();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener?.Stop();
            _discovery?.Dispose();
            lock (_gate)
            {
                _active?.Close();
                _controller.ReleaseAll();
            }

            await Task.WhenAll(_tasks);
        }

        private sealed class Session : IDisposable
        {
            private readonly TcpClient _client;
            private readonly NetworkStream _stream;
            private readonly CancellationTokenSource _closed;
            private readonly CancellationToken _token;
            private readonly SemaphoreSlim _writing = new(1, 1);
            private readonly byte[] _buffer = new byte[1024];
            private int _length;
            public IPAddress? RemoteAddress { get; }
            public SessionCipher? Cipher { get; set; }

            public Session(TcpClient client, CancellationToken stop)
            {
                _client = client;
                _stream = client.GetStream();
                _closed = CancellationTokenSource.CreateLinkedTokenSource(stop);
                _token = _closed.Token;
                RemoteAddress = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
            }

            public async Task<string?> ReadLineAsync(TimeSpan timeout)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_token);
                limit.CancelAfter(timeout);
                while (true)
                {
                    var end = Array.IndexOf(_buffer, (byte)'\n', 0, _length);
                    if (end > MaxLine || (end < 0 && _length > MaxLine)) throw new InvalidDataException("Line too long");
                    if (end >= 0)
                    {
                        var line = Encoding.UTF8.GetString(_buffer, 0, end).TrimEnd('\r');
                        _length -= end + 1;
                        Array.Copy(_buffer, end + 1, _buffer, 0, _length);
                        return line;
                    }

                    var read = await _stream.ReadAsync(_buffer.AsMemory(_length), limit.Token);
                    if (read == 0) return null;
                    _length += read;
                }
            }

                public async Task SendAsync(string text, TimeSpan timeout)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_token);
                limit.CancelAfter(timeout);
                await _writing.WaitAsync(limit.Token);
                try
                {
                    string wire = text;
                    if (Cipher is not null)
                    {
                        var sb = new StringBuilder();
                        foreach (var rawLine in text.Split('\n'))
                        {
                            var clean = rawLine.TrimEnd('\r');
                            if (clean.Length == 0) continue;
                            sb.Append(Cipher.EncryptLine(clean)).Append('\n');
                        }
                        wire = sb.ToString();
                    }

                    await _stream.WriteAsync(Encoding.UTF8.GetBytes(wire), limit.Token);
                }
                finally
                {
                    _writing.Release();
                }
            }

            public void Close()
            {
                try { _closed.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            public void Dispose()
            {
                _client.Dispose();
                _closed.Dispose();
            }
        }

        private sealed class SessionCipher
        {
            private readonly byte[] _encKey;
            private readonly byte[] _macKey;
            private ulong _sendCounter;
            private ulong _recvCounter;
            private ulong _udpRecvSeq;


            public SessionCipher(string token, string nonce)
            {
                var keyBytes = Encoding.UTF8.GetBytes(token);
                _encKey = HMACSHA256.HashData(keyBytes, Encoding.UTF8.GetBytes("tc-enc:" + nonce));
                _macKey = HMACSHA256.HashData(keyBytes, Encoding.UTF8.GetBytes("tc-mac:" + nonce));
            }

            public string EncryptLine(string plainLine)
            {
                var plain = Encoding.UTF8.GetBytes(plainLine);
                var counter = _sendCounter++;
                var ct = XorKeystream(counter, plain);
                var tag = ComputeTag16(counter, ct);
                return $"CRYPT {counter}:{Convert.ToBase64String(ct)}:{Convert.ToHexString(tag).ToLowerInvariant()}";
            }

            public bool TryDecryptLine(string wireLine, out string plainLine)
            {
                plainLine = "";
                if (!wireLine.StartsWith("CRYPT ", StringComparison.Ordinal)) return false;

                var parts = wireLine[6..].Split(':', 3);
                if (parts.Length != 3) return false;
                if (!ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var counter)) return false;
                if (counter != _recvCounter) return false;

                byte[] ct, providedTag;
                try
                {
                    ct = Convert.FromBase64String(parts[1]);
                    providedTag = Convert.FromHexString(parts[2]);
                }
                catch (FormatException) { return false; }

                if (providedTag.Length != 16) return false;
                var expectedTag = ComputeTag16(counter, ct);
                if (!CryptographicOperations.FixedTimeEquals(expectedTag, providedTag)) return false;

                _recvCounter++;
                plainLine = Encoding.UTF8.GetString(XorKeystream(counter, ct));
                return true;
            }

            public bool TryVerifyUdp(string wire, out string payload)
            {
                payload = "";
                if (!wire.StartsWith("U ", StringComparison.Ordinal)) return false;

                var parts = wire[2..].Split(':', 3);
                if (parts.Length != 3) return false;
                if (!ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var seq)) return false;
                if (seq <= _udpRecvSeq) return false; // Drop replays and stale out-of-order packets

                byte[] providedTag;
                try { providedTag = Convert.FromHexString(parts[1]); }
                catch (FormatException) { return false; }

                if (providedTag.Length != 16) return false;
                var expectedTag = ComputeTag16(seq | (1UL << 63), Encoding.UTF8.GetBytes(parts[2]));
                if (!CryptographicOperations.FixedTimeEquals(expectedTag, providedTag)) return false;

                _udpRecvSeq = seq;
                payload = parts[2];
                return true;
            }

            private byte[] XorKeystream(ulong counter, byte[] input)
            {
                var output = new byte[input.Length];
                var blockIn = new byte[40];
                Buffer.BlockCopy(_encKey, 0, blockIn, 0, 32);

                var offset = 0;
                ulong blk = 0;
                while (offset < input.Length)
                {
                    var ctr = counter ^ blk;
                    BitConverter.TryWriteBytes(blockIn.AsSpan(32, 8), ctr);
                    var keyBlock = SHA256.HashData(blockIn);
                    var take = Math.Min(32, input.Length - offset);
                    for (var i = 0; i < take; i++)
                        output[offset + i] = (byte)(input[offset + i] ^ keyBlock[i]);
                    offset += take;
                    blk++;
                }
                return output;
            }

            private byte[] ComputeTag16(ulong counter, byte[] ct)
            {
                var ctrBytes = new byte[8];
                BitConverter.TryWriteBytes(ctrBytes, counter);
                var msg = new byte[ctrBytes.Length + ct.Length];
                Buffer.BlockCopy(ctrBytes, 0, msg, 0, ctrBytes.Length);
                Buffer.BlockCopy(ct, 0, msg, ctrBytes.Length, ct.Length);
                return HMACSHA256.HashData(_macKey, msg)[..16];
            }
        }
    }

    
