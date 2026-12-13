using System.IO.Ports;
using GhostDeck.Contracts;

namespace GhostDeck.Agent;

public sealed class SerialBridge : IAsyncDisposable
{
    private readonly AgentConfig _config;
    private readonly Func<HwInputEvent, CancellationToken, Task<object>> _onInput;
    private SerialPort? _port;
    private CancellationTokenSource? _cts;
    private Task? _readTask;

    public string ActivePort => _port is { IsOpen: true } ? _port.PortName : "disconnected";

    public SerialBridge(AgentConfig config, Func<HwInputEvent, CancellationToken, Task<object>> onInput)
    {
        _config = config;
        _onInput = onInput;
    }

    public static string[] ListAvailablePorts()
    {
        try { return SerialPort.GetPortNames(); }
        catch { return Array.Empty<string>(); }
    }

    public Task StartAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_config.Device.SerialPort))
            return Task.CompletedTask;

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _readTask = Task.Run(() => RunLoopAsync(_cts.Token), _cts.Token);
        return Task.CompletedTask;
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var portName = _config.Device.SerialPort;
                var baud = _config.Device.SerialBaudRate > 0 ? _config.Device.SerialBaudRate : 115200;
                using var sp = new SerialPort(portName, baud)
                {
                    NewLine = "\n",
                    ReadTimeout = 1000,
                    WriteTimeout = 1000,
                    DtrEnable = true
                };
                sp.Open();
                _port = sp;
                Console.WriteLine($"[serial] Connected to {portName} @ {baud}");

                // SerialPort.WriteLine is not thread-safe and ack tasks now run
                // concurrently with the read loop: serialize all writes.
                var writeLock = new object();

                while (!ct.IsCancellationRequested && sp.IsOpen)
                {
                    string? line = null;
                    try { line = sp.ReadLine()?.Trim(); }
                    catch (TimeoutException) { continue; }

                    if (string.IsNullOrWhiteSpace(line) || !line.StartsWith('{')) continue;

                    var ev = JsonLineCodec.Decode<HwInputEvent>(line);
                    if (ev is not null && !string.IsNullOrWhiteSpace(ev.Source) && !string.IsNullOrWhiteSpace(ev.Action))
                    {
                        // Fire-and-forget: a slow action must NOT block the read
                        // loop, or every following touch queues up behind it.
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                var res = await _onInput(ev, ct).ConfigureAwait(false);
                                lock (writeLock)
                                {
                                    if (sp.IsOpen) sp.WriteLine(JsonLineCodec.Encode(new { type = "ack", result = res }));
                                }
                            }
                            catch { }
                        }, CancellationToken.None);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[serial] {_config.Device.SerialPort} unavailable ({ex.Message}), retrying in 3s...");
                await Task.Delay(3000, ct).ConfigureAwait(false);
            }
            finally
            {
                _port = null;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        if (_readTask is not null)
        {
            try { await _readTask.ConfigureAwait(false); } catch { }
        }
        _cts?.Dispose();
    }
}
