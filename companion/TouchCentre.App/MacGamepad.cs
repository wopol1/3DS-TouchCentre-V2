using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using TouchCentre.Core;

namespace TouchCentre.App;

/// <summary>
/// Exposes the 3DS as a DSU (Cemuhook) UDP controller on localhost:26760
/// for emulators like Dolphin, Cemu, and Ryujinx on macOS.
/// </summary>
public sealed class MacGamepad : IGamepad
{
    public const int DsuPort = 26760;
    private const uint ServerId = 0x3D570001;
    private const uint MsgVersion = 0x100000;
    private const uint MsgInfo = 0x100001;
    private const uint MsgData = 0x100002;
    private static readonly byte[] FakeMac = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06];
    private static readonly uint[] CrcTable = BuildCrcTable();

    private readonly object _gate = new();
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private IPEndPoint? _client;
    private long _clientLastSeen;
    private uint _packetCounter;
    private GamepadState _state;
    private bool _connected;

    public MacGamepad(IInputInjector? _ = null) { }

    public bool IsListening
    {
        get { lock (_gate) return _connected; }
    }

    public string? ActiveClientAddress
    {
        get
        {
            lock (_gate)
                return _connected && _client is not null && Environment.TickCount64 - _clientLastSeen <= 5000
                    ? _client.ToString()
                    : null;
        }
    }
    
    public void Connect()
    {
        lock (_gate)
        {
            if (_connected) return;
            try
            {
                _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, DsuPort));
            }
            catch (SocketException e)
            {
                throw new InvalidOperationException($"Could not open DSU port {DsuPort}: {e.Message}");
            }

            _cts = new CancellationTokenSource();
            _connected = true;
            _state = default;
            _packetCounter = 0;
            _ = Task.Run(() => ListenAsync(_udp, _cts.Token));
            _ = Task.Run(() => KeepAliveAsync(_udp, _cts.Token));
        }
    }

    public void Submit(GamepadState state)
    {
        UdpClient? udp;
        IPEndPoint? client;
        uint counter;

        lock (_gate)
        {
            if (!_connected) return;
            _state = state;
            if (_udp is null || _client is null || Environment.TickCount64 - _clientLastSeen > 5000) return;
            udp = _udp;
            client = _client;
            counter = _packetCounter++;
        }

        SendDataPacket(udp, client, state, counter);
    }

    public void Disconnect()
    {
        lock (_gate)
        {
            if (!_connected) return;
            _connected = false;
            _client = null;
            _state = default;
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
            _udp?.Dispose();
            _udp = null;
        }
    }

    private async Task ListenAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(ct);
                var buf = result.Buffer;
                if (buf.Length < 20 || buf[0] != 'D' || buf[1] != 'S' || buf[2] != 'U' || buf[3] != 'C')
                    continue;

                var type = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(16, 4));
                if (type == MsgInfo && buf.Length >= 24)
                {
                    int count = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(20, 4));
                    for (int i = 0; i < count && 24 + i < buf.Length; i++)
                        SendInfoPacket(udp, result.RemoteEndPoint, buf[24 + i]);
                }
                else if (type == MsgData)
                {
                    GamepadState current;
                    uint counter;
                    lock (_gate)
                    {
                        _client = result.RemoteEndPoint;
                        _clientLastSeen = Environment.TickCount64;
                        current = _state;
                        counter = _packetCounter++;
                    }
                    SendDataPacket(udp, result.RemoteEndPoint, current, counter);
                }
                else if (type == MsgVersion)
                {
                    var packet = new byte[22];
                    WriteHeader(packet, MsgVersion);
                    BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(20, 2), 1001);
                    FinishAndSend(udp, result.RemoteEndPoint, packet);
                }
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { }
        }
    }

    private async Task KeepAliveAsync(UdpClient udp, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                IPEndPoint? client;
                GamepadState state;
                uint counter;
                lock (_gate)
                {
                    if (!_connected || _client is null || Environment.TickCount64 - _clientLastSeen > 5000)
                        continue;
                    client = _client;
                    state = _state;
                    counter = _packetCounter++;
                }
                SendDataPacket(udp, client, state, counter);
            }
        }
        catch (OperationCanceledException) { }
    }

    private static void SendInfoPacket(UdpClient udp, IPEndPoint target, byte slot)
    {
        var p = new byte[32];
        WriteHeader(p, MsgInfo);
        p[20] = slot;
        if (slot == 0)
        {
            p[21] = 2; // Connected
            p[22] = 2; // Full gyro model
            p[23] = 2; // Bluetooth
            FakeMac.CopyTo(p, 24);
            p[30] = 0x05; // Full battery
        }
        FinishAndSend(udp, target, p);
    }

    private static void SendDataPacket(UdpClient udp, IPEndPoint target, GamepadState s, uint counter)
    {
        var p = new byte[100];
        WriteHeader(p, MsgData);

        p[20] = 0;    // Slot 0
        p[21] = 2;    // Connected
        p[22] = 2;    // Model
        p[23] = 2;    // Connection type
        FakeMac.CopyTo(p, 24);
        p[30] = 0x05; // Battery full
        p[31] = 1;    // Active
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(32, 4), counter);

        byte b1 = 0;
        if (s.Buttons.HasFlag(PadButtons.Back)) b1 |= 0x01;
        if (s.Buttons.HasFlag(PadButtons.LS)) b1 |= 0x02;
        if (s.Buttons.HasFlag(PadButtons.RS)) b1 |= 0x04;
        if (s.Buttons.HasFlag(PadButtons.Start)) b1 |= 0x08;
        if (s.Buttons.HasFlag(PadButtons.Up)) b1 |= 0x10;
        if (s.Buttons.HasFlag(PadButtons.Right)) b1 |= 0x20;
        if (s.Buttons.HasFlag(PadButtons.Down)) b1 |= 0x40;
        if (s.Buttons.HasFlag(PadButtons.Left)) b1 |= 0x80;
        p[36] = b1;

        byte b2 = 0;
        if (s.LeftTrigger > 128) b2 |= 0x01;
        if (s.RightTrigger > 128) b2 |= 0x02;
        if (s.Buttons.HasFlag(PadButtons.LB)) b2 |= 0x04;
        if (s.Buttons.HasFlag(PadButtons.RB)) b2 |= 0x08;
        if (s.Buttons.HasFlag(PadButtons.Y)) b2 |= 0x10;
        if (s.Buttons.HasFlag(PadButtons.B)) b2 |= 0x20;
        if (s.Buttons.HasFlag(PadButtons.A)) b2 |= 0x40;
        if (s.Buttons.HasFlag(PadButtons.X)) b2 |= 0x80;
        p[37] = b2;

        p[38] = s.Buttons.HasFlag(PadButtons.Guide) ? (byte)1 : (byte)0;

        // Analog sticks (0..255, 128 = center)
        p[40] = ToAxisByte(s.LeftX);
        p[41] = ToAxisByte(s.LeftY);
        p[42] = ToAxisByte(s.RightX);
        p[43] = ToAxisByte(s.RightY);

        // Analog D-Pad, face buttons, bumpers, and triggers (0 = released, 255 = pressed)
        p[44] = s.Buttons.HasFlag(PadButtons.Left) ? (byte)255 : (byte)0;
        p[45] = s.Buttons.HasFlag(PadButtons.Down) ? (byte)255 : (byte)0;
        p[46] = s.Buttons.HasFlag(PadButtons.Right) ? (byte)255 : (byte)0;
        p[47] = s.Buttons.HasFlag(PadButtons.Up) ? (byte)255 : (byte)0;
        p[48] = s.Buttons.HasFlag(PadButtons.X) ? (byte)255 : (byte)0;
        p[49] = s.Buttons.HasFlag(PadButtons.A) ? (byte)255 : (byte)0;
        p[50] = s.Buttons.HasFlag(PadButtons.B) ? (byte)255 : (byte)0;
        p[51] = s.Buttons.HasFlag(PadButtons.Y) ? (byte)255 : (byte)0;
        p[52] = s.Buttons.HasFlag(PadButtons.RB) ? (byte)255 : (byte)0;
        p[53] = s.Buttons.HasFlag(PadButtons.LB) ? (byte)255 : (byte)0;
        p[54] = s.RightTrigger;
        p[55] = s.LeftTrigger;

        BinaryPrimitives.WriteUInt64LittleEndian(p.AsSpan(68, 8), (ulong)(Environment.TickCount64 * 1000));

        // Accelerometer (g) and Gyroscope (deg/s) floats
        BinaryPrimitives.WriteSingleLittleEndian(p.AsSpan(76, 4), s.AccelX);
        BinaryPrimitives.WriteSingleLittleEndian(p.AsSpan(80, 4), s.AccelY);
        BinaryPrimitives.WriteSingleLittleEndian(p.AsSpan(84, 4), s.AccelZ);
        BinaryPrimitives.WriteSingleLittleEndian(p.AsSpan(88, 4), s.GyroPitch);
        BinaryPrimitives.WriteSingleLittleEndian(p.AsSpan(92, 4), s.GyroYaw);
        BinaryPrimitives.WriteSingleLittleEndian(p.AsSpan(96, 4), s.GyroRoll);

        FinishAndSend(udp, target, p);
    }

    private static byte ToAxisByte(short value) =>
        (byte)Math.Clamp((int)Math.Round((value + 32768.0) * 255.0 / 65535.0), 0, 255);

    private static void WriteHeader(byte[] p, uint msgType)
    {
        p[0] = (byte)'D'; p[1] = (byte)'S'; p[2] = (byte)'U'; p[3] = (byte)'S';
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4, 2), 1001);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(6, 2), (ushort)(p.Length - 16));
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(12, 4), ServerId);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(16, 4), msgType);
    }

    private static void FinishAndSend(UdpClient udp, IPEndPoint target, byte[] p)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(8, 4), 0);
        uint crc = Crc32(p);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(8, 4), crc);
        try { udp.Send(p, p.Length, target); }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    private static uint Crc32(byte[] data)
    {
        uint c = 0xFFFFFFFFu;
        foreach (var b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return ~c;
    }
}