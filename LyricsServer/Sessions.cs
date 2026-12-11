using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LyricsServer;

/// <summary>
/// The owner's admin sign-ins, each good for 30 days, kept in sessions.json so a restart does not sign the owner out.
/// Only each session's SHA-256 is stored: a copy of the file cannot sign anyone in.
/// </summary>
public sealed class Sessions(string path)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    private readonly Lock _gate = new();
    private Dictionary<string, DateTimeOffset>? _until;

    /// <summary>A new session, to hand to the browser in a cookie.</summary>
    public string Create(DateTimeOffset now)
    {
        var session = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        lock (_gate)
        {
            var until = Load();
            foreach (var old in until.Where(s => s.Value <= now).Select(s => s.Key).ToList())
            {
                until.Remove(old);
            }

            until[Hash(session)] = now + Lifetime;
            Save(until);
        }

        return session;
    }

    public bool Valid(string? session, DateTimeOffset now)
    {
        if (session is not { Length: 64 })
        {
            return false;
        }

        lock (_gate)
        {
            return Load().TryGetValue(Hash(session), out var until) && until > now;
        }
    }

    public void Remove(string? session)
    {
        if (session is null)
        {
            return;
        }

        lock (_gate)
        {
            var until = Load();
            if (until.Remove(Hash(session)))
            {
                Save(until);
            }
        }
    }

    /// <summary>Whether an admin request gets in: the token in its Authorization header, or a session cookie.</summary>
    public bool Allowed(string authorization, string? cookie, string token, DateTimeOffset now) =>
        HasToken(authorization, token) || Valid(cookie, now);

    public static bool HasToken(string authorization, string token) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(authorization), Encoding.UTF8.GetBytes("Bearer " + token));

    private static string Hash(string session) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(session)));

    // Read once; a broken file signs the owner out rather than stopping the page.
    private Dictionary<string, DateTimeOffset> Load()
    {
        if (_until is null)
        {
            try
            {
                _until = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(File.ReadAllText(path)) ?? [] : [];
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                _until = [];
            }
        }

        return _until;
    }

    private void Save(Dictionary<string, DateTimeOffset> until)
    {
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(until));
        File.Move(path + ".tmp", path, overwrite: true);
    }
}
