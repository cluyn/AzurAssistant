using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KiboWebViewer;

public sealed record KiboWebConfig(
    int SchemaVersion,
    string ListenHost,
    int Port,
    string PasswordSalt,
    string PasswordHash,
    string SigningKey);

public sealed class AuthService
{
    public const string CookieName = "kibo_session";
    private const int Pbkdf2Iterations = 100_000;
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(5);
    private const int MaxFailuresPerWindow = 8;

    private readonly string _configPath;
    private readonly object _configLock = new();
    private DateTime _configLastWriteUtc;
    private KiboWebConfig _config;
    private byte[] _salt;
    private byte[] _passwordHash;
    private byte[] _signingKey;
    private readonly ConcurrentDictionary<string, List<DateTimeOffset>> _failures = new(StringComparer.Ordinal);

    public KiboWebConfig Config { get { ReloadIfChanged(); return _config; } }
    public string? GeneratedInitialPassword { get; }

    public AuthService(string configPath, string? overridePassword = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);

        KiboWebConfig config;
        if (!File.Exists(configPath) || !string.IsNullOrEmpty(overridePassword))
        {
            var existing = File.Exists(configPath)
                ? JsonSerializer.Deserialize<KiboWebConfig>(File.ReadAllText(configPath))
                : null;
            var password = string.IsNullOrEmpty(overridePassword)
                ? GenerateReadablePassword()
                : overridePassword;
            if (string.IsNullOrEmpty(overridePassword))
                GeneratedInitialPassword = password;

            var salt = RandomNumberGenerator.GetBytes(16);
            var hash = HashPassword(password, salt);
            var signingKey = existing is not null && !string.IsNullOrWhiteSpace(existing.SigningKey)
                ? existing.SigningKey
                : Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

            config = new KiboWebConfig(
                SchemaVersion: 1,
                ListenHost: existing?.ListenHost ?? "127.0.0.1",
                Port: existing?.Port is > 0 and <= 65535 ? existing.Port : 18765,
                PasswordSalt: Convert.ToBase64String(salt),
                PasswordHash: Convert.ToBase64String(hash),
                SigningKey: signingKey);

            var json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(configPath, json, Encoding.UTF8);
        }
        else
        {
            config = JsonSerializer.Deserialize<KiboWebConfig>(File.ReadAllText(configPath))
                ?? throw new InvalidDataException("无法解析 kibo-web-config.json。");
        }

