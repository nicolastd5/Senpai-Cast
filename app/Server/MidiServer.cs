using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SenpaiCast.Server;

// Porte do createApp/host HTTP: mesmo contrato de API do server.mjs, pra que a
// index.html funcione igual. Roda embutido no app nativo (sem Node).
sealed class MidiServer
{
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.Never };
    readonly string _root;
    readonly int _port;
    readonly Auth _auth;
    readonly History _history;
    readonly Castor _castor;
    readonly Enhancer _enh;
    readonly Queue _queue;
    readonly LocalEnhancer _local;
    readonly SiteStore _sites;
    WebApplication? _app;
    (string token, string path)? _file; // o arquivo do PC que a TV está passando sem melhoria

    public MidiServer(string root, int port = 8090, string castorApi = "http://127.0.0.1:8091")
    {
        _root = root; _port = port;
        _auth = new Auth(Path.Combine(root, "senha.json"));
        _history = new History(Path.Combine(root, "history.json"));
        _sites = new SiteStore(Path.Combine(root, "sites.json"));
        Resolvers.Sites = _sites;
        Resolvers.ProxyBase = $"http://127.0.0.1:{port}";
        _castor = new Castor(castorApi);
        _enh = new Enhancer(root, port);
        _castor.Enhancer = _enh;
        _queue = new Queue(_castor, _enh);
        _local = new LocalEnhancer(_enh);
        _queue.OnCast = info => _history.Record(info.Link, info.Episode, info.Title, info.Number, info.Engine != "none", info.Fast, info.Audio, info.Mode);
    }

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls($"http://0.0.0.0:{_port}");
        builder.Services.ConfigureHttpJsonOptions(o => { o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase; o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never; });
        // Uma melhoria em andamento segura o pedido por minutos; sair não espera por ela.
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(2));
        _app = builder.Build();
        MapRoutes(_app);
        await _app.StartAsync().ConfigureAwait(false);
        _enh.CleanLeftovers(Path.GetTempPath()); // com a porta aberta, não há outro Senpai Cast usando esses arquivos
        var stop = _app.Lifetime.ApplicationStopping;
        _ = Every(15_000, _castor.FindTv, stop);
        // O fim do episódio é percebido aqui, para a fila andar mesmo sem nenhuma tela aberta.
        _ = Every(1000, () => { _castor.TickEnhance(); return Task.CompletedTask; }, stop);
    }

    static async Task Every(int ms, Func<Task> work, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await work(); } catch { } // falhou uma vez (Castor ainda abrindo): tenta na próxima
            await Task.Delay(ms, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // Fora da thread da janela: ela fica esperando o fim, e o servidor não pode esperar por ela.
    public Task StopAsync()
    {
        // O ffmpeg é outro programa: sem isto, continuaria trabalhando com o app fechado.
        _queue.CancelAll();
        foreach (var id in _enh.Sessions.Keys) _enh.Stop(id);
        lock (_local.Jobs) foreach (var job in _local.Jobs.ToList()) _local.Cancel(job.Id);
        return _app == null ? Task.CompletedTask : Task.Run(() => _app.StopAsync());
    }

    static string LanAddress()
    {
        // Só placa ligada e com roteador: descarta as desconectadas e as de máquinas virtuais.
        foreach (var ip in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up).Select(n => n.GetIPProperties()).Where(p => p.GatewayAddresses.Count > 0))
            foreach (var ua in ip.UnicastAddresses)
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address)) return ua.Address.ToString();
        return "localhost";
    }

    static HashSet<string> LocalHostnames()
    {
        var names = new HashSet<string> { "localhost", "127.0.0.1", "::1", "[::1]" };
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            foreach (var ua in ni.GetIPProperties().UnicastAddresses) names.Add(ua.Address.ToString());
        return names;
    }

    static bool IsLocalSocket(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (ip == null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return IPAddress.IsLoopback(ip);
    }

    static IResult Send(object? body, int status = 200) => Results.Json(body, Json, statusCode: status);

    // O que a tela pediu, já conferido. O Castor reduz tudo para 1080p na TV; melhorar além disso só gastaria tempo.
    internal static QueueItem Item(string link, JsonElement body, Resolved resolved, bool tv, string? episode = null)
    {
        var engine = Str(body, "engine") == "esrgan" ? "esrgan" : "anime4k";
        var fast = Bool(body, "fast") && engine == "anime4k";
        var quality = Num(body, "quality") is 720 or 1080 or 1440 or 2160 ? (int)Num(body, "quality")! : 1080;
        if (tv) quality = Math.Min(quality, 1080);
        var audio = Str(body, "audio");
        episode ??= Str(body, "episode");
        return new()
        {
            Link = link, Episode = episode, StreamUrl = resolved.StreamUrl!, Referer = resolved.Referer, Format = resolved.Format, Title = Str(body, "title"), Number = Num(body, "number"),
            Fast = fast, Quality = quality, Engine = engine, Live = Bool(body, "live") && engine == "anime4k", // o Real-ESRGAN é lento demais para passar enquanto melhora
            Audio = audio, Subtitle = resolved.Subtitle, CacheKey = Resolvers.CacheKeyFor(link, episode, fast, audio, quality, engine, resolved.CacheTag),
        };
    }

    // Link de episódio vira link do anime + o episódio em si: o histórico guarda a
    // série (para o campo continuar servindo de lista) e o episódio não se perde.
    static async Task<(string link, string? episode)> CanonicalizeAsync(string link, string? episode)
    {
        if (episode != null) return (link, episode);
        var anime = await Resolvers.AnimeLinkFor(link);
        return anime == null ? (link, null) : (anime, link);
    }

    // O que tocar: link de site ou caminho de um vídeo do PC, que já é o próprio vídeo.
    async Task<(string link, string? episode, Resolved? file)> ReadLink(JsonElement body)
    {
        var url = Str(body, "url");
        if (LocalEnhancer.FromPath(url) is { } path)
            return (path, null, new Resolved { StreamUrl = path, CacheTag = $"{File.GetLastWriteTimeUtc(path).Ticks}" }); // trocou o arquivo: melhora de novo
        var input = Resolvers.ParseLink(url) ?? throw new HttpErr(400, "Cole um link completo, começando com http:// ou https://");
        var (link, episode) = await CanonicalizeAsync(input, Str(body, "episode"));
        _history.Link(link);
        return (link, episode, null);
    }

    // O arquivo original vai para a TV. Com legenda dentro, ela é gravada na imagem: nem toda TV mostra a que vem à parte.
    async Task CastFile(string path, JsonElement body, Resolved file, Action<string> progress)
    {
        progress("Analisando o vídeo…");
        SourceInfo? info = null;
        try { info = await _enh.Probe(path, null, false); } catch { } // sem conseguir ler, deixa o Castor tentar
        if (info?.Subtitle != null)
        {
            file.CacheTag += "|legenda";
            var item = Item(path, body, file, tv: true);
            (item.Engine, item.Quality, item.Live) = ("none", 1080, true);
            await _queue.PlayNow(item, progress);
            return;
        }
        // O Castor só lê http: o arquivo é entregue por aqui.
        var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        _file = (token, path);
        progress("Enviando o vídeo para a TV…");
        await _castor.Start(path, $"http://127.0.0.1:{_port}/file/{token}/video{Path.GetExtension(path).ToLowerInvariant()}", "DELIVERY_SERVE");
        _history.Record(path, null, Str(body, "title"), null, false, false, null);
    }

    static string VideoType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mp4" or ".m4v" => "video/mp4", ".mkv" => "video/x-matroska", ".webm" => "video/webm", ".mov" => "video/quicktime",
        ".avi" => "video/x-msvideo", ".ts" or ".m2ts" => "video/mp2t", ".flv" => "video/x-flv", ".wmv" => "video/x-ms-wmv", _ => "application/octet-stream",
    };

    Session? Making() => _castor.Cast?.EnhanceId is { } id && _enh.Sessions.TryGetValue(id, out var s) && s.Phase == "transcoding" ? s : null;

    static string? Str(JsonElement b, string name) => b.ValueKind == JsonValueKind.Object && b.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    static bool Bool(JsonElement b, string name) => b.ValueKind == JsonValueKind.Object && b.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    static double? Num(JsonElement b, string name) => b.ValueKind == JsonValueKind.Object && b.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    void MapRoutes(WebApplication app)
    {
        app.MapGet("/", (HttpContext ctx) => Page(ctx));
        app.MapGet("/index.html", (HttpContext ctx) => Page(ctx));
        app.MapGet("/qrcode.js", () => Results.File(Path.Combine(_root, "qrcode.js"), "application/javascript; charset=utf-8"));
        app.MapGet("/favicon.ico", () => Results.StatusCode(204));
        // Página inicial do navegador embutido ("Navegar"): cartões dos sites suportados.
        app.MapGet("/browse", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Content(BrowseHome.Html(_sites.PublicList(), ctx.Request.Query["lang"] == "en"), "text/html; charset=utf-8");
        });
        app.MapGet("/hls/{id}/{name}", async (string id, string name, HttpContext ctx) =>
        {
            if (!Regex.IsMatch(id, @"^[a-f0-9]{16}\z") || !Regex.IsMatch(name, @"^(index\.m3u8|seg\d{5}\.ts|ready)\z")) return Results.NotFound();
            byte[]? data;
            try { data = await _enh.Serve(id, name, ctx.RequestAborted); } catch (OperationCanceledException) { return Results.Empty; }
            if (data == null) return Results.NotFound();
            return Results.Bytes(data, name == "ready" ? "application/json" : name.EndsWith(".m3u8") ? "application/vnd.apple.mpegurl" : "video/mp2t");
        });

        // Só o Castor, neste PC, busca o arquivo; para a TV quem entrega é ele.
        app.MapMethods("/file/{token}/{name}", ["GET", "HEAD"], (string token, HttpContext ctx) =>
        {
            if (!IsLocalSocket(ctx) || _file is not { } f || f.token != token) return Results.NotFound();
            return File.Exists(f.path) ? Results.File(f.path, VideoType(f.path), enableRangeProcessing: true) : Results.NotFound();
        });

        // Playlist/legenda do Dailymotion servidas pelo próprio PC (o Castor e o
        // ffmpeg não conseguem buscar o master direto no cdndirector).
        app.MapGet("/api/dm/playlist/{id}", async (string id, HttpContext ctx) =>
        {
            if (!IsLocalSocket(ctx) || !Regex.IsMatch(id, @"^[A-Za-z0-9]+\z")) return Results.NotFound();
            var text = await Resolvers.DailymotionPlaylist(id);
            return text == null ? Results.NotFound() : Results.Content(text, "application/vnd.apple.mpegurl");
        });
        app.MapGet("/api/dm/subtitle/{token}", async (string token, HttpContext ctx) =>
        {
            if (!IsLocalSocket(ctx) || !Regex.IsMatch(token, @"^[a-f0-9]{16}\z")) return Results.NotFound();
            var text = await Resolvers.DailymotionSubtitle(token);
            return text == null ? Results.NotFound() : Results.Content(text, "text/vtt; charset=utf-8");
        });

        app.MapGet("/api/state", (HttpContext ctx) =>
        {
            if (!_auth.Configured) return Send(new { setup = IsLocalSocket(ctx) ? "here" : "on-pc" });
            if (!_auth.Valid(ctx.Request.Headers.Cookie)) return Send(new { login = true });
            _castor.TickEnhance();
            var main = _enh.Sessions.Values.FirstOrDefault(s => s.Phase == "transcoding" && !s.Queued && s.Id != _castor.Cast?.EnhanceId);
            var making = Making(); // a TV já passa, o resto ainda melhora
            var ci = _enh.CacheInfo();
            var pending = _queue.Pending; // outro pedido pode tirá-lo no meio
            return Send(new
            {
                tv = _castor.DeviceName,
                cast = _castor.Cast,
                enhancing = main != null ? new { progress = main.Progress, mode = (string?)main.Mode, eta = main.Eta } : _queue.Busy ? new { progress = 0, mode = (string?)null, eta = (double?)null } : null,
                finishing = making != null ? new { progress = making.Progress, ready = _enh.Ready(making) } : null,
                queue = _queue.Status(),
                queueError = _queue.Error,
                activity = ActivityLog.Current,
                hardware = _enh.Hardware,
                autoPlay = _queue.AutoPlay,
                pending = pending != null ? new { title = pending.Value.info.Title, number = pending.Value.info.Number } : null,
                cache = new { count = ci.count, bytes = ci.bytes },
                local = _local.Status(),
                history = _history.Items,
                sites = _sites.PublicList(),
                lastLink = _history.LastLink,
                phoneUrl = $"http://{LanAddress()}:{_port}",
            });
        });

        app.MapGet("/api/local/list", (HttpContext ctx) =>
        {
            if (!_auth.Valid(ctx.Request.Headers.Cookie)) return Send(new { login = true });
            try { return Send(_local.List(ctx.Request.Query["path"])); }
            catch { return Send(new { error = "Não consegui abrir essa pasta." }, 400); }
        });

        app.MapPost("/api/{**rest}", async (HttpContext ctx) =>
        {
            var url = ctx.Request.Path.Value ?? "";
            try
            {
                var host = ctx.Request.Host.Host;
                if (!LocalHostnames().Contains(host)) throw new HttpErr(403, "Endereço não autorizado.");
                var origin = ctx.Request.Headers.Origin.ToString();
                if (origin.Length > 0 && new Uri(origin).Host != host) throw new HttpErr(403, "Origem não autorizada.");
                if (!ctx.Request.ContentType?.StartsWith("application/json") == true) throw new HttpErr(415, "Envie JSON.");
                JsonElement body;
                try { body = await ctx.Request.ReadFromJsonAsync<JsonElement>(); } catch { throw new HttpErr(400, "JSON inválido."); }
                if (body.ValueKind == JsonValueKind.Undefined) body = JsonDocument.Parse("{}").RootElement;

                if (url == "/api/setup" || url == "/api/login")
                {
                    var password = Str(body, "password") ?? "";
                    if (url == "/api/setup") { if (!IsLocalSocket(ctx)) throw new HttpErr(403, "Crie a senha pelo PC."); _auth.Create(password); }
                    else _auth.Login(ctx.Connection.RemoteIpAddress?.ToString() ?? "?", password);
                    ctx.Response.Headers.SetCookie = _auth.LoginCookie();
                    return Send(new { ok = true });
                }
                if (!_auth.Valid(ctx.Request.Headers.Cookie)) throw new HttpErr(401, "Entre com a senha.");

                if (url == "/api/queue")
                {
                    var (link, episode, file) = await ReadLink(body);
                    using var queueAct = ActivityLog.Begin();
                    queueAct.Set("Analisando o link…");
                    var resolved = file ?? await Resolvers.ResolveLink(link, episode, Str(body, "audio"), queueAct.Set);
                    if (resolved.Choose != null) return Send(new { choose = resolved.Choose, link });
                    if (resolved.StreamUrl == null) throw new HttpErr(400, "A fila precisa de um vídeo direto: AnimeFire, AnimesOnline, Infinite Fansub ou um link de arquivo.");
                    queueAct.Set("Colocando na fila…");
                    _queue.Add(Item(link, body, resolved, tv: true, episode));
                    return Send(new { ok = true, queued = true, link = file == null ? link : null });
                }
                if (url == "/api/queue/clear") { _queue.Clear(); return Send(new { ok = true }); }
                if (url == "/api/queue/remove") { _queue.Remove((int)(Num(body, "index") ?? 0)); return Send(new { ok = true }); }
                if (url == "/api/queue/next") { await _queue.Skip(); return Send(new { ok = true }); }
                if (url == "/api/start") { var ok = await _queue.StartPending(); return Send(ok ? new { ok = true } : new { error = "Nada pronto pra iniciar." }, ok ? 200 : 400); }
                if (url == "/api/autoplay") { _queue.AutoPlay = Bool(body, "value"); return Send(new { ok = true, autoPlay = _queue.AutoPlay }); }
                if (url == "/api/cache/clear") { return Send(new { ok = true, freed = _enh.ClearCache() }); }
                if (url == "/api/history/clear") { _history.Clear(); return Send(new { ok = true }); }
                if (url == "/api/sites/probe")
                {
                    var link = Resolvers.ParseLink(Str(body, "url")) ?? throw new HttpErr(400, "Cole um link completo, começando com http:// ou https://");
                    using var probeAct = ActivityLog.Begin();
                    probeAct.Set("Avaliando o site com os agentes…");
                    return Send(await SiteAgents.Probe(link, _sites, probeAct.Set));
                }
                if (url == "/api/sites/check")
                {
                    var s = _sites.ForHost(Str(body, "host") ?? "") ?? throw new HttpErr(400, "Esse site não está na lista.");
                    using var probeAct = ActivityLog.Begin();
                    probeAct.Set("Avaliando o site com os agentes…");
                    return Send(await SiteAgents.Probe(s.Sample, _sites, probeAct.Set));
                }
                if (url == "/api/sites/remove") { _sites.Remove(Str(body, "host") ?? ""); return Send(new { ok = true }); }
                if (url == "/api/local/enhance") { var id = _local.Add(Str(body, "path") ?? "", Bool(body, "fast"), (int)(Num(body, "quality") ?? 1080), Str(body, "engine") == "esrgan" ? "esrgan" : "anime4k"); return Send(new { ok = true, id }); }
                if (url == "/api/local/cancel") { _local.Cancel(Str(body, "id") ?? ""); return Send(new { ok = true }); }
                if (url == "/api/local/clear") { _local.ClearDone(); return Send(new { ok = true }); }

                var action = Regex.Match(url, @"^/api/(cast|watch|pause|resume|stop|seek)$");
                if (!action.Success) throw new HttpErr(404, "Não encontrado.");
                var act = action.Groups[1].Value;
                string? linkOut = null;
                if (act is "cast" or "watch")
                {
                    var (link, episode, local) = await ReadLink(body);
                    linkOut = local == null ? link : null; // o campo do link fica para os sites
                    using var actScope = ActivityLog.Begin();
                    actScope.Set("Analisando o link…");
                    var resolved = local ?? await Resolvers.ResolveLink(link, episode, Str(body, "audio"), actScope.Set);
                    if (resolved.Choose != null) return Send(new { choose = resolved.Choose, link });
                    if (Bool(body, "enhance") || act == "watch")
                    {
                        if (resolved.StreamUrl == null) throw new HttpErr(400, "A melhoria de imagem precisa de um vídeo direto: AnimeFire, AnimesOnline, Infinite Fansub ou um link de arquivo.");
                        var item = Item(link, body, resolved, tv: act == "cast", episode);
                        if (act == "watch")
                        {
                            actScope.Set("Preparando o vídeo para assistir no PC…");
                            var file = await _queue.Watch(item, actScope.Set);
                            return Send(new { ok = true, file, mode = item.Mode, link = linkOut });
                        }
                        actScope.Set("Preparando o vídeo para a TV…");
                        await _queue.PlayNow(item, actScope.Set);
                    }
                    else if (local != null) { _queue.CancelAll(); _enh.Stop(); await CastFile(link, body, local, actScope.Set); }
                    else
                    {
                        _queue.CancelAll(); _enh.Stop();
                        actScope.Set("Enviando o vídeo para a TV…");
                        if (resolved.StreamUrl != null) await _castor.Start(link, resolved.StreamUrl, resolved.Delivery, headers: resolved.Headers, captions: resolved.Captions);
                        else await _castor.Start(link, null);
                        _history.Record(link, episode, Str(body, "title"), Num(body, "number"), false, false, Str(body, "audio"));
                    }
                }
                else if (act == "seek")
                {
                    var c = _castor.Cast;
                    var position = Num(body, "position") ?? double.NaN;
                    var by = Num(body, "by");
                    if (by != null)
                    {
                        var basePos = c?.SeekTarget != null && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - c.SeekAt < 10_000 ? c.SeekTarget : c?.Position;
                        if (basePos == null) throw new HttpErr(400, "O vídeo ainda não tem posição pra pular.");
                        position = Math.Max(0, basePos.Value + by.Value);
                    }
                    if (double.IsNaN(position) || position < 0) throw new HttpErr(400, "Posição inválida.");
                    if (c?.Duration != null) position = Math.Min(position, c.Duration.Value);
                    if (Making() is { } making) position = Math.Min(position, Math.Max(0, (_enh.Ready(making) ?? 0) - 2 * Enhancer.SegmentSeconds)); // só até onde já foi melhorado
                    await _castor.Control("seek", position);
                }
                else
                {
                    var playing = _castor.Cast is { Phase: not ("ended" or "failed") };
                    var gaveUp = act == "stop" && _queue.CancelAll();
                    if (!gaveUp || playing) await _castor.Control(act);
                    if (act == "stop") { _queue.Clear(); _enh.Stop(_castor.Cast?.EnhanceId); }
                }
                return Send(linkOut != null ? (object)new { ok = true, link = linkOut } : new { ok = true });
            }
            catch (Exception e)
            {
                var status = e is HttpErr he ? he.Status : (e is HttpRequestException or TaskCanceledException or TimeoutException ? 502 : 400);
                var message = status == 502 ? "O Castor não respondeu. Ele está aberto?" : e.Message;
                return Send(new { error = message }, status);
            }
        });
    }

    IResult Page(HttpContext ctx)
    {
        ctx.Response.Headers.ContentSecurityPolicy = "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: https:; frame-ancestors 'none'";
        ctx.Response.Headers.CacheControl = "no-store";
        return Results.Content(File.ReadAllText(Path.Combine(_root, "index.html")), "text/html; charset=utf-8");
    }
}