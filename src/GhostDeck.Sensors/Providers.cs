using System.Text.RegularExpressions;
using LibreHardwareMonitor.Hardware;

namespace GhostDeck.Sensors;

public enum Aggregate { First, Max }

/// <summary>A sensor proposing itself for a key. Lowest Rank wins; ties are aggregated.</summary>
public sealed record Candidate(string Key, int Rank, double Value, Aggregate Mode, string Hardware);

public interface ISensorProvider
{
    /// <summary>0 = not mine. The highest score wins, so a specialised provider can replace a generic one.</summary>
    int Match(IHardware hw);
    void Read(IHardware hw, int index, List<Candidate> output);
}

public abstract class GenericProvider : ISensorProvider
{
    public abstract int Match(IHardware hw);
    public abstract void Read(IHardware hw, int index, List<Candidate> output);

    protected static IEnumerable<(ISensor S, string Type, string Name, string Id, double V)> Sensors(IHardware hw)
    {
        foreach (var s in hw.Sensors)
        {
            if (s.Value is not float f || !float.IsFinite(f)) continue;
            var type = s.SensorType.ToString();
            // unpopulated headers report values such as -60 C
            if (type == "Temperature" && (f <= -20 || f >= 150)) continue;
            yield return (s, type, s.Name ?? "", s.Identifier.ToString(), f);
        }
    }

    protected static bool Is(string name, string pattern) =>
        Regex.IsMatch(name, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    protected static void Add(List<Candidate> o, IHardware hw, string key, int rank, double v, Aggregate mode = Aggregate.First) =>
        o.Add(new Candidate(key, rank, v, mode, hw.Name));
}

public sealed class CpuProvider : GenericProvider
{
    public override int Match(IHardware hw) => hw.HardwareType == HardwareType.Cpu ? 1 : 0;

    public override void Read(IHardware hw, int index, List<Candidate> o)
    {
        if (index > 0) return; // multi-socket: first CPU only (raw sensors expose the others)
        foreach (var (_, type, n, _, v) in Sensors(hw))
        {
            switch (type)
            {
                case "Temperature":
                    if (Is(n, "Tctl")) { Add(o, hw, "cpu_tctl_c", 0, v); Add(o, hw, "cpu_temp_c", 2, v); }
                    else if (Is(n, "^(CPU )?Package$")) Add(o, hw, "cpu_temp_c", 0, v);
                    else if (Is(n, "^(Core Average|CCDs Average.*)$")) Add(o, hw, "cpu_temp_c", 3, v);
                    break;
                case "Power" when Is(n, "^(CPU )?Package$"):
                    Add(o, hw, "cpu_power_w", 0, v); break;
                case "Clock" when Is(n, @"^Cores \(Average\)$"):
                    Add(o, hw, "cpu_freq_mhz", 0, v); break;
                case "Clock" when Is(n, @"Core #\d+$"):
                    Add(o, hw, "cpu_freq_mhz", 1, v, Aggregate.Max); break;
                case "Load" when Is(n, "^CPU Total$"):
                    Add(o, hw, "cpu_load_pct", 0, v); break;
                case "Current":
                    Add(o, hw, "cpu_current_a", 0, v, Aggregate.Max); break;
            }
        }
    }
}

public sealed class GpuProvider : GenericProvider
{
    public override int Match(IHardware hw) =>
        hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel ? 1 : 0;

    public override void Read(IHardware hw, int index, List<Candidate> o)
    {
        var p = index == 0 ? "gpu_" : $"gpu{index}_";
        foreach (var (_, type, n, _, v) in Sensors(hw))
        {
            switch (type)
            {
                case "Temperature":
                    if (Is(n, "^GPU Core$")) Add(o, hw, p + "temp", 0, v);
                    else if (Is(n, "^GPU Hot ?Spot$")) Add(o, hw, p + "hotspot_c", 0, v);
                    else if (Is(n, "^GPU Memory Junction$")) Add(o, hw, p + "mem_temp_c", 0, v);
                    else if (Is(n, "^GPU Memory$")) Add(o, hw, p + "mem_temp_c", 1, v);
                    break;
                case "Load" when Is(n, "^GPU Core$"): Add(o, hw, p + "util", 0, v); break;
                case "Load" when Is(n, "^D3D 3D$"): Add(o, hw, p + "util", 1, v); break;
                case "Clock" when Is(n, "^GPU Core$"): Add(o, hw, p + "clock_mhz", 0, v); break;
                case "Power" when Is(n, "^GPU Package$"): Add(o, hw, p + "power_w", 0, v); break;
                case "Power" when Is(n, "^GPU (Power|PPT|Core)$"): Add(o, hw, p + "power_w", 1, v, Aggregate.Max); break;
                case "Current" when Is(n, "^(12VHPWR Connector|GPU Core)$"): Add(o, hw, p + "current_a", 0, v, Aggregate.Max); break;
                case "Fan": Add(o, hw, p + "fan_rpm", 0, v, Aggregate.Max); break;
                case "Control" when Is(n, "Fan"): Add(o, hw, p + "fan_pct", 0, v, Aggregate.Max); break;
                case "Data" or "SmallData":
                    var mb = type == "Data" ? v / 1048576.0 : v; // Data = bytes in this LHM version
                    if (Is(n, "^GPU Memory Used$")) Add(o, hw, p + "vram_mb", 0, mb);
                    else if (Is(n, "^GPU Memory Total$")) Add(o, hw, p + "vram_total_mb", 0, mb);
                    else if (Is(n, "^D3D Dedicated Memory Used$")) Add(o, hw, p + "vram_mb", 1, mb);
                    else if (Is(n, "^D3D Dedicated Memory Total$")) Add(o, hw, p + "vram_total_mb", 1, mb);
                    break;
            }
        }
    }
}

/// <summary>Motherboard, SuperIO, embedded controller and fan/AIO controllers.</summary>
public sealed class BoardProvider : GenericProvider
{
    public const string CaseFan = "fan_case#"; // numbered by the hub

