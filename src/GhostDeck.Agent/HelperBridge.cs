using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using GhostDeck.Contracts;

namespace GhostDeck.Agent;

public sealed class HelperBridge : IAsyncDisposable
{
    private readonly string _baseDir;
    private readonly string _pipeName;
    private Process? _helperProcess;
    private NamedPipeClientStream? _pipe;
    private ThreadSafeLineWriter? _writer;
    private CancellationTokenSource? _loopCts;
    private Task? _readTask;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<IpcMessage>> _pending = new();

    public bool IsConnected => _pipe is { IsConnected: true };

    public HelperBridge(string baseDir)
    {
        _baseDir = Path.GetFullPath(baseDir);
        _pipeName = DeckPaths.GetPipeName(_baseDir);
    }

    public async Task StartAsync(CancellationToken ct)
    {
        _loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        EnsureHelperSpawned();

        _pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await _pipe.ConnectAsync(5000, ct).ConfigureAwait(false);
        _writer = new ThreadSafeLineWriter(_pipe);
        _readTask = Task.Run(() => ReadLoopAsync(_loopCts.Token), _loopCts.Token);
    }

    private void EnsureHelperSpawned()
    {
        var isWin = OperatingSystem.IsWindows();
        var primaryExe = isWin ? "ghost-deck-helper.exe" : "ghost-deck-helper";
        var fallbackExe = isWin ? "GhostDeck.Helper.exe" : "GhostDeck.Helper";
        var candidates = new[]
        {
            Path.Combine(_baseDir, primaryExe),
            Path.Combine(_baseDir, fallbackExe),
            Path.GetFullPath(Path.Combine(_baseDir, "..", "GhostDeck.Helper", "bin", "Debug", "net10.0-windows", primaryExe)),
            Path.GetFullPath(Path.Combine(_baseDir, "..", "GhostDeck.Helper", "bin", "Release", "net10.0-windows", primaryExe)),
            Path.GetFullPath(Path.Combine(_baseDir, "..", "GhostDeck.Helper", "bin", "Debug", "net10.0", primaryExe)),
            Path.GetFullPath(Path.Combine(_baseDir, "..", "GhostDeck.Helper", "bin", "Release", "net10.0", primaryExe)),
            Path.GetFullPath(Path.Combine(_baseDir, "..", "..", "..", "..", "GhostDeck.Helper", "bin", "Debug", "net10.0-windows", primaryExe)),
            Path.GetFullPath(Path.Combine(_baseDir, "..", "..", "..", "..", "GhostDeck.Helper", "bin", "Release", "net10.0-windows", primaryExe)),
            Path.GetFullPath(Path.Combine(_baseDir, "..", "..", "..", "..", "GhostDeck.Helper", "bin", "Debug", "net10.0", primaryExe)),
            Path.GetFullPath(Path.Combine(_baseDir, "..", "..", "..", "..", "GhostDeck.Helper", "bin", "Release", "net10.0", primaryExe))
        };

        var helperPath = candidates.FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException($"ghost-deck-helper executable not found locally. Checked: {string.Join(", ", candidates)}");

        var psi = new ProcessStartInfo(helperPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(helperPath)!
        };
        psi.ArgumentList.Add("--pipe");
        psi.ArgumentList.Add(_pipeName);
        psi.ArgumentList.Add("--parent-pid");
        psi.ArgumentList.Add(Environment.ProcessId.ToString());

        _helperProcess = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ghost-deck-helper");
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        if (_pipe is null) return;
        using var reader = new StreamReader(_pipe, Encoding.UTF8, leaveOpen: true);

        while (!ct.IsCancellationRequested && _pipe.IsConnected)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            IpcMessage? msg;
            try { msg = JsonLineCodec.Decode<IpcMessage>(line); }
            catch { continue; }

            if (msg?.Id is not null && _pending.TryRemove(msg.Id, out var tcs))
                tcs.TrySetResult(msg);
        }
    }

    public async Task<IpcMessage> SendRequestAsync(string type, object? payload = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        if (_writer is null || !IsConnected)
            throw new InvalidOperationException("Helper IPC pipe is not connected.");

        var id = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<IpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        try
        {
            JsonElement? elem = payload is null ? null : JsonSerializer.SerializeToElement(payload, JsonLineCodec.Options);
            await _writer.WriteAsync(new IpcMessage(type, id, elem), ct).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(5));
            using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled(timeoutCts.Token));
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (IsConnected && _writer is not null)
            {
                using var cts = new CancellationTokenSource(500);
                await _writer.WriteAsync(new IpcMessage("shutdown"), cts.Token).ConfigureAwait(false);
            }
        }
        catch { }

        _loopCts?.Cancel();
        _writer?.Dispose();
        if (_pipe is not null) await _pipe.DisposeAsync().ConfigureAwait(false);

        if (_helperProcess is { HasExited: false })
        {
            try { if (!_helperProcess.WaitForExit(1500)) _helperProcess.Kill(entireProcessTree: true); }
            catch { }
        }
        _helperProcess?.Dispose();
        _loopCts?.Dispose();
    }
}
