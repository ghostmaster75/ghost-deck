using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using GhostDeck.Contracts;

namespace GhostDeck.Agent;

public sealed class AgentConfig
{
    [JsonPropertyName("httpPort")]
    public int HttpPort { get; set; } = 5189;

    [JsonPropertyName("bindAddress")]
    public string BindAddress { get; set; } = "0.0.0.0";

    [JsonPropertyName("requireTokenForRemote")]
    public bool RequireTokenForRemote { get; set; } = true;

    [JsonPropertyName("apiToken")]
    public string ApiToken { get; set; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// <summary>Dashboard language code; empty = follow the browser.</summary>
    [JsonPropertyName("language")]
    public string Language { get; set; } = "";

    [JsonPropertyName("knobs")]
    public KnobsConfig Knobs { get; set; } = new(false, false, false);

    [JsonPropertyName("device")]
    public DeviceBindingConfig Device { get; set; } = new("wt32-sc01-main", "WT32-SC01 Ghost Deck", "auto", "", 115200, "", 1000);

    [JsonPropertyName("routes")]
    public Dictionary<string, RouteActionConfig> Routes { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["knob_1:rotate"] = new RouteActionConfig("volume", "master", null, false),
        ["knob_1:press"] = new RouteActionConfig("volume", "mute", null, false),
        ["knob_2:rotate"] = new RouteActionConfig("hotkey", "CTRL+TAB", null, false),
        ["knob_2:press"] = new RouteActionConfig("media", "play_pause", null, false),
        ["tile:media_play"] = new RouteActionConfig("media", "play_pause", null, true),
        ["tile:media_next"] = new RouteActionConfig("media", "next", null, true),
        ["tile:vol_mute"] = new RouteActionConfig("volume", "mute", null, true),
        ["tile:open_calc"] = new RouteActionConfig("launch", OperatingSystem.IsWindows() ? "calc.exe" : "xcalc", null, true),
        ["tile:refresh_telemetry"] = new RouteActionConfig("telemetry_refresh", "now", null, true),
        ["tile:demo_ping"] = new RouteActionConfig("log", "ping_from_sc01", null, true)
    };

    /// <summary>Tokens that were once published (installer seed): never valid again.</summary>
    private static readonly string[] KnownLeakedTokens = ["7163241b22894c13ea24980c9e681c8e"];

    public static AgentConfig LoadOrCreate(string baseDir)
    {
        var dataDir = DeckPaths.ResolveLocalDataDir(baseDir);
        var path = Path.Combine(dataDir, "agent.config.json");
        if (File.Exists(path))
        {
            var existing = JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(path), JsonLineCodec.Options);
            if (existing is not null)
            {
                if (KnownLeakedTokens.Contains(existing.ApiToken, StringComparer.OrdinalIgnoreCase))
                {
                    existing.ApiToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                    existing.Save(baseDir);
                    Console.WriteLine("[ghost-deck] The API token was a publicly known one: replaced with a random token.");
                }
                return existing;
            }
        }

        var created = new AgentConfig();
        created.Save(baseDir);
        return created;
    }

    public void Save(string baseDir)
    {
        var dataDir = DeckPaths.ResolveLocalDataDir(baseDir);
        var path = Path.Combine(dataDir, "agent.config.json");
        File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions(JsonLineCodec.Options) { WriteIndented = true }));
    }
}
