using System.Diagnostics;
using System.Security.Principal;

namespace GhostDeck.Agent;

public static class ElevationManager
{
    private const string TaskName = "GhostDeckAgentElevated";

    public static bool IsRunningAsAdmin()
    {
        if (!OperatingSystem.IsWindows()) return true;
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static bool EnsureElevated(string[] args)
    {
        if (!OperatingSystem.IsWindows() || IsRunningAsAdmin())
            return false;

        if (args.Contains("--no-elevate", StringComparer.OrdinalIgnoreCase))
            return false;

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
            return false;

        // First try starting via a pre-registered elevated scheduled task if present and not already attempted
        if (!args.Contains("--tried-task", StringComparer.OrdinalIgnoreCase))
        {
            if (TryStartFromScheduledTask(exePath))
                return true;
        }

        // Request UAC elevation once and register the elevated scheduled task for future runs
        try
        {
            var forwardArgs = args
                .Where(a => !string.Equals(a, "--tried-task", StringComparison.OrdinalIgnoreCase))
                .Append("--register-task");

            var psi = new ProcessStartInfo(exePath)
            {
                Arguments = string.Join(" ", forwardArgs.Select(QuoteArg)),
                UseShellExecute = true,
                Verb = "runas"
            };
            Process.Start(psi);
            return true;
        }
        catch
        {
            // User declined UAC or elevation unavailable; continue without elevation
            return false;
        }
    }

    public static void RegisterElevatedTaskIfNeeded(string[] args)
    {
        if (!OperatingSystem.IsWindows() || !IsRunningAsAdmin())
            return;

        if (!args.Contains("--register-task", StringComparer.OrdinalIgnoreCase))
            return;

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
            return;

        try
        {
            // Register a highest-privilege task that can be triggered on-demand without UAC prompt
            var userId = WindowsIdentity.GetCurrent().Name;
            var ps = $@"
$action = New-ScheduledTaskAction -Execute '{exePath.Replace("'", "''")}' -Argument '--no-elevate' -WorkingDirectory '{AppContext.BaseDirectory.Replace("'", "''")}';
$principal = New-ScheduledTaskPrincipal -UserId '{userId.Replace("'", "''")}' -LogonType Interactive -RunLevel Highest;
Register-ScheduledTask -TaskName '{TaskName}' -Action $action -Principal $principal -Force | Out-Null;
";
            var encodedPs = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(ps));
            var psi = new ProcessStartInfo("powershell", $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encodedPs}")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(4000);
        }
        catch { }
    }

    private static bool TryStartFromScheduledTask(string exePath)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks", $"/Run /TN \"{TaskName}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p is null) return false;
            p.WaitForExit(2000);
            if (p.ExitCode == 0)
            {
                // Give the scheduled task a moment to spawn the elevated process
                Thread.Sleep(600);
                return true;
            }
        }
        catch { }
        return false;
    }

    private static string QuoteArg(string arg) =>
        arg.Contains(' ') || arg.Contains('"') ? $"\"{arg.Replace("\"", "\\\"")}\"" : arg;
}