        _configPath = configPath;
        _config = config;
        _configLastWriteUtc = File.GetLastWriteTimeUtc(configPath);
        _salt = Convert.FromBase64String(config.PasswordSalt);
        _passwordHash = Convert.FromBase64String(config.PasswordHash);
        _signingKey = Convert.FromBase64String(config.SigningKey);
    }

    private void ReloadIfChanged()
    {
        try
        {
            var writeTime = File.GetLastWriteTimeUtc(_configPath);
            if (writeTime == _configLastWriteUtc) return;
            lock (_configLock)
            {
                writeTime = File.GetLastWriteTimeUtc(_configPath);
                if (writeTime == _configLastWriteUtc) return;
                var reloaded = JsonSerializer.Deserialize<KiboWebConfig>(File.ReadAllText(_configPath));
                if (reloaded is null || string.IsNullOrWhiteSpace(reloaded.PasswordSalt)
                    || string.IsNullOrWhiteSpace(reloaded.PasswordHash)
                    || string.IsNullOrWhiteSpace(reloaded.SigningKey))
                    return;
                _config = reloaded;
                _salt = Convert.FromBase64String(reloaded.PasswordSalt);
                _passwordHash = Convert.FromBase64String(reloaded.PasswordHash);
                _signingKey = Convert.FromBase64String(reloaded.SigningKey);
                _configLastWriteUtc = writeTime;
            }
        }
        catch { }
    }

    public static string GetDefaultConfigPath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "AzurAssistant", "kibo-web-config.json");
    }

    public bool IsRateLimited(string clientIp, out int retryAfterSeconds)
    {
        retryAfterSeconds = 0;
        if (!_failures.TryGetValue(clientIp, out var list)) return false;
        var cutoff = DateTimeOffset.UtcNow - RateLimitWindow;
        lock (list)
        {
            list.RemoveAll(t => t < cutoff);
            if (list.Count < MaxFailuresPerWindow) return false;
            var oldest = list[0];
            retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((oldest + RateLimitWindow - DateTimeOffset.UtcNow).TotalSeconds));
            return true;
        }
    }

    public bool VerifyPassword(string clientIp, string candidate)
    {
        if (string.IsNullOrEmpty(candidate))
        {
            RecordFailure(clientIp);
            return false;
        }

        ReloadIfChanged();
        byte[] salt, expectedHash;
        lock (_configLock) { salt = _salt; expectedHash = _passwordHash; }
        var hash = HashPassword(candidate, salt);
        var ok = CryptographicOperations.FixedTimeEquals(hash, expectedHash);
        if (ok)
        {
            _failures.TryRemove(clientIp, out _);
            return true;
        }

        RecordFailure(clientIp);
        return false;
    }

    public string IssueSessionToken()
    {
        var exp = DateTimeOffset.UtcNow.Add(SessionLifetime).ToUnixTimeSeconds();
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var payload = $"{exp}.{nonce}";
        var sig = ComputeSignature(payload);
        return $"{payload}.{sig}";
    }

    public bool ValidateSessionToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        var parts = token.Split('.');
        if (parts.Length != 3) return false;
        if (!long.TryParse(parts[0], out var exp)) return false;
        if (DateTimeOffset.FromUnixTimeSeconds(exp) <= DateTimeOffset.UtcNow) return false;

        var payload = $"{parts[0]}.{parts[1]}";
        var expectedSig = ComputeSignature(payload);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(parts[2]),
            Encoding.ASCII.GetBytes(expectedSig));
    }

    public bool IsAuthenticated(HttpContext context) =>
        context.Request.Cookies.TryGetValue(CookieName, out var token) && ValidateSessionToken(token);

    public CookieOptions BuildCookieOptions(HttpContext context)
    {
        var isHttps = context.Request.IsHttps
            || string.Equals(context.Request.Headers["X-Forwarded-Proto"].ToString(), "https", StringComparison.OrdinalIgnoreCase);
        return new CookieOptions
        {
            HttpOnly = true,
            Secure = isHttps,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            MaxAge = SessionLifetime,
            IsEssential = true
        };
    }

    public static string GetClientIp(HttpContext context)
    {
        var cfIp = context.Request.Headers["CF-Connecting-IP"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(cfIp)) return cfIp.Trim();
        return context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }

    private void RecordFailure(string clientIp)
    {
        var list = _failures.GetOrAdd(clientIp, _ => []);
        var now = DateTimeOffset.UtcNow;
        var cutoff = now - RateLimitWindow;
        lock (list)
        {
            list.RemoveAll(t => t < cutoff);
            list.Add(now);
        }
    }

    private string ComputeSignature(string payload)
    {
        ReloadIfChanged();
        byte[] key;
        lock (_configLock) { key = _signingKey; }
        var bytes = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static byte[] HashPassword(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);

    private static string GenerateReadablePassword()
    {
        // Unambiguous letters & digits (no 0/O/1/I/l), easy to type on a phone keyboard.
        const string alphabet = "abcdefghjkmnpqrstuvwxyz23456789";
        var chars = new char[10];
        var bytes = RandomNumberGenerator.GetBytes(chars.Length);
        for (var i = 0; i < chars.Length; i++)
            chars[i] = alphabet[bytes[i] % alphabet.Length];
        return $"{new string(chars, 0, 5)}-{new string(chars, 5, 5)}";
    }
}
