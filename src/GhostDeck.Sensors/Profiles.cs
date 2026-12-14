using System.Text.Json;
using System.Text.RegularExpressions;
using LibreHardwareMonitor.Hardware;

namespace GhostDeck.Sensors;

/// <summary>Data-only hardware tuning: profiles/*.json. A profile rule beats every generic one.</summary>
public sealed record ProfileRule(string Key, string Type, string Sensor, string Aggregate = "max");
public sealed record Profile(string Match, List<ProfileRule> Rules);

public static class Profiles
{
    public static List<Profile> Load(string dir)
    {
        var list = new List<Profile>();
        if (!Directory.Exists(dir)) return list;
        foreach (var file in Directory.GetFiles(dir, "*.json").Order())
        {
            try
            {
                var p = JsonSerializer.Deserialize<Profile>(File.ReadAllText(file),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (p is { Match: not null, Rules: not null }) list.Add(p);
            }
            catch (Exception ex) { Log.Write($"profile {Path.GetFileName(file)} ignored: {ex.Message}"); }
        }
        return list;
    }

    public static void Apply(IEnumerable<Profile> profiles, IHardware hw, List<Candidate> output)
    {
        foreach (var p in profiles)
        {
            // SuperIO/EC match on their own name or on the board name
            if (!Regex.IsMatch($"{hw.Parent?.Name} {hw.Name}", p.Match, RegexOptions.IgnoreCase)) continue;
            foreach (var r in p.Rules)
                foreach (var s in hw.Sensors)
                {
                    if (s.Value is not float v || !float.IsFinite(v)) continue;
                    if (s.SensorType.ToString() != r.Type || !Regex.IsMatch(s.Name, r.Sensor, RegexOptions.IgnoreCase)) continue;
                    output.Add(new Candidate(r.Key, -1, v,
                        r.Aggregate == "first" ? Aggregate.First : Aggregate.Max, hw.Name));
                }
        }
    }
}
