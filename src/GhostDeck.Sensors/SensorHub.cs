using System.Text.RegularExpressions;
using GhostDeck.Contracts;
using LibreHardwareMonitor.Hardware;

namespace GhostDeck.Sensors;

/// <summary>Owns the single LHM Computer, dispatches hardware to providers and merges the results.</summary>
public sealed class SensorHub : IDisposable
{
    private readonly ISensorProvider[] _providers =
        [new CpuProvider(), new GpuProvider(), new BoardProvider(), new MemoryProvider(), new StorageProvider(), new PsuProvider()];
    private readonly List<Profile> _profiles = Profiles.Load(Path.Combine(AppContext.BaseDirectory, "profiles"));
    private readonly Dictionary<string, SensorDefinition> _catalog = new(StringComparer.OrdinalIgnoreCase);
    private readonly Computer _computer = new()
    {
        IsCpuEnabled = true, IsGpuEnabled = true, IsMemoryEnabled = true, IsMotherboardEnabled = true,
        IsControllerEnabled = true, IsStorageEnabled = true, IsPsuEnabled = true
    };

    public void Open() => _computer.Open();

    /// <summary>Same as a service restart, without leaving the process.</summary>
    public void Reopen()
    {
        _computer.Close();
        HawkDriver.EnsureFresh();
        _computer.Open();
    }

    /// <summary>Motherboard fan headers exist but none reports a single RPM.</summary>
    public static bool BoardFansDead(SensorFrame frame)
    {
        var fans = frame.Raw.Where(r => r.Type == "Fan" && r.Id.StartsWith("/lpc/") && !r.Id.StartsWith("/lpc/ec/")).ToList();
        return fans.Count > 0 && fans.All(r => r.Value == 0);
    }

    public SensorFrame Sample() => Build(_computer.Hardware);

    /// <summary>Separate from the Computer so a captured dump can be replayed.</summary>
    public SensorFrame Build(IEnumerable<IHardware> roots)
    {
        var all = new List<IHardware>();
        foreach (var hw in roots) Collect(hw, all);

        var candidates = new List<Candidate>();
        var raw = new List<SensorReading>();
        var indexes = new Dictionary<ISensorProvider, int>();

        // Primary GPU first: NVIDIA, then the one with most VRAM (AMD dGPU over iGPU).
        foreach (var hw in all.OrderByDescending(h => h.HardwareType == HardwareType.GpuNvidia)
                              .ThenByDescending(VramTotal)
                              .ThenBy(h => h.Identifier.ToString(), StringComparer.Ordinal))
        {
            foreach (var s in hw.Sensors)
                if (s.Value is float v && float.IsFinite(v))
                    raw.Add(new SensorReading(s.Identifier.ToString(), hw.Name, hw.HardwareType.ToString(),
                        s.SensorType.ToString(), s.Name, Math.Round(v, 2)));

            var provider = _providers.Where(p => p.Match(hw) > 0).MaxBy(p => p.Match(hw));
            if (provider is null) continue;
            indexes.TryGetValue(provider, out var index);
            indexes[provider] = index + 1;
            provider.Read(hw, index, candidates);
            Profiles.Apply(_profiles, hw, candidates);
        }

        var values = Resolve(candidates);
        foreach (var key in values.Keys)
            if (!_catalog.ContainsKey(key))
                _catalog[key] = Describe(key, candidates.FirstOrDefault(c => c.Key == key)?.Hardware);

        return new SensorFrame(_catalog.Values.ToList(), values, raw);
    }

    private static void Collect(IHardware hw, List<IHardware> list)
    {
        hw.Update();
        list.Add(hw);
        foreach (var sub in hw.SubHardware) Collect(sub, list);
    }

    private static double VramTotal(IHardware hw) =>
        hw.Sensors.FirstOrDefault(s => s.Name == "GPU Memory Total")?.Value ?? 0;

    private static Dictionary<string, double> Resolve(List<Candidate> candidates)
    {
        var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in candidates.Where(c => c.Key != BoardProvider.CaseFan).GroupBy(c => c.Key))
        {
            var rank = group.Min(c => c.Rank);
            var best = group.Where(c => c.Rank == rank).ToList();
            values[group.Key] = Math.Round(best[0].Mode == Aggregate.Max ? best.Max(c => c.Value) : best[0].Value, group.Key.EndsWith("_rpm") ? 0 : 1);
        }

        var caseFans = candidates.Where(c => c.Key == BoardProvider.CaseFan).ToList();
        for (var i = 0; i < caseFans.Count; i++)
            values[$"fan_case{i + 1}_rpm"] = Math.Round(caseFans[i].Value);

        var spinning = candidates.Where(c => c.Key is BoardProvider.CaseFan or "fan_cpu_rpm" && c.Value > 0).ToList();
        if (spinning.Count > 0) values["fan_avg_rpm"] = Math.Round(spinning.Average(c => c.Value));

        foreach (var usedKey in values.Keys.Where(k => k.EndsWith("vram_mb") && !k.EndsWith("total_mb")).ToList())
        {
            var prefix = usedKey[..^"vram_mb".Length];
            if (values.TryGetValue(prefix + "vram_total_mb", out var total) && total > 0)
                values[prefix + "vram_pct"] = Math.Round(values[usedKey] / total * 100, 1);
        }
        return values;
    }

    /// <summary>Editor metadata derived from the key suffix, so new hardware needs no catalog entry.</summary>
    private static SensorDefinition Describe(string key, string? hardware)
    {
        var (unit, max) = key switch
        {
            _ when key.EndsWith("_c") || key.EndsWith("_temp") => ("°C", 110.0),
            _ when key.EndsWith("_rpm") => ("RPM", 5000.0),
            _ when key.EndsWith("vram_mb") || key.EndsWith("vram_total_mb") => ("MB", 32768.0),
            _ when key.EndsWith("_mhz") => ("MHz", 6200.0),
            _ when key.EndsWith("_w") => ("W", key.StartsWith("cpu") ? 350.0 : 1000.0),
            _ when key.EndsWith("_a") => ("A", 150.0),
            _ => ("%", 100.0)
        };
        var category = Regex.Match(key, "^(cpu|gpu\\d*|ram|dimm|disk|fan|pump|psu)").Value;
        if (category.Length == 0) category = "system";
        var label = key.Replace('_', ' ').ToUpperInvariant();
        if ((key.StartsWith("disk") || key.StartsWith("gpu")) && hardware is not null) label += $" ({hardware})";
        return new SensorDefinition(key, label, unit, 0, max, category.ToUpperInvariant(), "service", true);
    }

    public void Dispose() => _computer.Close();
}
