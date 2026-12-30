using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TouchCentre.Core;

/// <summary>PIN pairing and the list of tokens belonging to paired consoles.</summary>
public sealed class PairingManager
{
    private const int MaxFailures = 5;
    private const int LockoutMs = 30_000;
    private const int MaxTokens = 16;

    private readonly object _gate = new();
    private readonly string? _path;
    private readonly Func<long> _clock;
    private List<string> _tokens = [];
    private int _failures;
    private long _lockedUntil;

    public string Pin { get; private set; } = NewPin();

    public event Action? PinChanged;

    private static readonly byte[] DpapiMagic = "TC_DPAPI1:"u8.ToArray();

    public PairingManager(string? path = null, Func<long>? clock = null)
    {
        _path = path;
        _clock = clock ?? (() => Environment.TickCount64);
        if (path is null || !File.Exists(path)) return;
        try
        {
            var raw = File.ReadAllBytes(path);
            if (OperatingSystem.IsWindows() && raw.AsSpan().StartsWith(DpapiMagic))
            {
                var decrypted = ProtectedData.Unprotect(
                    raw[DpapiMagic.Length..], null, DataProtectionScope.CurrentUser);
                _tokens = JsonSerializer.Deserialize<List<string>>(decrypted) ?? [];
            }
            else
            {
                _tokens = JsonSerializer.Deserialize<List<string>>(raw) ?? [];
                if (_tokens.Count > 0) Save(); // Migrate legacy plaintext file
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or CryptographicException)
        {
            _tokens = []; // Consoles simply have to pair again.
        }
    }

    private void Save()
    {
        if (_path is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path) ?? JsonFile.DefaultDirectory);
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(_tokens);

        if (OperatingSystem.IsWindows())
        {
            var protectedBytes = ProtectedData.Protect(jsonBytes, null, DataProtectionScope.CurrentUser);
            var payload = new byte[DpapiMagic.Length + protectedBytes.Length];
            Buffer.BlockCopy(DpapiMagic, 0, payload, 0, DpapiMagic.Length);
            Buffer.BlockCopy(protectedBytes, 0, payload, DpapiMagic.Length, protectedBytes.Length);
            File.WriteAllBytes(_path, payload);
        }
        else
        {
            File.WriteAllBytes(_path, jsonBytes);
            if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
                File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static string NewPin() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    private static bool Matches(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    public bool IsLockedOut
    {
        get { lock (_gate) return _clock() < _lockedUntil; }
    }

    public bool IsKnownToken(string token)
    {
        lock (_gate) return _tokens.Any(t => Matches(t, token));
    }

    public string? VerifyChallengeToken(string nonceHex, string responseHex)
    {
        if (string.IsNullOrWhiteSpace(responseHex) || responseHex == "-") return null;
        byte[] responseBytes;
        try { responseBytes = Convert.FromHexString(responseHex); }
        catch (FormatException) { return null; }

        var nonceBytes = Encoding.UTF8.GetBytes(nonceHex);
        lock (_gate)
        {
            foreach (var token in _tokens)
            {
                var keyBytes = Encoding.UTF8.GetBytes(token);
                var expected = HMACSHA256.HashData(keyBytes, nonceBytes);
                if (CryptographicOperations.FixedTimeEquals(expected, responseBytes))
                    return token;
            }
        }
        return null;
    }

    public string? SignSyncPayload(string payload, string? token = null)
    {
        lock (_gate)
        {
            var key = token ?? (_tokens.Count > 0 ? _tokens[^1] : null);
            if (key is null) return null;
            var dataBytes = Encoding.UTF8.GetBytes("tc-profile-sync:" + payload);
            return Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), dataBytes)).ToLowerInvariant();
        }
    }

    public bool VerifySyncPayload(string payload, string? hmacHex)
    {
        if (string.IsNullOrWhiteSpace(hmacHex)) return false;
        byte[] provided;
        try { provided = Convert.FromHexString(hmacHex); }
        catch (FormatException) { return false; }

        var dataBytes = Encoding.UTF8.GetBytes("tc-profile-sync:" + payload);
        lock (_gate)
        {
            foreach (var token in _tokens)
            {
                var keyBytes = Encoding.UTF8.GetBytes(token);
                var expected = HMACSHA256.HashData(keyBytes, dataBytes);
                if (CryptographicOperations.FixedTimeEquals(expected, provided))
                    return true;
            }
        }
        return false;
    }

    /// <summary>Returns a new token if the PIN is right, otherwise null.</summary>
    public string? TryPair(string pin)
    {
        var changed = false;
        string? token = null;
        lock (_gate)
        {
            if (_clock() < _lockedUntil) return null;
            if (Matches(Pin, pin))
            {
                token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                _tokens.Add(token);
                if (_tokens.Count > MaxTokens) _tokens.RemoveAt(0);
                Save();
                _failures = 0;
                Pin = NewPin(); // Each PIN pairs one console.
                changed = true;
            }
            else if (++_failures >= MaxFailures)
            {
                _failures = 0;
                _lockedUntil = _clock() + LockoutMs;
                Pin = NewPin();
                changed = true;
            }
        }

        if (changed) PinChanged?.Invoke();
        return token;
    }

    /// <summary>Verifies HMAC(Pin, "tc-pin:" + nonce) and returns the new token plus the matched PIN.</summary>
    public (string Token, string MatchedPin)? TryPairChallenge(string nonceHex, string responseHex)
    {
        if (string.IsNullOrWhiteSpace(responseHex)) return null;
        byte[] provided;
        try { provided = Convert.FromHexString(responseHex); }
        catch (FormatException) { return null; }

        var msgBytes = Encoding.UTF8.GetBytes("tc-pin:" + nonceHex);
        var changed = false;
        (string Token, string MatchedPin)? result = null;

        lock (_gate)
        {
            if (_clock() < _lockedUntil) return null;
            var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(Pin), msgBytes);
            if (CryptographicOperations.FixedTimeEquals(expected, provided))
            {
                var matchedPin = Pin;
                var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                _tokens.Add(token);
                if (_tokens.Count > MaxTokens) _tokens.RemoveAt(0);
                Save();
                _failures = 0;
                Pin = NewPin(); // Each PIN pairs one console.
                changed = true;
                result = (token, matchedPin);
            }
            else if (++_failures >= MaxFailures)
            {
                _failures = 0;
                _lockedUntil = _clock() + LockoutMs;
                Pin = NewPin();
                changed = true;
            }
        }

        if (changed) PinChanged?.Invoke();
        return result;
    }
    public void ForgetAll()
    {
        lock (_gate)
        {
            _tokens.Clear();
            Save();
        }
    }

}
