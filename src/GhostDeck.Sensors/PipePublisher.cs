using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using GhostDeck.Contracts;

namespace GhostDeck.Sensors;

/// <summary>Write-only pipe: clients can read frames and cannot send anything to the service.</summary>
public sealed class PipePublisher
{
    private TaskCompletionSource<string> _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Publish(SensorFrame frame) =>
        Interlocked.Exchange(ref _next, new(TaskCreationOptions.RunContinuationsAsynchronously))
            .TrySetResult(JsonLineCodec.Encode(frame));

    private static NamedPipeServerStream Create()
    {
        var security = new PipeSecurity();
        void Allow(WellKnownSidType sid, PipeAccessRights rights) => security.AddAccessRule(
            new PipeAccessRule(new SecurityIdentifier(sid, null), rights, AccessControlType.Allow));

        Allow(WellKnownSidType.LocalSystemSid, PipeAccessRights.FullControl);
        Allow(WellKnownSidType.BuiltinAdministratorsSid, PipeAccessRights.FullControl);
        Allow(WellKnownSidType.InteractiveSid, PipeAccessRights.Read | PipeAccessRights.Synchronize);

        return NamedPipeServerStreamAcl.Create(SensorPipe.Name, PipeDirection.Out,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 65536, security);
    }

    public async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = Create();
                await pipe.WaitForConnectionAsync(ct);
                _ = ServeAsync(pipe, ct);
            }
            catch (OperationCanceledException) { pipe?.Dispose(); }
            catch (Exception ex)
            {
                pipe?.Dispose();
                Log.Write($"pipe: {ex.Message}");
                await Task.Delay(1000, CancellationToken.None);
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using var _ = pipe;
        try
        {
            while (!ct.IsCancellationRequested && pipe.IsConnected)
            {
                var line = await Volatile.Read(ref _next).Task.WaitAsync(ct);
                // a client that stops reading is dropped
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), timeout.Token);
            }
        }
        catch { }
    }
}
