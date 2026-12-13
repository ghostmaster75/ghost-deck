using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace GhostDeck.Agent;

/// <summary>
/// UDP discovery listener: decks broadcast "GHOSTDECK_DISCOVER" on the LAN and
/// get back the agent's reachable address + API token, so the firmware never
/// needs a hardcoded IP. The reply is sent from the same socket that received
/// the broadcast, and the host IP is probed from that socket's local endpoint,
/// so multi-homed PCs answer with the interface the deck actually reached.
/// </summary>
public sealed class UdpDiscovery : IAsyncDisposable
{
    private readonly AgentConfig _config;
    private readonly CancellationTokenSource _cts = new();
    private UdpClient? _udp;
    private Task? _loop;

    public UdpDiscovery(AgentConfig config)
    {
        _config = config;
        try
        {
            _udp = new UdpClient(new IPEndPoint(IPAddress.Any, config.HttpPort));
            _loop = Task.Run(() => RunAsync(_cts.Token));
            Console.WriteLine($"[ghost-deck] UDP discovery listening on 0.0.0.0:{config.HttpPort}");
        }
        catch (Exception ex)
        {
            // Port busy or similar: discovery is a convenience, never fatal.
            Console.WriteLine($"[ghost-deck] UDP discovery disabled (port {config.HttpPort}): {ex.Message}");
            _udp = null;
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var udp = _udp;
        if (udp is null) return;

        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try { result = await udp.ReceiveAsync(ct).ConfigureAwait(false); }
            catch { return; } // socket closed or cancelled

            var text = Encoding.UTF8.GetString(result.Buffer).Trim();
            if (!text.Contains("GHOSTDECK_DISCOVER", StringComparison.OrdinalIgnoreCase))
                continue;

            // Which local IP did the broadcast arrive on? That is the address
            // the deck can reach us at.
            string host;
            try
            {
                using var probe = new UdpClient();
                probe.Connect(result.RemoteEndPoint);
                host = ((IPEndPoint)probe.Client.LocalEndPoint!).Address.ToString();
            }
            catch
            {
                host = "127.0.0.1";
            }

            var payload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                type = "discover",
                host,
                port = _config.HttpPort,
                token = _config.ApiToken
            });

            try { await udp.SendAsync(payload, payload.Length, result.RemoteEndPoint).ConfigureAwait(false); }
            catch { /* deck vanished mid-reply; ignore */ }
        }
    }

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _udp?.Close(); } catch { }
        return ValueTask.CompletedTask;
    }
}