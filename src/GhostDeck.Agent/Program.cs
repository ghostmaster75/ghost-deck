using System.Net;
using System.Text;
using System.Text.Json;
using GhostDeck.Contracts;

namespace GhostDeck.Agent;

public static class Program
{
    private static List<InstalledAppItem> _scannedApps = [];
    private static StreamWriter? _logWriter;

    // The agent runs as a WinExe (no console window) with a system tray icon, so
    // Console.* output would otherwise go nowhere. Mirror it to data\agent.log.
    private static void SetupFileLogging(string baseDir)
    {
        try
        {
            var logPath = Path.Combine(DeckPaths.ResolveLocalDataDir(baseDir), "agent.log");
            _logWriter = new StreamWriter(logPath, append: true) { AutoFlush = true };
            Console.SetOut(_logWriter);
            Console.SetError(_logWriter);
            Console.WriteLine($"[ghost-deck] ===== session start {DateTime.Now:yyyy-MM-dd HH:mm:ss} pid={Environment.ProcessId} =====");
        }
        catch
        {
            // Logging is best-effort; never block startup because of it.
        }
    }

    public static async Task<int> Main(string[] args)
    {
        // The agent runs as a normal user: only the GhostDeck.Sensors service is privileged.
        using var instance = new Mutex(true, @"Local\GhostDeckAgent", out var first);
        if (!first) return 0;

        var baseDir = AppContext.BaseDirectory;
        SetupFileLogging(baseDir);
        var config = AgentConfig.LoadOrCreate(baseDir);
        var uiStore = new UiStore(baseDir);
        uiStore.RoutesProvider = () => config.Routes;
        _scannedApps = AppScanner.ScanInstalledApps();

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        await using var bridge = new HelperBridge(baseDir);
        await bridge.StartAsync(cts.Token).ConfigureAwait(false);
        var pong = await bridge.SendRequestAsync("ping", ct: cts.Token).ConfigureAwait(false);
        Console.WriteLine($"[ghost-deck] Helper IPC ready ({pong.Type})");

        await using var wsHub = new WebSocketHub();
        var pairing = new PairingService(DeckPaths.ResolveLocalDataDir(baseDir));
        var languages = new LanguageStore(baseDir, DeckPaths.ResolveLocalDataDir(baseDir));
        await using var plugins = new PluginHostManager(baseDir, bridge, uiStore, wsHub);
        await plugins.LoadAllAsync(cts.Token).ConfigureAwait(false);

        var router = new InputRouter(config, plugins, uiStore, wsHub);
        await using var serial = new SerialBridge(config, router.RouteAsync);
        await serial.StartAsync(cts.Token).ConfigureAwait(false);

        // HttpListener rejects "0.0.0.0" as a prefix host (HttpListenerException 50).
        // The "+" wildcard listens on every interface (and still covers localhost),
        // so map any "all interfaces" bind value to it.
        var listenHost = config.BindAddress is "0.0.0.0" or "*" or "" ? "+" : config.BindAddress;
        var prefix = $"http://{listenHost}:{config.HttpPort}/";
        // The tray opens this in the local browser, so it needs a real hostname.
        var settingsUrl = $"http://localhost:{config.HttpPort}/settings";

        await using var tray = new SystemTrayHost(baseDir, settingsUrl, () =>
        {
            Console.WriteLine("[ghost-deck] Exit requested from System Tray.");
            cts.Cancel();
        });
        tray.Start();

        var listener = await StartListenerAsync(prefix, config.HttpPort, cts.Token).ConfigureAwait(false);
        if (listener is null) return 0;
        using var listenerLifetime = (IDisposable)listener;

        // UDP discovery so decks can find the agent without a hardcoded IP.
        await using var discovery = new UdpDiscovery(config, pairing);

        Console.WriteLine($"[ghost-deck] Studio:   {prefix}");
        Console.WriteLine($"[ghost-deck] Settings: {settingsUrl}");
        Console.WriteLine($"[ghost-deck] Scanned installed apps: {_scannedApps.Count}");
        Console.WriteLine($"[ghost-deck] Local data folder: {DeckPaths.ResolveLocalDataDir(baseDir)}");

        using var reg = cts.Token.Register(() => { try { listener.Stop(); } catch { } });

        while (!cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
            catch { break; }

            _ = Task.Run(() => HandleHttpAsync(ctx, baseDir, config, uiStore, router, bridge, plugins, wsHub, serial, pairing, languages, cts.Token), cts.Token);
        }

        Console.WriteLine("[ghost-deck] Clean shutdown complete.");
        return 0;
    }

