using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SenpaiCast.Server;

// Porte fiel do Auth do server.mjs: senha de 4 números (HMAC-SHA256 com salt),
// cookie assinado com secret, rate-limit por IP e criação só pelo socket local.
sealed class Auth
{
    readonly string _file;
    readonly Dictionary<string, (int fails, long until)> _lock = new(); // os pedidos chegam em paralelo: só mexer com lock (_lock)
    public string? Salt { get; private set; }
    public string? Hash { get; private set; }
    public string Secret { get; }

    public Auth(string file)
    {
        _file = file;
        JsonDocument? saved = null;
        // Só um arquivo estragado vira senha nova; se não der para ler, o erro aparece e a senha fica onde está.
        try { if (File.Exists(file)) saved = JsonDocument.Parse(File.ReadAllText(file)); } catch (JsonException) { }
        Salt = saved?.RootElement.TryGetProperty("salt", out var s) == true && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        Hash = saved?.RootElement.TryGetProperty("hash", out var h) == true && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
        var secret = saved?.RootElement.TryGetProperty("secret", out var k) == true && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
        Secret = secret ?? RandomHex(32);
        if (secret == null) Save();
    }

    public bool Configured => !string.IsNullOrEmpty(Hash);
    static string RandomHex(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();
    static string Hmac(string key, string data) => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(data))).ToLowerInvariant();
    string Digest(string password) => Hmac(Salt!, password);
    public string Cookie() => Hmac(Secret, "senpaicast-v1");

    void Save() => SafeFile.Write(_file, JsonSerializer.Serialize(new { salt = Salt, hash = Hash, secret = Secret }, new JsonSerializerOptions { WriteIndented = true }));

    public void Create(string password)
    {
        if (Configured) throw new HttpErr(409, "A senha já foi criada.");
        if (!Regex.IsMatch(password, @"^\d{4}$")) throw new HttpErr(400, "A senha precisa ter exatamente 4 números.");
        Salt = RandomHex(16);
        Hash = Digest(password);
        Save();
    }

    public void Login(string ip, string password)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_lock)
        {
            _lock.TryGetValue(ip, out var lk);
            if (lk.until > now) throw new HttpErr(429, "Muitas tentativas. Espere um minuto.");
            if (!Configured || Digest(password) != Hash)
            {
                var fails = lk.fails + 1;
                long until = lk.until;
                if (fails >= 5) { until = now + 60_000; fails = 0; }
                _lock[ip] = (fails, until);
                throw new HttpErr(401, "Senha incorreta.");
            }
            _lock.Remove(ip);
        }
    }

    public bool Valid(string? cookieHeader)
    {
        var m = Regex.Match(cookieHeader ?? "", @"(?:^|;\s*)senpaicast=([a-f0-9]{64})(?:;|$)");
        if (!m.Success) return false;
        var a = Encoding.UTF8.GetBytes(m.Groups[1].Value);
        var b = Encoding.UTF8.GetBytes(Cookie());
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public string LoginCookie() => $"senpaicast={Cookie()}; Path=/; HttpOnly; SameSite=Strict; Max-Age=2592000";
}

// Grava ao lado e troca: faltar luz no meio não deixa a senha ou o histórico pela metade.
static class SafeFile
{
    public static void Write(string file, string text)
    {
        var tmp = file + ".tmp";
        using (var f = File.Create(tmp)) { f.Write(Encoding.UTF8.GetBytes(text)); f.Flush(true); }
        try { File.Move(tmp, file, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { File.WriteAllText(file, text); File.Delete(tmp); } // antivírus segurando o arquivo
    }
}

sealed class HttpErr : Exception
{
    public int Status { get; }
    public HttpErr(int status, string message) : base(message) { Status = status; }
}