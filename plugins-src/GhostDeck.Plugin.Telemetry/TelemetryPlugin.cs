using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using GhostDeck.Contracts;
using LibreHardwareMonitor.Hardware;

namespace GhostDeck.Plugin.Telemetry;

public sealed record SensorDefinition(
    string Key,
    string Label,
    string Unit,
    double Min,
    double Max,
    string Category,
    string SourceHint = "auto",
    bool Optional = false
);

public sealed class TelemetryPlugin : IDeckPlugin
{
    private IPluginHostContext? _ctx;
    private TimeSpan _prevCpuTime;
    private DateTime _prevSampleUtc;
    private readonly ConcurrentDictionary<string, object?> _latestValues = new(StringComparer.OrdinalIgnoreCase);
    private Computer? _lhmComputer;
    private bool _hasNvidiaGpuThisCycle;
    private readonly object _lhmLock = new();
    private readonly object _logLock = new();
    private readonly string _logPath;
    private bool _debugEnabled;
    private bool _dumpedOnce;

    public TelemetryPlugin(string? logDirectory = null, bool? debugOverride = null)
    {
        var envDebug = ParseNullableBool(Environment.GetEnvironmentVariable("GHOSTDECK_DEBUG_TELEMETRY"));
#if DEBUG
        _debugEnabled = debugOverride ?? envDebug ?? true;
#else
        _debugEnabled = debugOverride ?? envDebug ?? false;
#endif

        var baseDir = logDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GhostDeck",
            "logs");
        _logPath = Path.Combine(baseDir, "telemetry-debug.log");
    }

    public bool IsDebugEnabled
    {
        get { lock (_logLock) return _debugEnabled; }
    }

    public string LogFilePath => _logPath;

    public void SetDebugEnabled(bool enabled)
    {
        lock (_logLock)
        {
            _debugEnabled = enabled;
        }
        if (enabled)
        {
            WriteDebugLine($"Debug logging ENABLED at {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} (logPath={_logPath})");
        }
    }

    public static readonly IReadOnlyList<SensorDefinition> Catalog =
    [
        // Core / Base
        new("clock", "System Clock", "", 0, 24, "Time", "system", false),
        new("uptime_hours", "System Uptime", "h", 0, 1000, "System", "system", false),
        new("agent_mem_mb", "Agent RAM", "MB", 0, 4096, "System", "process", false),

        // CPU
        new("cpu_load_pct", "CPU Usage", "%", 0, 100, "CPU", "lhm", false),
        new("agent_cpu_pct", "Agent CPU", "%", 0, 100, "CPU", "process", false),
        new("cpu_temp_c", "CPU Package Temp", "°C", 0, 115, "CPU Temp", "lhm/hwmon/wmi", false),
        new("cpu_tctl_c", "CPU Tctl / Die Temp", "°C", 0, 115, "CPU Temp", "lhm/hwmon", true),
        new("cpu_power_w", "CPU Package Power", "W", 0, 350, "CPU Power", "lhm/hwmon", false),
        new("cpu_freq_mhz", "CPU Clock", "MHz", 0, 6200, "CPU", "lhm/os", true),

        // RAM
        new("ram_used_pct", "RAM Usage", "%", 0, 100, "Memory", "os/lhm", false),
        new("ram_used_gb", "RAM Used", "GB", 0, 256, "Memory", "os/lhm", false),
        new("ram_total_gb", "Total RAM", "GB", 0, 256, "Memory", "os/lhm", false),

        // GPU
        new("gpu_util", "GPU Usage", "%", 0, 100, "GPU", "lhm/nvidia-smi", false),
        new("gpu_temp", "GPU Core Temp", "°C", 0, 110, "GPU Temp", "lhm/nvidia-smi", false),
        new("gpu_hotspot_c", "GPU HotSpot Temp", "°C", 0, 125, "GPU Temp", "lhm/custom", true),
        new("gpu_mem_temp_c", "GPU VRAM Temp", "°C", 0, 120, "GPU Temp", "lhm/custom", true),
        new("gpu_vram_mb", "GPU VRAM Used", "MB", 0, 32768, "GPU Memory", "lhm/nvidia-smi", false),
        new("gpu_vram_pct", "GPU VRAM Usage", "%", 0, 100, "GPU Memory", "lhm/nvidia-smi", false),
        new("gpu_power_w", "GPU Power Draw", "W", 0, 750, "GPU Power", "lhm/nvidia-smi", false),
        new("gpu_clock_mhz", "GPU Core Clock", "MHz", 0, 3600, "GPU", "lhm/nvidia-smi", true),
        new("gpu_fan_pct", "GPU Fan Duty", "%", 0, 100, "GPU Fans", "lhm/nvidia-smi", true),
        new("gpu_fan_rpm", "GPU Fan RPM", "RPM", 0, 4500, "GPU Fans", "lhm/custom", true),

        // Temps (Mobo / Chipset / NVMe / Case / Liquid)
        new("mobo_temp_c", "Motherboard / VRM Temp", "°C", 0, 105, "Temps", "lhm/hwmon", true),
        new("chipset_temp_c", "Chipset Temp", "°C", 0, 105, "Temps", "lhm/hwmon", true),
        new("ssd_temp_c", "NVMe / Storage Temp", "°C", 0, 95, "Temps", "lhm/hwmon", true),
        new("case_temp_c", "Case / Ambient Temp", "°C", 0, 85, "Temps", "lhm/hwmon", true),
        new("water_temp_c", "Loop / Coolant Temp", "°C", 0, 75, "Temps", "lhm/hwmon", true),

        // Fans & Pump (RPM)
        new("fan_cpu_rpm", "CPU Fan / AIO Pump RPM", "RPM", 0, 4500, "Fans", "lhm/hwmon", true),
        new("fan_case1_rpm", "Case Fan 1 RPM", "RPM", 0, 3500, "Fans", "lhm/hwmon", true),
        new("fan_case2_rpm", "Case Fan 2 RPM", "RPM", 0, 3500, "Fans", "lhm/hwmon", true),
        new("fan_case3_rpm", "Case Fan 3 RPM", "RPM", 0, 3500, "Fans", "lhm/hwmon", true),
        new("fan_case4_rpm", "Case Fan 4 RPM", "RPM", 0, 3500, "Fans", "lhm/hwmon", true),
        new("pump_rpm", "Pump RPM", "RPM", 0, 5000, "Fans", "lhm/hwmon", true),
        new("fan_avg_rpm", "Avg System Fan RPM", "RPM", 0, 4000, "Fans", "lhm/hwmon", true),

        // System / PSU Power (W)
        new("system_power_w", "Total System Power", "W", 0, 1400, "Power", "lhm/custom", true),
        new("psu_power_w", "PSU / Wall Power", "W", 0, 1600, "Power", "lhm/custom", true),

        // Current / Amperaggi (A)
        new("cpu_current_a", "CPU Current", "A", 0, 400, "Current", "lhm/hwmon", true),
        new("gpu_current_a", "GPU Current", "A", 0, 600, "Current", "lhm/hwmon", true),
        new("psu_12v_a", "12V Rail Current", "A", 0, 150, "Current", "lhm/hwmon", true),
        new("system_current_a", "System Current", "A", 0, 200, "Current", "lhm/hwmon", true)
    ];

    private sealed class UpdateVisitor : IVisitor
    {
        public void VisitComputer(IComputer computer) => computer.Traverse(this);
        public void VisitHardware(IHardware hardware)
        {
            hardware.Update();
            foreach (var sub in hardware.SubHardware)
                sub.Accept(this);
        }
        public void VisitSensor(ISensor sensor) { }
        public void VisitParameter(IParameter parameter) { }
    }

    public string Id => "telemetry";
    public string Name => "CPU, RAM, GPU, Temps, Wattages, Currents & Fan RPM Telemetry (LibreHardwareMonitor)";
    public IReadOnlyCollection<string> SupportedKinds { get; } = ["telemetry_refresh"];

    public Task InitializeAsync(IPluginHostContext context, CancellationToken ct)
    {
        _ctx = context;
        _prevCpuTime = Process.GetCurrentProcess().TotalProcessorTime;
        _prevSampleUtc = DateTime.UtcNow;

        LogDebug($"Init | IsAdmin={IsRunningAsAdministrator()} | Debug={IsDebugEnabled}");

        if (OperatingSystem.IsWindows())
            EnsureLibreHardwareMonitorInitialized();

        PublishSnapshot();
        return Task.CompletedTask;
    }

    private void EnsureLibreHardwareMonitorInitialized()
    {
        lock (_lhmLock)
        {
            if (_lhmComputer is not null) return;
            try
            {
                var comp = new Computer
                {
                    IsCpuEnabled = true,
                    IsGpuEnabled = true,
                    IsMemoryEnabled = true,
                    IsMotherboardEnabled = true,
                    IsControllerEnabled = true,
                    IsStorageEnabled = true,
                    IsPsuEnabled = true
                };
                EnsureFreshHawkDriver();
                comp.Open();
                comp.Accept(new UpdateVisitor());
                _lhmComputer = comp;
                DumpFullHardwareAndSensorsOnce(comp);
            }
            catch (Exception ex)
            {
                LogDebug($"ERROR LHM Open: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    public async Task StartBackgroundAsync(CancellationToken ct)
    {
        // LHM sampling can block for tens of seconds when the SuperIO/EC reads
        // time out (stale HAWK driver on a non-elevated agent). Keep it on its
        // own task so the fast 2s publish loop is never starved by it.
        var lhmLoop = Task.Run(() => RunLhmLoopAsync(ct), CancellationToken.None);

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (!ct.IsCancellationRequested && await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try
            {
                PublishSnapshot();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[telemetry] snapshot error: {ex.GetType().Name}: {ex.Message}");
                LogDebug($"ERROR snapshot: {ex}");
            }
        }

        try { await lhmLoop.ConfigureAwait(false); }
        catch (Exception ex)
        {
            Console.WriteLine($"[telemetry] LHM loop error: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task RunLhmLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (!ct.IsCancellationRequested && await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            if (!OperatingSystem.IsWindows()) continue;
            try
            {
                TrySampleLibreHardwareMonitorDirect();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[telemetry] LHM sample error: {ex.GetType().Name}: {ex.Message}");
                LogDebug($"ERROR LHM: {ex}");
            }
        }
    }

    public Task<ActionExecutionResult> ExecuteAsync(ActionExecutionRequest request, CancellationToken ct)
    {
        PublishSnapshot();
        return Task.FromResult(ActionExecutionResult.Success("telemetry refreshed"));
    }

    public void IngestExternalValues(IDictionary<string, object?> values)
    {
        if (_ctx is null || values is null) return;
        foreach (var (k, v) in values)
        {
            if (string.IsNullOrWhiteSpace(k)) continue;
            if (v is JsonElement je)
            {
                if (je.ValueKind == JsonValueKind.Number && je.TryGetDouble(out var d))
                {
                    var rounded = Math.Round(d, 1);
                    _latestValues[k] = rounded;
                    _ctx.PublishState(k, rounded);
                    continue;
                }
                if (je.ValueKind == JsonValueKind.String)
                {
                    var s = je.GetString();
                    if (s is not null && double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
                    {
                        var rounded = Math.Round(parsed, 1);
                        _latestValues[k] = rounded;
                        _ctx.PublishState(k, rounded);
                    }
                    else
                    {
                        _latestValues[k] = s;
                        _ctx.PublishState(k, s);
                    }
                    continue;
                }
            }
            _latestValues[k] = v;
            _ctx.PublishState(k, v);
        }
    }

    public Dictionary<string, object?> GetLatestValuesSnapshot() =>
        new(_latestValues, StringComparer.OrdinalIgnoreCase);

    private void PublishValue(string key, object? value)
    {
        if (_ctx is null) return;
        _latestValues[key] = value;
        _ctx.PublishState(key, value);
    }

    private void PublishSnapshot()
    {
        if (_ctx is null) return;

        var sw = Stopwatch.StartNew();

        double procMb = Math.Round(Environment.WorkingSet / (1024.0 * 1024.0), 1);
        double uptimeHours = Math.Round(Environment.TickCount64 / 3600000.0, 1);

        var now = DateTime.UtcNow;
        using var proc = Process.GetCurrentProcess();
        var cpuNow = proc.TotalProcessorTime;
        var elapsedMs = (now - _prevSampleUtc).TotalMilliseconds;
        double agentCpuPct = elapsedMs > 0
            ? Math.Round(Math.Clamp(((cpuNow - _prevCpuTime).TotalMilliseconds / (elapsedMs * Environment.ProcessorCount)) * 100.0, 0, 100), 1)
            : 0;
        _prevCpuTime = cpuNow;
        _prevSampleUtc = now;

        PublishValue("clock", DateTime.Now.ToString("HH:mm:ss"));
        PublishValue("agent_mem_mb", procMb);
        PublishValue("agent_cpu_pct", agentCpuPct);
        PublishValue("uptime_hours", uptimeHours);

        if (OperatingSystem.IsWindows())
        {
            TrySampleWindowsNativeMemory();
            // LHM sampling runs on its own task (RunLhmLoopAsync) so a slow
            // SuperIO/EC cycle can never stall the fast publish loop.
        }
        else if (OperatingSystem.IsLinux())
        {
            TrySampleSystemMemory();
            TrySampleLinuxHwmonAndThermal();
        }

        TrySampleNvidiaGpu();

        sw.Stop();

        if (IsDebugEnabled)
        {
            var keys = _latestValues
                .Where(kv => kv.Key.Contains("temp", StringComparison.OrdinalIgnoreCase) ||
                             kv.Key.Contains("fan", StringComparison.OrdinalIgnoreCase) ||
                             kv.Key.Contains("pump", StringComparison.OrdinalIgnoreCase) ||
                             kv.Key.Contains("power", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
            LogDebug($"Snapshot ({sw.ElapsedMilliseconds}ms) | {JsonSerializer.Serialize(keys)}");
        }
    }

    private void TrySampleWindowsNativeMemory()
    {
        try
        {
            var memStatus = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref memStatus) && memStatus.ullTotalPhys > 0)
            {
                var totGb = Math.Round(memStatus.ullTotalPhys / (1024.0 * 1024.0 * 1024.0), 1);
                var availGb = Math.Round(memStatus.ullAvailPhys / (1024.0 * 1024.0 * 1024.0), 1);
                var usedGb = Math.Max(0, Math.Round(totGb - availGb, 1));
                var pct = Math.Round(Math.Clamp(((memStatus.ullTotalPhys - memStatus.ullAvailPhys) / (double)memStatus.ullTotalPhys) * 100.0, 0, 100), 1);

                PublishValue("ram_total_gb", totGb);
                PublishValue("ram_used_gb", usedGb);
                PublishValue("ram_used_pct", pct);
            }
        }
        catch (Exception ex)
        {
            LogDebug($"ERROR NativeMemory: {ex.Message}");
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    // --- HAWK kernel driver service control (BlackSharp.Driver / LHM) ---
    // BlackSharp.Driver (LHM's hardware-access layer) requires a FRESH start of the
    // HAWK service: it extracts HAWK.sys, verifies the hash, starts the service and
    // then requires the control device to be ABSENT (RequireAbsentDevice). A hard-killed
    // agent skips Dispose(), so StopServiceOnDispose never runs and HAWK is left Running
    // with the previous HAWK.sys still loaded in memory. The next Computer.Open() then
    // cannot reload the driver, and SuperIO/EC/DIMM/Tctl reads time out (~43s cycles)
    // and return 0. Stopping the service here guarantees a clean driver start.

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_STOP = 0x0020;
    private const uint SERVICE_CONTROL_STOP = 0x0001;
    private const uint SERVICE_STOPPED = 0x00000001;
    private const uint SERVICE_START_PENDING = 0x00000002;
    private const uint SERVICE_STOP_PENDING = 0x00000003;
    private const uint SERVICE_RUNNING = 0x00000004;
    private const uint SERVICE_CONTINUE_PENDING = 0x00000005;
    private const uint SERVICE_PAUSE_PENDING = 0x00000006;
    private const uint SERVICE_PAUSED = 0x00000007;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr OpenService(IntPtr scmHandle, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr serviceHandle, ref SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(IntPtr serviceHandle, uint control, ref SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    /// <summary>
    /// Stops the HAWK kernel driver service if it is currently loaded, so that
    /// BlackSharp.Driver performs a fresh driver start on the next <c>Computer.Open()</c>.
    /// Safe to call when the service does not exist yet (first run) or is already stopped.
    /// </summary>
    private void EnsureFreshHawkDriver()
    {
        IntPtr scm = IntPtr.Zero;
        IntPtr svc = IntPtr.Zero;
        try
        {
            scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero)
            {
                LogDebug($"WARN EnsureFreshHawkDriver: OpenSCManager failed (win32={Marshal.GetLastWin32Error()})");
                return;
            }

            svc = OpenService(scm, "HAWK", SERVICE_QUERY_STATUS | SERVICE_STOP);
            if (svc == IntPtr.Zero)
            {
                // Service not registered yet (first run) - BlackSharp.Driver will create it.
                return;
            }

            var status = new SERVICE_STATUS();
            if (!QueryServiceStatus(svc, ref status))
            {
                LogDebug($"WARN EnsureFreshHawkDriver: QueryServiceStatus failed (win32={Marshal.GetLastWin32Error()})");
                return;
            }

            bool isLoaded = status.dwCurrentState is SERVICE_RUNNING or SERVICE_PAUSED
                or SERVICE_START_PENDING or SERVICE_STOP_PENDING
                or SERVICE_CONTINUE_PENDING or SERVICE_PAUSE_PENDING;
            if (!isLoaded)
                return; // already stopped - nothing to do

            if (status.dwCurrentState is SERVICE_RUNNING or SERVICE_PAUSED)
            {
                // ControlService(STOP) via P/Invoke keeps returning ERROR_INVALID_HANDLE
                // (win32=6) even though the same handle works for QueryServiceStatus, so we
                // shell out to sc.exe instead. The agent runs elevated (scheduled task with
                // RunLevel Highest), which is what the HAWK service security descriptor
                // requires for the STOP right.
                if (!StopHawkServiceViaSc())
                {
                    LogDebug("WARN EnsureFreshHawkDriver: sc.exe stop HAWK failed; HAWK left running");
                    return;
                }
            }

            // Wait (bounded) for the service to reach STOPPED so the driver is fully unloaded.
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(100);
                if (!QueryServiceStatus(svc, ref status)) break;
                if (status.dwCurrentState == SERVICE_STOPPED) break;
            }

            LogDebug($"HAWK driver service stopped for fresh start (final state={status.dwCurrentState})");
        }
        catch (Exception ex)
        {
            LogDebug($"WARN EnsureFreshHawkDriver: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (svc != IntPtr.Zero) CloseServiceHandle(svc);
            if (scm != IntPtr.Zero) CloseServiceHandle(scm);
        }
    }

    /// <summary>
    /// Stops the HAWK kernel driver service by shelling out to sc.exe. Used instead of the
    /// ControlService P/Invoke, which returns ERROR_INVALID_HANDLE (win32=6) for unclear
    /// reasons. The agent runs elevated, so sc.exe inherits the required STOP permission.
    /// </summary>
    private bool StopHawkServiceViaSc()
    {
        try
        {
            var psi = new ProcessStartInfo("sc.exe", "stop HAWK")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            LogDebug($"HAWK stop via sc.exe: exit={proc.ExitCode} out=[{stdout.Trim()}] err=[{stderr.Trim()}]");
            return proc.ExitCode == 0;
        }
        catch (Exception ex)
        {
            LogDebug($"WARN StopHawkServiceViaSc: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private void TrySampleLibreHardwareMonitorDirect()
    {
        EnsureLibreHardwareMonitorInitialized();
        lock (_lhmLock)
        {
            if (_lhmComputer is null) return;
            try
            {
                _lhmComputer.Accept(new UpdateVisitor());
                DumpFullHardwareAndSensorsOnce(_lhmComputer);

                var fans = new List<double>();
                double vramUsedMb = 0;
                double vramTotalMb = 0;

                // Detect a discrete NVIDIA GPU once per cycle so the iGPU-vs-dGPU
                // choice is stable across cycles (independent of _latestValues).
                _hasNvidiaGpuThisCycle = false;
                foreach (var hw in _lhmComputer.Hardware)
                {
                    if (hw.HardwareType == HardwareType.GpuNvidia) { _hasNvidiaGpuThisCycle = true; break; }
                    foreach (var sub in hw.SubHardware)
                        if (sub.HardwareType == HardwareType.GpuNvidia) { _hasNvidiaGpuThisCycle = true; break; }
                    if (_hasNvidiaGpuThisCycle) break;
                }

                foreach (var hw in _lhmComputer.Hardware)
                {
                    CollectHardwareSensors(hw, fans, ref vramUsedMb, ref vramTotalMb);
                    foreach (var sub in hw.SubHardware)
                        CollectHardwareSensors(sub, fans, ref vramUsedMb, ref vramTotalMb);
                }

                // Fallback: if no "package" temperature sensor exists anywhere,
                // use Tctl/Tdie as the CPU temperature so the tile never goes empty.
                if (!_latestValues.ContainsKey("cpu_temp_c")
                    && _latestValues.TryGetValue("cpu_tctl_c", out var tctlObj) && tctlObj is double tctl)
                {
                    PublishValue("cpu_temp_c", tctl);
                }

                if (vramUsedMb > 0 && vramTotalMb > 0)
                {
                    PublishValue("gpu_vram_mb", Math.Round(vramUsedMb, 0));
                    PublishValue("gpu_vram_pct", Math.Round((vramUsedMb / vramTotalMb) * 100.0, 1));
                }

                if (fans.Count > 0)
                {
                    PublishValue("fan_avg_rpm", Math.Round(fans.Average(), 0));
                }
            }
            catch (Exception ex)
            {
                LogDebug($"ERROR LHM cycle: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private void CollectHardwareSensors(IHardware hw, List<double> fans, ref double vramUsedMb, ref double vramTotalMb)
    {
        var hwType = hw.HardwareType;

        // Pick the GPU to read: prefer NVIDIA (discrete dGPU) over iGPU.
        // _hasNvidiaGpuThisCycle is computed once per collection cycle, so this
        // decision is stable across cycles (no reliance on _latestValues state).
        bool isTargetGpu = false;
        if (hwType == HardwareType.GpuNvidia)
            isTargetGpu = true;
        else if (hwType == HardwareType.GpuAmd || hwType == HardwareType.GpuIntel)
            isTargetGpu = !_hasNvidiaGpuThisCycle;

        foreach (var s in hw.Sensors)
        {
            if (!s.Value.HasValue || float.IsNaN(s.Value.Value) || float.IsInfinity(s.Value.Value)) continue;
            var rawDouble = (double)s.Value.Value;
            var val = Math.Round(rawDouble, 1);
            var n = (s.Name ?? "").ToLowerInvariant();

            switch (s.SensorType)
            {
                case SensorType.Temperature:
                    if (hwType == HardwareType.Cpu)
                    {
                        // cpu_tctl_c <- Tctl/Tdie (AMD die sensor).
                        // cpu_temp_c <- "package" sensor only (Intel exposes one here;
                        // on AMD the EC exposes "CPU Package", handled in the EC branch
                        // below, with a Tctl fallback at end of cycle).
                        if (n.Contains("tctl") || n.Contains("tdie"))
                            PublishValue("cpu_tctl_c", val);
                        if (n.Contains("package"))
                            PublishValue("cpu_temp_c", val);
                    }
                    else if (hwType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel && isTargetGpu)
                    {
                        if (n.Contains("hotspot"))
                            PublishValue("gpu_hotspot_c", val);
                        else if (n.Contains("memory") || n.Contains("vram"))
                            PublishValue("gpu_mem_temp_c", val);
                        else
                            PublishValue("gpu_temp", Math.Round(val, 0));
                    }
                    else if (hwType == HardwareType.Motherboard)
                    {
                        if (n.Contains("vrm")) PublishValue("mobo_temp_c", val);
                        else if (n.Contains("chipset") || n.Contains("pch")) PublishValue("chipset_temp_c", val);
                        else if (n.Contains("water") || n.Contains("coolant") || n.Contains("liquid")) PublishValue("water_temp_c", val);
                        else if (n.Contains("case") || n.Contains("ambient")) PublishValue("case_temp_c", val);
                        else PublishValue("mobo_temp_c", val);
                    }
                    else if (hwType == HardwareType.Storage)
                    {
                        PublishValue("ssd_temp_c", val);
                    }
                    else if (n.Contains("cpu") && n.Contains("package"))
                    {
                        // EC "CPU Package" sensor: AMD platforms expose the package
                        // temperature via the Embedded Controller, not the Cpu hardware.
                        PublishValue("cpu_temp_c", val);
                    }
                    else if (n.Contains("water") || n.Contains("coolant") || n.Contains("liquid"))
                    {
                        PublishValue("water_temp_c", val);
                    }
                    else if (n.Contains("case") || n.Contains("ambient"))
                    {
                        PublishValue("case_temp_c", val);
                    }
                    break;

                case SensorType.Power:
                    if (hwType == HardwareType.Cpu && (n.Contains("package") || n.Contains("cpu")))
                        PublishValue("cpu_power_w", val);
                    else if (hwType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel && isTargetGpu)
                    {
                        // Prefer the full-package power sensor; pin/SoC rails are a subset.
                        var existing = _latestValues.TryGetValue("gpu_power_w", out var prev) && prev is double pw ? pw : 0;
                        if (n.Contains("package") || val >= existing)
                            PublishValue("gpu_power_w", val);
                    }
                    else if (hwType == HardwareType.Psu)
                        PublishValue("psu_power_w", val);
                    else if (n.Contains("total") || n.Contains("system"))
                        PublishValue("system_power_w", val);
                    break;

                case SensorType.Current:
                    if (hwType == HardwareType.Cpu)
                        PublishValue("cpu_current_a", Math.Round(rawDouble, 2));
                    else if (hwType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel && isTargetGpu)
                        PublishValue("gpu_current_a", Math.Round(rawDouble, 2));
                    else if (hwType == HardwareType.Psu || n.Contains("12v"))
                        PublishValue("psu_12v_a", Math.Round(rawDouble, 2));
                    else
                        PublishValue("system_current_a", Math.Round(rawDouble, 2));
                    break;

                case SensorType.Control:
                    // Fan duty (%) from GPU control sensors.
                    if (hwType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel && isTargetGpu)
                        PublishValue("gpu_fan_pct", Math.Round(rawDouble, 0));
                    break;

                case SensorType.Fan:
                    var rpm = Math.Round(val, 0);
                    if (rpm > 0) fans.Add(rpm);
                    if (hwType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel && isTargetGpu)
                        PublishValue("gpu_fan_rpm", rpm);
                    else if (n.Contains("pump") || n.Contains("aio"))
                        PublishValue("pump_rpm", rpm);
                    else if (n.Contains("cpu"))
                        PublishValue("fan_cpu_rpm", rpm);
                    else
                    {
                        if (!_latestValues.ContainsKey("fan_case1_rpm")) PublishValue("fan_case1_rpm", rpm);
                        else if (!_latestValues.ContainsKey("fan_case2_rpm")) PublishValue("fan_case2_rpm", rpm);
                        else if (!_latestValues.ContainsKey("fan_case3_rpm")) PublishValue("fan_case3_rpm", rpm);
                        else if (!_latestValues.ContainsKey("fan_case4_rpm")) PublishValue("fan_case4_rpm", rpm);
                    }
                    break;

                case SensorType.Clock:
                    if (hwType == HardwareType.Cpu && (n.Contains("core") || n.Contains("cpu")))
                        PublishValue("cpu_freq_mhz", Math.Round(val, 0));
                    else if (hwType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel && isTargetGpu && n.Contains("core"))
                        PublishValue("gpu_clock_mhz", Math.Round(val, 0));
                    break;

                case SensorType.Load:
                    if (hwType == HardwareType.Cpu && n.Contains("total"))
                        PublishValue("cpu_load_pct", val);
                    else if (hwType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel && isTargetGpu && n.Contains("core"))
                        PublishValue("gpu_util", Math.Round(val, 0));
                    else if (hwType == HardwareType.Memory && n.Contains("memory"))
                        PublishValue("ram_used_pct", val);
                    break;

                case SensorType.Data:
                    if (hwType == HardwareType.Memory)
                    {
                        // LHM reports RAM Data sensors in bytes -> convert to GB.
                        if (n.Contains("used")) PublishValue("ram_used_gb", Math.Round(val / (1024.0 * 1024.0 * 1024.0), 1));
                        else if (n.Contains("available"))
                        {
                            var availGb = val / (1024.0 * 1024.0 * 1024.0);
                            if (_latestValues.TryGetValue("ram_used_gb", out var uObj) && uObj is double uGb)
                                PublishValue("ram_total_gb", Math.Round(uGb + availGb, 1));
                        }
                    }
                    else if (hwType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel && isTargetGpu)
                    {
                        // LHM reports VRAM Data sensors in bytes -> convert to MB.
                        if (n.Contains("memory used")) vramUsedMb = val / (1024.0 * 1024.0);
                        else if (n.Contains("memory total")) vramTotalMb = val / (1024.0 * 1024.0);
                    }
                    break;


            }
        }
    }

    private void DumpFullHardwareAndSensorsOnce(Computer comp)
    {
        if (!IsDebugEnabled || _dumpedOnce) return;
        _dumpedOnce = true;

        var sb = new StringBuilder();
        sb.AppendLine($"=== ONE-SHOT LHM DUMP (HardwareCount={comp.Hardware.Count}) ===");
        foreach (var hw in comp.Hardware)
        {
            AppendHardwareDump(sb, hw, indent: "  ");
            foreach (var sub in hw.SubHardware)
                AppendHardwareDump(sb, sub, indent: "      ");
        }
        sb.AppendLine("=== END ONE-SHOT LHM DUMP ===");
        WriteDebugLine(sb.ToString().TrimEnd());
    }

    private static void AppendHardwareDump(StringBuilder sb, IHardware hw, string indent)
    {
        sb.AppendLine($"{indent}[{hw.HardwareType}] '{hw.Name}' Id={hw.Identifier} Sensors={hw.Sensors.Length} SubHW={hw.SubHardware.Length}");
        foreach (var s in hw.Sensors)
        {
            var raw = s.Value.HasValue
                ? s.Value.Value.ToString("0.###", CultureInfo.InvariantCulture)
                : "NULL";
            sb.AppendLine($"{indent}  - {s.SensorType} | '{s.Name}' | Id={s.Identifier} | Raw={raw}");
        }
    }

    private void TrySampleSystemMemory()
    {
        try
        {
            if (File.Exists("/proc/meminfo"))
            {
                long memTotalKb = 0, memAvailKb = 0;
                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    if (line.StartsWith("MemTotal:"))
                        long.TryParse(new string(line.Where(char.IsDigit).ToArray()), out memTotalKb);
                    else if (line.StartsWith("MemAvailable:"))
                        long.TryParse(new string(line.Where(char.IsDigit).ToArray()), out memAvailKb);
                }
                if (memTotalKb > 0 && memAvailKb > 0)
                {
                    var usedGb = Math.Round((memTotalKb - memAvailKb) / (1024.0 * 1024.0), 1);
                    var totGb = Math.Round(memTotalKb / (1024.0 * 1024.0), 1);
                    var pct = Math.Round(((memTotalKb - memAvailKb) / (double)memTotalKb) * 100.0, 1);
                    PublishValue("ram_used_gb", usedGb);
                    PublishValue("ram_total_gb", totGb);
                    PublishValue("ram_used_pct", pct);
                }
            }
        }
        catch (Exception ex)
        {
            LogDebug($"ERROR /proc/meminfo: {ex.Message}");
        }
    }

    private void TrySampleNvidiaGpu()
    {
        try
        {
            var psi = new ProcessStartInfo("nvidia-smi", "--query-gpu=utilization.gpu,temperature.gpu,memory.used,memory.total,power.draw,clocks.current.graphics,fan.speed --format=csv,noheader,nounits")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p is null) return;
            if (!p.WaitForExit(900)) { try { p.Kill(); } catch { } return; }
            if (p.ExitCode != 0) return;

            var line = p.StandardOutput.ReadLine();
            if (string.IsNullOrWhiteSpace(line)) return;
            var parts = line.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length >= 4)
            {
                if (!_latestValues.ContainsKey("gpu_util") && double.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out var util))
                    PublishValue("gpu_util", Math.Round(util, 0));
                if (!_latestValues.ContainsKey("gpu_temp") && double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var temp))
                    PublishValue("gpu_temp", Math.Round(temp, 0));
                if (!_latestValues.ContainsKey("gpu_vram_mb") && double.TryParse(parts[2], NumberStyles.Any, CultureInfo.InvariantCulture, out var vramUsed))
                {
                    PublishValue("gpu_vram_mb", Math.Round(vramUsed, 0));
                    if (double.TryParse(parts[3], NumberStyles.Any, CultureInfo.InvariantCulture, out var vramTotal) && vramTotal > 0)
                        PublishValue("gpu_vram_pct", Math.Round((vramUsed / vramTotal) * 100.0, 1));
                }
                if (!_latestValues.ContainsKey("gpu_power_w") && parts.Length >= 5 && double.TryParse(parts[4], NumberStyles.Any, CultureInfo.InvariantCulture, out var powerW))
                    PublishValue("gpu_power_w", Math.Round(powerW, 1));
                if (!_latestValues.ContainsKey("gpu_clock_mhz") && parts.Length >= 6 && double.TryParse(parts[5], NumberStyles.Any, CultureInfo.InvariantCulture, out var clkMhz))
                    PublishValue("gpu_clock_mhz", Math.Round(clkMhz, 0));
                if (!_latestValues.ContainsKey("gpu_fan_pct") && parts.Length >= 7 && double.TryParse(parts[6], NumberStyles.Any, CultureInfo.InvariantCulture, out var fanPct))
                    PublishValue("gpu_fan_pct", Math.Round(fanPct, 0));
            }
        }
        catch { }
    }

    private void TrySampleLinuxHwmonAndThermal()
    {
        try
        {
            var fans = new List<double>();
            if (Directory.Exists("/sys/class/hwmon"))
            {
                foreach (var hwDir in Directory.GetDirectories("/sys/class/hwmon"))
                {
                    var chipName = File.Exists(Path.Combine(hwDir, "name"))
                        ? File.ReadAllText(Path.Combine(hwDir, "name")).Trim().ToLowerInvariant()
                        : "";

                    foreach (var tFile in Directory.GetFiles(hwDir, "temp*_input"))
                    {
                        if (!double.TryParse(File.ReadAllText(tFile).Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var rawMilli))
                            continue;
                        var degC = Math.Round(rawMilli / 1000.0, 1);
                        if (degC is <= -20 or >= 150) continue;

                        var idx = new string(Path.GetFileName(tFile).Where(char.IsDigit).ToArray());
                        var labelPath = Path.Combine(hwDir, $"temp{idx}_label");
                        var lbl = File.Exists(labelPath) ? File.ReadAllText(labelPath).Trim().ToLowerInvariant() : "";

                        if (chipName.Contains("k10temp") || chipName.Contains("coretemp") || chipName.Contains("zenpower") || lbl.Contains("tctl") || lbl.Contains("package") || lbl.Contains("core"))
                        {
                            if (lbl.Contains("tctl") || lbl.Contains("tdie"))
                                PublishValue("cpu_tctl_c", degC);
                            else
                                PublishValue("cpu_temp_c", degC);
                        }
                        else if (chipName.Contains("nvme") || lbl.Contains("composite") || lbl.Contains("nvme"))
                        {
                            PublishValue("ssd_temp_c", degC);
                        }
                        else if (chipName.Contains("nct") || chipName.Contains("it87") || chipName.Contains("asus") || lbl.Contains("sys") || lbl.Contains("mb") || lbl.Contains("board"))
                        {
                            if (lbl.Contains("vrm")) PublishValue("mobo_temp_c", degC);
                            else if (lbl.Contains("chipset") || lbl.Contains("pch")) PublishValue("chipset_temp_c", degC);
                            else PublishValue("mobo_temp_c", degC);
                        }
                        else if (lbl.Contains("water") || lbl.Contains("coolant") || lbl.Contains("liquid"))
                        {
                            PublishValue("water_temp_c", degC);
                        }
                        else if (lbl.Contains("case") || lbl.Contains("ambient"))
                        {
                            PublishValue("case_temp_c", degC);
                        }
                    }

                    foreach (var pFile in Directory.GetFiles(hwDir, "power*_input"))
                    {
                        if (!double.TryParse(File.ReadAllText(pFile).Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var rawUw))
                            continue;
                        var watts = Math.Round(rawUw / 1_000_000.0, 1);
                        if (watts is < 0 or > 2000) continue;

                        if (chipName.Contains("k10temp") || chipName.Contains("coretemp") || chipName.Contains("zenpower") || chipName.Contains("rapl"))
                            PublishValue("cpu_power_w", watts);
                        else if (chipName.Contains("amdgpu") || chipName.Contains("nouveau"))
                            PublishValue("gpu_power_w", watts);
                    }

                    foreach (var cFile in Directory.GetFiles(hwDir, "curr*_input"))
                    {
                        if (!double.TryParse(File.ReadAllText(cFile).Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var rawMa))
                            continue;
                        var amps = Math.Round(rawMa / 1000.0, 2);
                        if (amps is < 0 or > 1000) continue;

                        if (chipName.Contains("k10temp") || chipName.Contains("coretemp") || chipName.Contains("zenpower") || chipName.Contains("rapl"))
                            PublishValue("cpu_current_a", amps);
                        else if (chipName.Contains("amdgpu") || chipName.Contains("nouveau"))
                            PublishValue("gpu_current_a", amps);
                    }

                    int fanSlot = 0;
                    foreach (var fFile in Directory.GetFiles(hwDir, "fan*_input").OrderBy(x => x))
                    {
                        if (!double.TryParse(File.ReadAllText(fFile).Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var rpm))
                            continue;
                        rpm = Math.Round(rpm, 0);
                        if (rpm is < 0 or > 12000) continue;
                        if (rpm > 0) fans.Add(rpm);

                        var idx = new string(Path.GetFileName(fFile).Where(char.IsDigit).ToArray());
                        var labelPath = Path.Combine(hwDir, $"fan{idx}_label");
                        var lbl = File.Exists(labelPath) ? File.ReadAllText(labelPath).Trim().ToLowerInvariant() : "";

                        if (lbl.Contains("pump") || lbl.Contains("aio"))
                            PublishValue("pump_rpm", rpm);
                        else if (lbl.Contains("cpu"))
                            PublishValue("fan_cpu_rpm", rpm);
                        else
                        {
                            fanSlot++;
                            if (fanSlot == 1) PublishValue("fan_case1_rpm", rpm);
                            else if (fanSlot == 2) PublishValue("fan_case2_rpm", rpm);
                            else if (fanSlot == 3) PublishValue("fan_case3_rpm", rpm);
                            else if (fanSlot == 4) PublishValue("fan_case4_rpm", rpm);
                        }
                    }
                }
            }

            if (fans.Count > 0)
            {
                PublishValue("fan_avg_rpm", Math.Round(fans.Average(), 0));
            }
        }
        catch { }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void LogDebug(string message)
    {
        if (!IsDebugEnabled) return;
        WriteDebugLine(message);
    }

    private void WriteDebugLine(string message)
    {
        try
        {
            lock (_logLock)
            {
                if (!_debugEnabled) return;
                var dir = Path.GetDirectoryName(_logPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.AppendAllText(
                    _logPath,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}",
                    Encoding.UTF8);
            }
        }
        catch { }
    }

    private static bool IsRunningAsAdministrator()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private static bool? ParseNullableBool(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => null
        };
    }

    public ValueTask DisposeAsync()
    {
        lock (_lhmLock)
        {
            try { _lhmComputer?.Close(); } catch { }
            _lhmComputer = null;
        }
        return ValueTask.CompletedTask;
    }
}