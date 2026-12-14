using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GhostDeck.Sensors;

public static class HawkDriver
{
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
    public static void EnsureFresh()
    {
        IntPtr scm = IntPtr.Zero;
        IntPtr svc = IntPtr.Zero;
        try
        {
            scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero)
            {
                Log.Write($"WARN HawkDriver: OpenSCManager failed (win32={Marshal.GetLastWin32Error()})");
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
                Log.Write($"WARN HawkDriver: QueryServiceStatus failed (win32={Marshal.GetLastWin32Error()})");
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
                // shell out to sc.exe instead. The sensor service runs as LocalSystem.
                if (!StopHawkServiceViaSc())
                {
                    Log.Write("WARN HawkDriver: sc.exe stop HAWK failed; HAWK left running");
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

            Log.Write($"HAWK driver service stopped for fresh start (final state={status.dwCurrentState})");
        }
        catch (Exception ex)
        {
            Log.Write($"WARN HawkDriver: {ex.GetType().Name}: {ex.Message}");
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
    /// reasons. The service runs as LocalSystem, so sc.exe can stop it.
    /// </summary>
    private static bool StopHawkServiceViaSc()
    {
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"), "stop HAWK")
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
            Log.Write($"HAWK stop via sc.exe: exit={proc.ExitCode} out=[{stdout.Trim()}] err=[{stderr.Trim()}]");
            return proc.ExitCode == 0;
        }
        catch (Exception ex)
        {
            Log.Write($"WARN StopHawkServiceViaSc: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }
}
