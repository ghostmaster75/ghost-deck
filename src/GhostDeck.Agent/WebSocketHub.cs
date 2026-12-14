using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using GhostDeck.Contracts;

namespace GhostDeck.Agent;

public sealed class WebSocketHub : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, WebSocket> _clients = new();
    // WebSocket.SendAsync is NOT thread-safe. Telemetry fires ~32 fire-and-forget
    // BroadcastAsync calls per 2s tick; without this lock they interleave frames on
    // the same socket and the peer closes the TCP connection. Serialize all sends.
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    // browser preview clients (/ws?client=studio) receive every value
    private readonly ConcurrentDictionary<string, bool> _studio = new();

    public int ConnectedCount => _clients.Count(kv => kv.Value.State == WebSocketState.Open);

    public async Task HandleClientAsync(WebSocket ws, Func<HwInputEvent, CancellationToken, Task<object>> onInput, CancellationToken ct, bool studio = false)
    {
        var id = Guid.NewGuid().ToString("N");
        if (studio) _studio[id] = true;
        _clients[id] = ws;
        var buffer = new byte[4096];

        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) break;
                if (result.MessageType != WebSocketMessageType.Text) continue;

                var json = Encoding.UTF8.GetString(buffer, 0, result.Count);
                var ev = JsonLineCodec.Decode<HwInputEvent>(json);
                if (ev is not null && !string.IsNullOrWhiteSpace(ev.Source) && !string.IsNullOrWhiteSpace(ev.Action))
                {
                    // Fire-and-forget: a slow action (e.g. launching an app) must
                    // NOT block the read loop, or every following touch queues up
                    // behind it. The deck ignores acks, so late acks are harmless;
                    // the helper still serializes the actual OS calls in arrival
                    // order.
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var response = await onInput(ev, ct).ConfigureAwait(false);
                            var replyBytes = Encoding.UTF8.GetBytes(JsonLineCodec.Encode(new { type = "ack", result = response }));
                            await SendLockedAsync(ws, replyBytes, ct).ConfigureAwait(false);
                        }
                        catch { }
                    }, CancellationToken.None);
                }
            }
        }
        catch { }
        finally
        {
            _clients.TryRemove(id, out _);
            _studio.TryRemove(id, out _);
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false); } catch { }
            }
            ws.Dispose();
        }
    }

    public Task BroadcastAsync(object message)
    {
        var bytes = Encode(message);
        return BroadcastAsync(_ => bytes);
    }

    public Task BroadcastStateAsync(Dictionary<string, object?> values, IReadOnlySet<string> deckKeys)
    {
        var full = Encode(new { type = "state_patch", values });
        var filtered = values.Where(kv => deckKeys.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        var deck = filtered.Count > 0 ? Encode(new { type = "state_patch", values = filtered }) : null;
        return BroadcastAsync(id => _studio.ContainsKey(id) ? full : deck);
    }

    private static byte[] Encode(object message) => Encoding.UTF8.GetBytes(JsonLineCodec.Encode(message));

    private async Task BroadcastAsync(Func<string, byte[]?> payloadFor)
    {
        foreach (var (id, ws) in _clients.ToArray())
        {
            if (ws.State != WebSocketState.Open)
            {
                _clients.TryRemove(id, out _);
                continue;
            }
            if (payloadFor(id) is not { } bytes) continue;
            try
            {
                await SendLockedAsync(ws, bytes, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                _clients.TryRemove(id, out _);
            }
        }
    }

    private async Task SendLockedAsync(WebSocket ws, byte[] bytes, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (_, ws) in _clients.ToArray())
        {
            try { ws.Abort(); ws.Dispose(); } catch { }
        }
        _clients.Clear();
        _sendLock.Dispose();
        await Task.CompletedTask;
    }
}
