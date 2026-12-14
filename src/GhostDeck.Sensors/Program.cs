using GhostDeck.Sensors;

// --console: foreground run for development (needs an elevated terminal).
if (args.Contains("--console"))
{
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    try { await RunAsync(cts.Token); }
    catch (OperationCanceledException) { }
    return 0;
}
return ServiceHost.Run(RunAsync) ? 0 : 1;

static async Task RunAsync(CancellationToken ct)
{
    var publisher = new PipePublisher();
    var accept = publisher.AcceptLoopAsync(ct);

    HawkDriver.EnsureFresh();
    using var hub = new SensorHub();
    hub.Open();
    Log.Write("sensor hub started");
    // tells a requested stop (service manager) apart from a crash, which logs "fatal"
    using var stopLog = ct.Register(() => Log.Write("stop requested"));

    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
    var lastError = "";
    // Bounded retries: a machine with really no spinning fan must not loop forever.
    int[] retryAfter = [10, 30, 60, 120, 300];
    var attempt = 0;
    var deadSince = DateTime.UtcNow;
    while (await timer.WaitForNextTickAsync(ct))
    {
        try
        {
            var frame = hub.Sample();
            publisher.Publish(frame);

            if (!SensorHub.BoardFansDead(frame))
            {
                attempt = 0;
                deadSince = DateTime.UtcNow;
            }
            else if (attempt < retryAfter.Length && DateTime.UtcNow - deadSince > TimeSpan.FromSeconds(retryAfter[attempt]))
            {
                attempt++;
                Log.Write($"all motherboard fans read 0: reopening sensors (attempt {attempt}/{retryAfter.Length})");
                hub.Reopen();
                deadSince = DateTime.UtcNow;
            }
        }
        catch (Exception ex) when (ex.Message != lastError)
        {
            lastError = ex.Message;
            Log.Write($"sample: {ex}");
        }
        catch (Exception) { }
    }
    await accept;
}

namespace GhostDeck.Sensors
{
    internal static class Log
    {
        // Under Program Files: only SYSTEM and administrators can write here.
        private static readonly string FilePath = Path.Combine(AppContext.BaseDirectory, "sensors.log");

        public static void Write(string message)
        {
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}";
            Console.Write(line);
            try
            {
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 1_000_000) File.Delete(FilePath);
                File.AppendAllText(FilePath, line);
            }
            catch { }
        }
    }
}
