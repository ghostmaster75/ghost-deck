using System.Runtime.InteropServices;

namespace GhostDeck.Sensors;

/// <summary>Minimal Windows service host (no extra NuGet package).</summary>
internal static class ServiceHost
{
    public const string ServiceName = "GhostDeckSensors";
    private const int Stopped = 1, StartPending = 2, StopPending = 3, Running = 4;
    private const int ControlStop = 1, ControlShutdown = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct Status { public int Type, State, Accepted, ExitCode, SpecificCode, CheckPoint, WaitHint; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TableEntry { public IntPtr Name; public IntPtr Proc; }

    private delegate void ServiceMain(int argc, IntPtr argv);
    private delegate int Handler(int control, int eventType, IntPtr data, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool StartServiceCtrlDispatcherW([In] TableEntry[] table);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterServiceCtrlHandlerExW(string name, Handler handler, IntPtr context);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceStatus(IntPtr handle, ref Status status);

    private static readonly CancellationTokenSource Cts = new();
    private static Func<CancellationToken, Task>? _run;
    private static ServiceMain? _main;   // kept alive: native code holds the pointers
    private static Handler? _handler;
    private static IntPtr _handle;

    public static bool Run(Func<CancellationToken, Task> run)
    {
        _run = run;
        _main = ServiceEntry;
        var table = new TableEntry[]
        {
            new() { Name = Marshal.StringToHGlobalUni(ServiceName), Proc = Marshal.GetFunctionPointerForDelegate(_main) },
            default
        };
        return StartServiceCtrlDispatcherW(table);
    }

    private static void Report(int state, int exitCode = 0)
    {
        var s = new Status
        {
            Type = 0x10, State = state, ExitCode = exitCode, WaitHint = 15000,
            Accepted = state == Running ? 0x1 | 0x4 : 0
        };
        SetServiceStatus(_handle, ref s);
    }

    private static void ServiceEntry(int argc, IntPtr argv)
    {
        _handler = (control, _, _, _) =>
        {
            if (control is ControlStop or ControlShutdown) { Report(StopPending); Cts.Cancel(); }
            return 0;
        };
        _handle = RegisterServiceCtrlHandlerExW(ServiceName, _handler, IntPtr.Zero);
        if (_handle == IntPtr.Zero) return;

        Report(StartPending);
        var exit = 0;
        try
        {
            var task = Task.Run(() => _run!(Cts.Token));
            Report(Running);
            task.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Write($"fatal: {ex}"); exit = 1; }
        Report(Stopped, exit);
    }
}
