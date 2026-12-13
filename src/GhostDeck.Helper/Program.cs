using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using GhostDeck.Contracts;

namespace GhostDeck.Helper;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var pipeName = GetArg(args, "--pipe") ?? DeckPaths.GetPipeName(AppContext.BaseDirectory);
        var parentPidStr = GetArg(args, "--parent-pid");
        int? parentPid = int.TryParse(parentPidStr, out var pid) ? pid : null;

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        if (parentPid.HasValue)
            _ = WatchParentAsync(parentPid.Value, cts);

        await LogAsync($"ghost-deck-helper started (pid={Environment.ProcessId}, pipe={pipeName}, parent={parentPid?.ToString() ?? "none"})");

        while (!cts.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(cts.Token).ConfigureAwait(false);
                await LogAsync("ghost-deck agent connected");
                await HandleSessionAsync(server, cts).ConfigureAwait(false);
                await LogAsync("ghost-deck agent disconnected");
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                await LogAsync($"pipe error: {ex.GetType().Name}: {ex.Message}");
                await Task.Delay(500, cts.Token).ConfigureAwait(false);
            }
        }

        await LogAsync("ghost-deck-helper exited cleanly");
        return 0;
    }

    private static async Task WatchParentAsync(int parentPid, CancellationTokenSource cts)
    {
        try
        {
            using var parent = Process.GetProcessById(parentPid);
            await parent.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch { }
        await LogAsync($"parent process {parentPid} exited; terminating helper");
        cts.Cancel();
    }

    private static async Task HandleSessionAsync(NamedPipeServerStream pipe, CancellationTokenSource cts)
    {
        using var writer = new ThreadSafeLineWriter(pipe);
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);

        await writer.WriteAsync(new IpcMessage("ready", Payload: JsonSerializer.SerializeToElement(new
        {
            pid = Environment.ProcessId,
            os = RuntimeInformation.OSDescription
        }, JsonLineCodec.Options)), cts.Token).ConfigureAwait(false);

        while (!cts.IsCancellationRequested && pipe.IsConnected)
        {
            var line = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            IpcMessage? msg;
            try { msg = JsonLineCodec.Decode<IpcMessage>(line); }
            catch (Exception ex)
            {
                await writer.WriteAsync(new IpcMessage("error", Payload: JsonSerializer.SerializeToElement(new { error = ex.Message }, JsonLineCodec.Options)), cts.Token).ConfigureAwait(false);
                continue;
            }
            if (msg is null) continue;

            switch (msg.Type)
            {
                case "ping":
                    await writer.WriteAsync(new IpcMessage("pong", msg.Id), cts.Token).ConfigureAwait(false);
                    break;

                case "shutdown":
                    await writer.WriteAsync(new IpcMessage("ack", msg.Id), cts.Token).ConfigureAwait(false);
                    cts.Cancel();
                    return;

                case "exec":
                    var req = msg.Payload.HasValue
                        ? msg.Payload.Value.Deserialize<ActionExecutionRequest>(JsonLineCodec.Options)
                        : null;
                    var result = req is null
                        ? ActionExecutionResult.Fail("invalid exec payload")
                        : ExecuteOsAction(req);
                    await writer.WriteAsync(new IpcMessage("result", msg.Id, JsonSerializer.SerializeToElement(result, JsonLineCodec.Options)), cts.Token).ConfigureAwait(false);
                    break;

                default:
                    await writer.WriteAsync(new IpcMessage("error", msg.Id, JsonSerializer.SerializeToElement(new { error = $"unknown type: {msg.Type}" }, JsonLineCodec.Options)), cts.Token).ConfigureAwait(false);
                    break;
            }
        }
    }

    private static ActionExecutionResult ExecuteOsAction(ActionExecutionRequest req)
    {
        try
        {
            return req.Kind.ToLowerInvariant() switch
            {
                "volume" => AdjustVolume(req.Target, req.Delta),
                "media" => SendMediaKey(req.Target),
                "hotkey" => SendHotkey(req.Target),
                "launch" => LaunchProcess(req.Target, req.Args),
                "shell" => RunShellCommand(req.Target, req.Args),
                _ => ActionExecutionResult.Fail($"unsupported helper action kind: {req.Kind}")
            };
        }
        catch (Exception ex)
        {
            return ActionExecutionResult.Fail(ex.Message);
        }
    }

    private static ActionExecutionResult LaunchProcess(string target, string? args)
    {
        var psi = new ProcessStartInfo(target)
        {
            UseShellExecute = true,
            Arguments = args ?? string.Empty
        };
        Process.Start(psi);
        return ActionExecutionResult.Success($"launched {target}");
    }

    private static ActionExecutionResult RunShellCommand(string command, string? args)
    {
        string shellExe;
        string shellArgs;
        if (OperatingSystem.IsWindows())
        {
            shellExe = "cmd.exe";
            shellArgs = $"/c {command} {args}".Trim();
        }
        else
        {
            shellExe = "/bin/sh";
            var combined = $"{command} {args}".Trim().Replace("\\", "\\\\").Replace("\"", "\\\"");
            shellArgs = $"-c \"{combined}\"";
        }

        var psi = new ProcessStartInfo(shellExe, shellArgs)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var p = Process.Start(psi);
        if (p is null) return ActionExecutionResult.Fail("failed to spawn shell");
        p.WaitForExit(5000);
        var stdout = p.StandardOutput.ReadToEnd().Trim();
        return p.ExitCode == 0
            ? ActionExecutionResult.Success(string.IsNullOrEmpty(stdout) ? "command ok" : stdout)
            : ActionExecutionResult.Fail($"exit={p.ExitCode}: {p.StandardError.ReadToEnd().Trim()}");
    }

    private static ActionExecutionResult AdjustVolume(string target, int delta)
    {
        if (OperatingSystem.IsWindows())
        {
            const byte VK_VOLUME_MUTE = 0xAD;
            const byte VK_VOLUME_DOWN = 0xAE;
            const byte VK_VOLUME_UP = 0xAF;

            if (target.Equals("mute", StringComparison.OrdinalIgnoreCase))
            {
                TapVirtualKey(VK_VOLUME_MUTE);
                return ActionExecutionResult.Success("toggled mute");
            }

            var steps = Math.Clamp(Math.Abs(delta == 0 ? 1 : delta), 1, 15);
            var vk = delta >= 0 ? VK_VOLUME_UP : VK_VOLUME_DOWN;
            for (int i = 0; i < steps; i++) TapVirtualKey(vk);
            return ActionExecutionResult.Success($"volume delta {delta} ({steps} steps)");
        }

        if (OperatingSystem.IsLinux())
        {
            var args = target.Equals("mute", StringComparison.OrdinalIgnoreCase)
                ? "set-sink-mute @DEFAULT_SINK@ toggle"
                : delta >= 0
                    ? $"set-sink-volume @DEFAULT_SINK@ {Math.Clamp(Math.Abs(delta == 0 ? 2 : delta), 1, 20)}%+"
                    : $"set-sink-volume @DEFAULT_SINK@ {Math.Clamp(Math.Abs(delta), 1, 20)}%-";
            var psi = new ProcessStartInfo("pactl", args) { UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi);
            p?.WaitForExit(2000);
            return p?.ExitCode == 0
                ? ActionExecutionResult.Success($"pactl {args}")
                : ActionExecutionResult.Fail("pactl failed");
        }

        return ActionExecutionResult.Fail("unsupported OS");
    }

    private static ActionExecutionResult SendMediaKey(string action)
    {
        if (OperatingSystem.IsWindows())
        {
            byte? vk = action.ToLowerInvariant() switch
            {
                "play_pause" or "playpause" => 0xB3,
                "next" => 0xB0,
                "prev" or "previous" => 0xB1,
                "stop" => 0xB2,
                _ => null
            };
            if (vk is null) return ActionExecutionResult.Fail($"unknown media key: {action}");
            TapVirtualKey(vk.Value);
            return ActionExecutionResult.Success($"media {action}");
        }

        if (OperatingSystem.IsLinux())
        {
            var cmd = action.ToLowerInvariant() switch
            {
                "play_pause" or "playpause" => "play-pause",
                "next" => "next",
                "prev" or "previous" => "previous",
                "stop" => "stop",
                _ => null
            };
            if (cmd is null) return ActionExecutionResult.Fail($"unknown media key: {action}");
            var psi = new ProcessStartInfo("playerctl", cmd) { UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi);
            p?.WaitForExit(2000);
            return p?.ExitCode == 0
                ? ActionExecutionResult.Success($"playerctl {cmd}")
                : ActionExecutionResult.Fail("playerctl failed");
        }

        return ActionExecutionResult.Fail("unsupported OS");
    }

    private static ActionExecutionResult SendHotkey(string combo)
    {
        if (!OperatingSystem.IsWindows())
            return ActionExecutionResult.Fail("hotkeys currently implemented via Win32 SendInput on Windows");

        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return ActionExecutionResult.Fail("empty hotkey");

        var modifiers = new List<byte>();
        byte? mainKey = null;

        foreach (var part in parts)
        {
            switch (part.ToUpperInvariant())
            {
                case "CTRL": case "CONTROL": modifiers.Add(0x11); break;
                case "ALT": modifiers.Add(0x12); break;
                case "SHIFT": modifiers.Add(0x10); break;
                case "WIN": case "META": modifiers.Add(0x5B); break;
                case "ENTER": mainKey = 0x0D; break;
                case "ESC": case "ESCAPE": mainKey = 0x1B; break;
                case "SPACE": mainKey = 0x20; break;
                case "TAB": mainKey = 0x09; break;
                case "UP": mainKey = 0x26; break;
                case "DOWN": mainKey = 0x28; break;
                case "LEFT": mainKey = 0x25; break;
                case "RIGHT": mainKey = 0x27; break;
                default:
                    if (part.StartsWith("F", StringComparison.OrdinalIgnoreCase) && int.TryParse(part[1..], out var fn) && fn is >= 1 and <= 24)
                        mainKey = (byte)(0x6F + fn);
                    else if (part.Length == 1)
                    {
                        char c = char.ToUpperInvariant(part[0]);
                        if (c is >= 'A' and <= 'Z' or >= '0' and <= '9')
                            mainKey = (byte)c;
                    }
                    break;
            }
        }

        if (mainKey is null) return ActionExecutionResult.Fail($"unrecognized key in combo: {combo}");

        foreach (var mod in modifiers) KeyDown(mod);
        TapVirtualKey(mainKey.Value);
        for (int i = modifiers.Count - 1; i >= 0; i--) KeyUp(modifiers[i]);

        return ActionExecutionResult.Success($"sent hotkey {combo}");
    }

    private static void TapVirtualKey(byte vk)
    {
        KeyDown(vk);
        KeyUp(vk);
    }

    private static void KeyDown(byte vk) => keybd_event(vk, 0, 0, UIntPtr.Zero);
    private static void KeyUp(byte vk) => keybd_event(vk, 0, 0x0002, UIntPtr.Zero);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private static string? GetArg(string[] args, string name)
    {
        var idx = Array.IndexOf(args, name);
        return idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : null;
    }

    private static async Task LogAsync(string msg)
    {
        try
        {
            var dataDir = DeckPaths.ResolveLocalDataDir(AppContext.BaseDirectory);
            await File.AppendAllTextAsync(Path.Combine(dataDir, "helper.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}{Environment.NewLine}").ConfigureAwait(false);
        }
        catch { }
    }
}