    /// <summary>
    /// A web page open in the user's browser also connects from loopback: refuse
    /// foreign origins and host names (CSRF, DNS rebinding). Remote clients are not
    /// affected (the deck's WebSocket library sends Origin: file://).
    /// </summary>
    /// <summary>
    /// With several Windows accounts signed in, another agent may already own the port:
    /// wait for it instead of giving up, and take over as soon as it is released.
    /// </summary>
    private static async Task<HttpListener?> StartListenerAsync(string prefix, int port, CancellationToken ct)
    {
        var warned = false;
        while (!ct.IsCancellationRequested)
        {
            var listener = new HttpListener();
            listener.Prefixes.Add(prefix);
            try
            {
                listener.Start();
                return listener;
            }
            catch (HttpListenerException ex) when (ex.ErrorCode == 5)
            {
                // no urlacl reservation (dev run): stay usable on this PC only
                Console.WriteLine($"[ghost-deck] Access denied on {prefix}: listening on localhost only, the deck cannot connect.");
                var local = new HttpListener();
                local.Prefixes.Add($"http://localhost:{port}/");
                local.Start();
                return local;
            }
            catch (HttpListenerException ex)
            {
                listener.Close();
                if (!warned)
                    Console.WriteLine($"[ghost-deck] Port {port} is in use (another Windows account?): waiting for it ({ex.Message})");
                warned = true;
                try { await Task.Delay(3000, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
        return null;
    }

    private sealed record LanguageBody(string? Name, string? Author, Dictionary<string, string>? Strings);

    private static async Task HandleLanguageAsync(HttpListenerRequest req, HttpListenerResponse res, string path,
        AgentConfig config, string baseDir, LanguageStore languages, CancellationToken ct)
    {
        if (req.HttpMethod == "GET" && path == "/api/lang")
        {
            await WriteJsonAsync(res, 200, new
            {
                ok = true,
                current = config.Language,
                folder = languages.UserFolder,
                languages = languages.Codes().Where(c => languages.Get(c) is not null).Select(languages.Describe).ToList()
            }, ct).ConfigureAwait(false);
            return;
        }

        if (req.HttpMethod == "POST" && path == "/api/language")
        {
            var body = JsonLineCodec.Decode<Dictionary<string, string>>(await ReadBodyAsync(req, ct).ConfigureAwait(false));
            var code = body?.GetValueOrDefault("code") ?? "";
            var known = code == "" || languages.Get(code) is not null;
            if (known) { config.Language = code; config.Save(baseDir); }
            await WriteJsonAsync(res, known ? 200 : 400, new { ok = known }, ct).ConfigureAwait(false);
            return;
        }

        var parts = path["/api/lang/".Length..].Split('/');
        var langCode = parts[0];
        if (!LanguageStore.IsValidCode(langCode))
        {
            await WriteJsonAsync(res, 400, new { ok = false, error = "invalid code" }, ct).ConfigureAwait(false);
            return;
        }

        if (req.HttpMethod == "GET" && parts.Length == 1)
        {
            var lang = langCode == LanguageStore.Master && req.QueryString["builtin"] == "1" ? languages.English() : languages.Get(langCode);
            if (lang is null) { await WriteJsonAsync(res, 404, new { ok = false, error = "not found" }, ct).ConfigureAwait(false); return; }
            var merged = req.QueryString["merged"] == "1";
            await WriteJsonAsync(res, 200, new
            {
                ok = true,
                code = langCode,
                name = lang.Name,
                author = lang.Author,
                builtIn = lang.BuiltIn,
                custom = lang.Custom,
                strings = merged ? languages.Merged(langCode) : new Dictionary<string, string>(lang.Strings),
                deckIssues = languages.DeckIssues(lang)
            }, ct).ConfigureAwait(false);
            return;
        }

        if (req.HttpMethod == "POST" && parts.Length == 1)
        {
            if (req.ContentLength64 > 600 * 1024)
            {
                await WriteJsonAsync(res, 413, new { ok = false, error = "file too large" }, ct).ConfigureAwait(false);
                return;
            }
            LanguageBody? body = null;
            try { body = JsonLineCodec.Decode<LanguageBody>(await ReadBodyAsync(req, ct).ConfigureAwait(false)); }
            catch (System.Text.Json.JsonException) { }
            var error = body is null ? "invalid body" : languages.Save(langCode, body.Name, body.Author, body.Strings);
            await WriteJsonAsync(res, error is null ? 200 : 400,
                error is null ? new { ok = true, language = languages.Describe(langCode) } : (object)new { ok = false, error }, ct).ConfigureAwait(false);
            return;
        }

        if (req.HttpMethod == "POST" && parts is [_, "delete"])
        {
            var removed = languages.Delete(langCode);
            if (removed && config.Language == langCode && languages.Get(langCode) is null) { config.Language = ""; config.Save(baseDir); }
            await WriteJsonAsync(res, removed ? 200 : 404, new { ok = removed }, ct).ConfigureAwait(false);
            return;
        }

        await WriteJsonAsync(res, 404, new { ok = false, error = "unknown language endpoint" }, ct).ConfigureAwait(false);
    }

    private static readonly string[] RouteIconPresets = ["bolt", "play", "next", "mute", "app", "terminal"];

    /// <summary>Only known presets and BMP data URIs of a sane size are kept.</summary>
    private static RouteActionConfig SanitizeRouteIcon(RouteActionConfig r)
    {
        var icon = RouteIconPresets.Contains(r.Icon ?? "") ? r.Icon : null;
        var uri = IsDeckIcon(r.IconDataUri) ? r.IconDataUri : null;
        return r with { Icon = uri is null ? icon : null, IconDataUri = uri };
    }

    private const string BmpPrefix = "data:image/bmp;base64,";
    private const int MaxIconSide = 64;

    /// <summary>
    /// The deck decodes the icon on its tiny heap without checking it: accept only a plain
    /// 32-bit BMP, at most 64x64, whose size matches its header (64x64 = 16 KB).
    /// </summary>
    internal static bool IsDeckIcon(string? uri)
    {
        if (uri is null || !uri.StartsWith(BmpPrefix, StringComparison.Ordinal) || uri.Length > 30_000) return false;
        byte[] bmp;
        try { bmp = Convert.FromBase64String(uri[BmpPrefix.Length..]); }
        catch (FormatException) { return false; }
        if (bmp.Length < 54 || bmp[0] != (byte)'B' || bmp[1] != (byte)'M') return false;
        var headerSize = BitConverter.ToUInt32(bmp, 14);
        var width = BitConverter.ToInt32(bmp, 18);
        var height = Math.Abs(BitConverter.ToInt32(bmp, 22));
        var bpp = BitConverter.ToUInt16(bmp, 28);
        var compression = BitConverter.ToUInt32(bmp, 30);
        var offset = BitConverter.ToUInt32(bmp, 10);
        return headerSize >= 40 && bpp == 32 && compression == 0
            && width is >= 1 and <= MaxIconSide && height is >= 1 and <= MaxIconSide
            && offset >= 54 && offset + (long)width * height * 4 <= bmp.Length;
    }

    /// <summary>Fingerprint of the icons only, to tell whether decks must reload their layout.</summary>
    private static string RouteIcons(IReadOnlyDictionary<string, RouteActionConfig> routes) =>
        string.Join("|", routes.Where(r => r.Value.Icon is not null || r.Value.IconDataUri is not null)
            .OrderBy(r => r.Key, StringComparer.OrdinalIgnoreCase)
            .Select(r => $"{r.Key.ToLowerInvariant()}={r.Value.Icon}/{r.Value.IconDataUri?.GetHashCode()}"));

    private static bool IsForeignLocalRequest(HttpListenerRequest req)
    {
        if (req.RemoteEndPoint?.Address is not { } ip || !IPAddress.IsLoopback(ip)) return false;
        var host = req.Headers["Host"] ?? "";
        var name = req.Url?.Host ?? "";
        if (name is not ("localhost" or "127.0.0.1" or "[::1]")) return true;
        var origin = req.Headers["Origin"];
        return origin is not null && !origin.Equals($"http://{host}", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TokenOf(HttpListenerRequest req)
    {
        var header = req.Headers["Authorization"];
        return !string.IsNullOrWhiteSpace(header) && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? header["Bearer ".Length..].Trim()
            : req.QueryString["token"];
    }

    /// <summary>What a paired deck may call: nothing that reads or changes the configuration.</summary>
    private static bool IsDeckEndpoint(HttpListenerRequest req, string path) => (req.HttpMethod, path) is
        ("GET", "/api/pages") or ("GET", "/ui/sync") or ("POST", "/hw_input") or ("GET", "/ws");

    private static bool IsAuthorized(HttpListenerRequest req, AgentConfig config, PairingService pairing, string path)
    {
        var remoteIp = req.RemoteEndPoint?.Address;
        if (remoteIp is not null && IPAddress.IsLoopback(remoteIp))
            return true;

        if (!config.RequireTokenForRemote)
            return true;

        var token = TokenOf(req);
        if (string.IsNullOrWhiteSpace(token)) return false;
        // legacy shared token (removed once every deck is paired)
        if (token == config.ApiToken) return true;
        return IsDeckEndpoint(req, path) && pairing.DeviceIdFor(token) is not null;
    }

    private static async Task HandleHttpAsync(
        HttpListenerContext ctx,
        string baseDir,
        AgentConfig config,
        UiStore uiStore,
        InputRouter router,
        HelperBridge bridge,
        PluginHostManager plugins,
        WebSocketHub wsHub,
        SerialBridge serial,
        PairingService pairing,
        LanguageStore languages,
        CancellationToken ct)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        var path = req.Url?.AbsolutePath ?? "/";

        try
        {
            if (IsForeignLocalRequest(req))
            {
                await WriteJsonAsync(res, 403, new { ok = false, error = "forbidden origin" }, ct).ConfigureAwait(false);
                return;
            }

            if (req.IsWebSocketRequest && path == "/ws")
            {
                if (!IsAuthorized(req, config, pairing, path))
                {
                    res.StatusCode = 401;
                    res.Close();
                    return;
                }
                var wsCtx = await ctx.AcceptWebSocketAsync(null).ConfigureAwait(false);
                await wsHub.HandleClientAsync(wsCtx.WebSocket, router.RouteAsync, ct, req.QueryString["client"] == "studio", pairing.DeviceIdFor(TokenOf(req))).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "GET" && (path == "/" || path == "/index.html" || path == "/settings"))
            {
                var uiFile = Path.Combine(baseDir, "Ui", "index.html");
                if (!File.Exists(uiFile))
                    uiFile = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "Ui", "index.html"));

                if (File.Exists(uiFile))
                {
                    res.ContentType = "text/html; charset=utf-8";
                    var html = await File.ReadAllBytesAsync(uiFile, ct).ConfigureAwait(false);
                    res.StatusCode = 200;
                    res.ContentLength64 = html.Length;
                    await res.OutputStream.WriteAsync(html, ct).ConfigureAwait(false);
                    res.Close();
                    return;
                }
            }

            // The only unauthenticated API: useless unless a pairing window is open.
            if (req.HttpMethod == "POST" && path == "/api/pair")
            {
                (string Token, string Id, List<string> Replaced)? paired = null;
                if (req.ContentLength64 is > 0 and <= 512)
                {
                    var body = await ReadBodyAsync(req, ct).ConfigureAwait(false);
                    try
                    {
                        var data = JsonLineCodec.Decode<Dictionary<string, string>>(body);
                        paired = pairing.TryPair(data?.GetValueOrDefault("pin"), data?.GetValueOrDefault("name"));
                    }
                    catch (System.Text.Json.JsonException) { }
                }
                foreach (var old in paired?.Replaced ?? []) wsHub.DisconnectDevice(old);
                Console.WriteLine($"[pairing] request from {req.RemoteEndPoint?.Address}: {(paired is null ? "refused" : "paired")}");
                await WriteJsonAsync(res, paired is null ? 403 : 200, new { ok = paired is not null, token = paired?.Token, deviceId = paired?.Id }, ct).ConfigureAwait(false);
                return;
            }

            // Managing pairings is possible only on this PC.
            if (path.StartsWith("/api/pairing", StringComparison.Ordinal))
            {
                if (req.RemoteEndPoint?.Address is not { } ip || !IPAddress.IsLoopback(ip))
                {
                    await WriteJsonAsync(res, 403, new { ok = false, error = "local only" }, ct).ConfigureAwait(false);
                    return;
                }
                if (req.HttpMethod == "GET" && path == "/api/pairing")
                {
                    await WriteJsonAsync(res, 200, new { ok = true, secondsLeft = pairing.SecondsLeft, devices = pairing.Devices() }, ct).ConfigureAwait(false);
                    return;
                }
                if (req.HttpMethod == "POST" && path == "/api/pairing/start")
                {
                    var pin = pairing.Start();
                    await WriteJsonAsync(res, 200, new { ok = true, pin, secondsLeft = pairing.SecondsLeft }, ct).ConfigureAwait(false);
                    return;
                }
                if (req.HttpMethod == "POST" && path == "/api/pairing/revoke")
                {
                    var id = req.QueryString["id"];
                    var ok = pairing.Revoke(id);
                    if (ok) wsHub.DisconnectDevice(id!);
                    await WriteJsonAsync(res, ok ? 200 : 404, new { ok }, ct).ConfigureAwait(false);
                    return;
                }
            }

            if (!IsAuthorized(req, config, pairing, path))
            {
                await WriteJsonAsync(res, 401, new { ok = false, error = "unauthorized" }, ct).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/health")
            {
                await WriteJsonAsync(res, 200, new
                {
                    ok = true,
                    pid = Environment.ProcessId,
                    helperConnected = bridge.IsConnected,
                    wsClients = wsHub.ConnectedCount,
                    serialPort = serial.ActivePort,
                    availableSerialPorts = SerialBridge.ListAvailablePorts(),
                    plugins = plugins.DescribePlugins()
                }, ct).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/ui/sync")
            {
                var clientId = req.QueryString["clientId"] ?? config.Device.DeviceId;
                var pageId = req.QueryString["pageId"] ?? "main";
                var version = req.QueryString["v"];
                await WriteJsonAsync(res, 200, uiStore.GetSyncPayload(clientId, pageId, version), ct).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/pages")
            {
                await WriteJsonAsync(res, 200, new { ok = true, pages = uiStore.GetPagesForDeck() }, ct).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/state")
            {
                await WriteJsonAsync(res, 200, new
                {
                    ok = true,
                    config,
                    pages = uiStore.GetAllPages(),
                    sensors = plugins.GetSensorCatalog(),
                    apps = _scannedApps,
                    availableSerialPorts = SerialBridge.ListAvailablePorts(),
                    serialActive = serial.ActivePort,
                    wsClients = wsHub.ConnectedCount,
                    helperConnected = bridge.IsConnected
                }, ct).ConfigureAwait(false);
                return;
            }

            if (path == "/api/lang" || path.StartsWith("/api/lang/", StringComparison.Ordinal) || path == "/api/language")
            {
                await HandleLanguageAsync(req, res, path, config, baseDir, languages, ct).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "GET" && path == "/api/sensors")
            {
                await WriteJsonAsync(res, 200, new
                {
                    ok = true,
                    catalog = plugins.GetSensorCatalog(),
                    raw = plugins.Telemetry?.GetRawSensors(),
                    bindings = plugins.Telemetry?.GetBindings()
                }, ct).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/bindings")
            {
                var body = await ReadBodyAsync(req, ct).ConfigureAwait(false);
                var binding = JsonLineCodec.Decode<Dictionary<string, string>>(body);
                var ok = binding is not null && binding.TryGetValue("key", out var key)
                    && plugins.Telemetry?.SetBinding(key, binding.GetValueOrDefault("sensorId")) == true;
                await WriteJsonAsync(res, ok ? 200 : 400, new { ok }, ct).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/telemetry")
            {
                var body = await ReadBodyAsync(req, ct).ConfigureAwait(false);
                var payload = JsonSerializer.Deserialize<Dictionary<string, object?>>(body, JsonLineCodec.Options);
                if (payload is null || payload.Count == 0)
                {
                    await WriteJsonAsync(res, 400, new { ok = false, error = "empty telemetry payload" }, ct).ConfigureAwait(false);
                    return;
                }
                plugins.IngestTelemetry(payload);
                await WriteJsonAsync(res, 200, new { ok = true, updated = payload.Keys.Count }, ct).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/apps/scan")
            {
                _scannedApps = AppScanner.ScanInstalledApps();
                await WriteJsonAsync(res, 200, new { ok = true, apps = _scannedApps }, ct).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/settings")
            {
                var body = await ReadBodyAsync(req, ct).ConfigureAwait(false);
                var incoming = JsonLineCodec.Decode<AgentConfig>(body);
                if (incoming is null)
                {
                    await WriteJsonAsync(res, 400, new { ok = false, error = "invalid settings" }, ct).ConfigureAwait(false);
                    return;
                }
                config.Knobs = incoming.Knobs;
                config.Device = incoming.Device;
                var cleaned = incoming.Routes.ToDictionary(r => r.Key, r => SanitizeRouteIcon(r.Value), StringComparer.OrdinalIgnoreCase);
                var iconsChanged = RouteIcons(cleaned) != RouteIcons(config.Routes);
                config.Routes = cleaned;
                config.RequireTokenForRemote = incoming.RequireTokenForRemote;
                config.Save(baseDir);
                await wsHub.BroadcastAsync(new { type = "settings_updated", knobs = config.Knobs, device = config.Device }).ConfigureAwait(false);
                if (iconsChanged)
                    foreach (var page in uiStore.TouchAllVersions())
                        await wsHub.BroadcastAsync(new { type = "manifest_updated", pageId = page.PageId, version = page.Version }).ConfigureAwait(false);
                await WriteJsonAsync(res, 200, new { ok = true, config }, ct).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/layout")
            {
                var body = await ReadBodyAsync(req, ct).ConfigureAwait(false);
                var manifest = JsonLineCodec.Decode<UiPageManifest>(body);
                if (manifest is null || string.IsNullOrWhiteSpace(manifest.PageId))
                {
                    await WriteJsonAsync(res, 400, new { ok = false, error = "invalid manifest" }, ct).ConfigureAwait(false);
                    return;
                }
                var saved = uiStore.SavePageManifest(manifest);
                await wsHub.BroadcastAsync(new { type = "manifest_updated", pageId = saved.PageId, version = saved.Version }).ConfigureAwait(false);
                await WriteJsonAsync(res, 200, new { ok = true, manifest = saved }, ct).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "DELETE" && path.StartsWith("/api/layout/", StringComparison.OrdinalIgnoreCase))
            {
                var pageId = Uri.UnescapeDataString(path["/api/layout/".Length..]);
                var ok = uiStore.DeletePage(pageId);
                await WriteJsonAsync(res, ok ? 200 : 400, new { ok, pageId }, ct).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/api/layout/order")
            {
                var body = await ReadBodyAsync(req, ct).ConfigureAwait(false);
                List<string>? order = null;
                try { order = JsonLineCodec.Decode<List<string>>(body); }
                catch (System.Text.Json.JsonException) { }   // not a list of page ids: refused below, not a server error
                if (order is null || !uiStore.ReorderPages(order))
                {
                    await WriteJsonAsync(res, 400, new { ok = false, error = "invalid page order" }, ct).ConfigureAwait(false);
                    return;
                }
                // The deck rebuilds all pages from /api/pages on this message, so it picks up the new order.
                await wsHub.BroadcastAsync(new { type = "manifest_updated", pageId = (string?)null, version = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString() }).ConfigureAwait(false);
                await WriteJsonAsync(res, 200, new { ok = true, order }, ct).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "POST" && path == "/hw_input")
            {
                var body = await ReadBodyAsync(req, ct).ConfigureAwait(false);
                var ev = JsonLineCodec.Decode<HwInputEvent>(body);
                if (ev is null || string.IsNullOrWhiteSpace(ev.Source) || string.IsNullOrWhiteSpace(ev.Action))
                {
                    await WriteJsonAsync(res, 400, new { ok = false, error = "invalid hw_input payload" }, ct).ConfigureAwait(false);
                    return;
                }
                var result = await router.RouteAsync(ev, ct).ConfigureAwait(false);
                await WriteJsonAsync(res, 200, result, ct).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(res, 404, new { ok = false, error = "not_found" }, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ghost-deck] HTTP 500 {req.HttpMethod} {req.Url?.AbsolutePath}: {ex}");
            await WriteJsonAsync(res, 500, new { ok = false, error = ex.Message }, ct).ConfigureAwait(false);
        }
    }

    private static async Task<string> ReadBodyAsync(HttpListenerRequest req, CancellationToken ct)
    {
        using var reader = new StreamReader(req.InputStream, req.ContentEncoding ?? Encoding.UTF8);
        return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, int status, object payload, CancellationToken ct)
    {
        res.ContentType = "application/json; charset=utf-8";
        res.StatusCode = status;
        var bytes = Encoding.UTF8.GetBytes(JsonLineCodec.Encode(payload));
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
        res.Close();
    }
}