    public override int Match(IHardware hw) =>
        hw.HardwareType.ToString() is "Motherboard" or "SuperIO" or "EmbeddedController" or "Cooler" ? 1 : 0;

    public override void Read(IHardware hw, int index, List<Candidate> o)
    {
        foreach (var (_, type, n, _, v) in Sensors(hw))
        {
            if (type == "Temperature")
            {
                if (Is(n, "^CPU Package$")) Add(o, hw, "cpu_temp_c", 1, v);
                else if (Is(n, "^CPU$")) Add(o, hw, "cpu_temp_c", 4, v);
                else if (Is(n, "VRM")) Add(o, hw, "vrm_temp_c", 0, v, Aggregate.Max);
                else if (Is(n, "Chipset|PCH")) Add(o, hw, "chipset_temp_c", 0, v, Aggregate.Max);
                else if (Is(n, "Water|Coolant|Liquid")) Add(o, hw, "water_temp_c", 0, v, Aggregate.Max);
                else if (Is(n, "Case|Ambient")) Add(o, hw, "case_temp_c", 0, v);
                else if (Is(n, "^Motherboard$")) Add(o, hw, "mobo_temp_c", 0, v);
                else if (Is(n, "^System")) Add(o, hw, "mobo_temp_c", 1, v);
            }
            else if (type == "Fan")
            {
                if (Is(n, "Pump|AIO")) Add(o, hw, "pump_rpm", 0, v, Aggregate.Max);
                else if (Is(n, "^CPU( Fan)?( #1)?$")) Add(o, hw, "fan_cpu_rpm", 0, v, Aggregate.Max);
                else if (Is(n, "CPU")) Add(o, hw, "fan_cpu_rpm", 1, v, Aggregate.Max);
                else Add(o, hw, CaseFan, 0, v);
            }
        }
    }
}

public sealed class MemoryProvider : GenericProvider
{
    public override int Match(IHardware hw) => hw.HardwareType == HardwareType.Memory ? 1 : 0;

    public override void Read(IHardware hw, int index, List<Candidate> o)
    {
        // Only physical DIMMs; RAM usage comes from the Windows API in the agent.
        foreach (var (_, type, _, id, v) in Sensors(hw))
        {
            // temperature/0 is the reading; the other indexes are limits and resolution
            if (type != "Temperature" || !id.StartsWith("/memory/dimm/") || !id.EndsWith("/temperature/0")) continue;
            var slot = id.Split('/')[3];
            Add(o, hw, "ram_temp_c", 0, v, Aggregate.Max);
            Add(o, hw, $"dimm{slot}_temp_c", 0, v);
        }
    }
}

public sealed class StorageProvider : GenericProvider
{
    public override int Match(IHardware hw) => hw.HardwareType == HardwareType.Storage ? 1 : 0;

    public override void Read(IHardware hw, int index, List<Candidate> o)
    {
        var nvme = hw.Identifier.ToString().Contains("/nvme/");
        foreach (var (_, type, _, id, v) in Sensors(hw))
        {
            if (type != "Temperature" || !id.EndsWith("/temperature/0")) continue; // skips warning/critical limits
            Add(o, hw, $"disk{index}_temp_c", 0, v);
            Add(o, hw, "ssd_temp_c", nvme ? 0 : 1, v, Aggregate.Max); // hottest NVMe, else hottest disk
        }
    }
}

public sealed class PsuProvider : GenericProvider
{
    public override int Match(IHardware hw) => hw.HardwareType == HardwareType.Psu ? 1 : 0;

    public override void Read(IHardware hw, int index, List<Candidate> o)
    {
        foreach (var (_, type, n, _, v) in Sensors(hw))
        {
            if (type == "Power") Add(o, hw, "psu_power_w", Is(n, "Total") ? 0 : 1, v, Aggregate.Max);
            else if (type == "Current" && Is(n, "12 ?V")) Add(o, hw, "psu_12v_a", 0, v, Aggregate.Max);
        }
    }
}
