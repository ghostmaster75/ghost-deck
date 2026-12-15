using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace GhostDeck.Agent;

/// <summary>
/// UDP discovery listener: decks broadcast "GHOSTDECK_DISCOVER" on the LAN and
/// get back the agent's reachable address, so the firmware never needs a
/// hardcoded IP. A paired deck sends "GHOSTDECK_DISCOVER id nonce" and gets a
/// proof; the plain message gets the address only (the token is never sent). The reply is sent from the same socket that received
/// the broadcast, and the host IP is probed from that socket's local endpoint,
/// so multi-homed PCs answer with the interface the deck actually reached.
/// </summary>
public sealed class UdpDiscovery : IAsyncDisposable
{
    private readonly AgentConfig _config;
    private readonly PairingService _pairing;
    private readonly CancellationTokenSource _cts = new();
    private UdpClient? _udp;
    private Task? _loop;

    public UdpDiscovery(AgentConfig config, PairingService pairing)
    {
        _config = config;
        _pairing = pairing;
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        // Port busy (another Windows account's agent): retry until it is released.
        UdpClient? udp = null;
        var warned = false;
        while (udp is null)
        {
            try
            {
                udp = new UdpClient(new IPEndPoint(IPAddress.Any, _config.HttpPort));
            }
            catch (Exception ex)
            {
                if (!warned) Console.WriteLine($"[ghost-deck] UDP discovery waiting for port {_config.HttpPort}: {ex.Message}");
                warned = true;
                try { await Task.Delay(3000, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
        _udp = udp;
        Console.WriteLine($"[ghost-deck] UDP discovery listening on 0.0.0.0:{_config.HttpPort}");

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

            // "GHOSTDECK_DISCOVER id1,id2,... nonce": a deck paired with several accounts
            // lists all its ids; the proof tells it which of them this agent knows.
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            object reply;
            if (parts.Length == 3)
            {
                string? id = null, proof = null;
                foreach (var candidate in parts[1].Split(',', 8, StringSplitOptions.RemoveEmptyEntries))
                {
                    // host and port are signed too: a relayed proof cannot redirect the deck
                    proof = _pairing.Proof(candidate, $"{parts[2]}|{host}|{_config.HttpPort}");
                    if (proof is not null) { id = candidate; break; }
                }
                reply = new { type = "discover", host, port = _config.HttpPort, id, proof };
            }
            else
            {
                // a deck that is not paired learns where the agent is, never a token
                reply = new { type = "discover", host, port = _config.HttpPort };
            }
            var payload = JsonSerializer.SerializeToUtf8Bytes(reply, reply.GetType());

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