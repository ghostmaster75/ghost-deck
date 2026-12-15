using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GhostDeck.Agent;

public sealed record PairedDevice(string Id, string Name, string TokenHash, DateTime CreatedAt);

/// <summary>
/// PIN pairing: the PC opens a short window, the deck sends the PIN and receives
/// its own token. Only the hash of each token is stored.
/// </summary>
public sealed class PairingService
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(2);
    private const int MaxAttempts = 5;

    private readonly object _lock = new();
    private readonly string _file;
    private readonly List<PairedDevice> _devices = [];
    private string? _pin;
    private DateTime _expires;
    private int _attempts;

    public PairingService(string dataDir)
    {
        _file = Path.Combine(dataDir, "devices.json");
        if (!File.Exists(_file)) return;
        try { _devices = JsonSerializer.Deserialize<List<PairedDevice>>(File.ReadAllText(_file)) ?? []; }
        catch (Exception ex)
        {
            // keep the unreadable file aside instead of overwriting it at the next pairing
            Console.WriteLine($"[pairing] devices.json ignored: {ex.Message}");
            File.Copy(_file, _file + ".bad", overwrite: true);
        }
    }

    public string Start()
    {
        lock (_lock)
        {
            _pin = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            _expires = DateTime.UtcNow + Window;
            _attempts = 0;
            return _pin;
        }
    }

    public int SecondsLeft
    {
        get { lock (_lock) return _pin is null ? 0 : Math.Max(0, (int)(_expires - DateTime.UtcNow).TotalSeconds); }
    }

    /// <summary>Returns the new device token and id, or null. The PIN works once.</summary>
    public (string Token, string Id, List<string> Replaced)? TryPair(string? pin, string? name)
    {
        lock (_lock)
        {
            if (_pin is null || DateTime.UtcNow > _expires) { _pin = null; return null; }
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(pin ?? ""), Encoding.UTF8.GetBytes(_pin)))
            {
                if (++_attempts >= MaxAttempts) _pin = null;
                return null;
            }
            _pin = null;

            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
            var label = string.IsNullOrWhiteSpace(name) ? "deck" : name.Trim();
            var id = Guid.NewGuid().ToString("N");
            label = label[..Math.Min(label.Length, 40)];
            // pairing the same deck again (its name comes from its MAC) replaces the old entry
            var replaced = _devices.Where(d => d.Name == label).Select(d => d.Id).ToList();
            _devices.RemoveAll(d => d.Name == label);
            _devices.Add(new PairedDevice(id, label, Hash(token), DateTime.Now));
            Save();
            return (token, id, replaced);
        }
    }

    public string? DeviceIdFor(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var hash = Hash(token);
        lock (_lock) return _devices.FirstOrDefault(d => d.TokenHash == hash)?.Id;
    }

    /// <summary>
    /// Proves to a paired deck that this agent knows it: HMAC-SHA256 of the deck's
    /// challenge, keyed with the stored token hash. Null for unknown devices.
    /// </summary>
    public string? Proof(string deviceId, string message)
    {
        string? key;
        lock (_lock) key = _devices.FirstOrDefault(d => d.Id == deviceId)?.TokenHash;
        return key is null ? null : Convert.ToHexString(
            HMACSHA256.HashData(Encoding.ASCII.GetBytes(key), Encoding.UTF8.GetBytes(message))).ToLowerInvariant();
    }

    public List<object> Devices()
    {
        lock (_lock) return _devices.Select(d => (object)new { d.Id, d.Name, d.CreatedAt }).ToList();
    }

    public bool Revoke(string? id)
    {
        lock (_lock)
        {
            if (_devices.RemoveAll(d => d.Id == id) == 0) return false;
            Save();
            return true;
        }
    }

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private void Save() => File.WriteAllText(_file, JsonSerializer.Serialize(_devices));
}
