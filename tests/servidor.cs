#:project ../app/SenpaiCast.csproj
#:property TargetFramework=net10.0-windows
#:property PublishAot=false
// Rodar: dotnet run tests/servidor.cs
// Castor e fontes falsos; os episódios "prontos" vêm do cache, então não precisa de ffmpeg nem de TV.
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using SenpaiCast;
using SenpaiCast.Server;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = new("pt-BR"); // vírgula decimal
void Check(bool ok, string what) { if (!ok) { Console.WriteLine("FALHOU: " + what); Environment.Exit(1); } Console.WriteLine("ok  " + what); }
async Task<bool> Until(Func<bool> ok, int ms = 8000) { for (var t = Stopwatch.StartNew(); t.ElapsedMilliseconds < ms; await Task.Delay(20)) if (ok()) return true; return ok(); }

var repo = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, ".."));
static string Here([System.Runtime.CompilerServices.CallerFilePath] string p = "") => p;
var root = Directory.CreateTempSubdirectory("senpaicast-servidor-").FullName;
Directory.CreateDirectory(Path.Combine(root, "anime4k"));
foreach (var f in Directory.GetFiles(Path.Combine(repo, "anime4k"))) File.Copy(f, Path.Combine(root, "anime4k", Path.GetFileName(f)));

// Só mexe no Castor que conhece; node_modules não existe no GitHub.
var fakeExe = Path.Combine(root, "outro.exe"); var other = new byte[0xD6CDC0 + 100]; File.WriteAllBytes(fakeExe, other);
Check(!CastorFix.Apply(fakeExe) && File.ReadAllBytes(fakeExe).SequenceEqual(other), "Castor desconhecido fica como está");
var realExe = Path.Combine(repo, "node_modules", "@castor-dev", "cli-win32-x64", "castor.exe");
if (File.Exists(realExe))
{
    var before = File.ReadAllBytes(realExe); File.Copy(realExe, fakeExe, true);
    Check(CastorFix.Apply(fakeExe) && CastorFix.Apply(fakeExe), "corrige o Castor, e uma vez só");
    var after = File.ReadAllBytes(fakeExe);
    Check(after.Length == before.Length && after.AsSpan(0xD6CDC0, 3).SequenceEqual(new byte[] { 0x31, 0xC0, 0xC3 }) && Enumerable.Range(0, after.Length).Count(i => after[i] != before[i]) <= 3, "só a regra da troca de qualidade muda");
}
File.Delete(fakeExe);

const string Api = "http://localhost:18091", Web = "http://127.0.0.1:18090";
List<string> casts = [], seeks = [];
bool tvOn = true; int finds = 0, findFailures = 1;
var watch = new TaskCompletionSource<string[]>(); // o que o Castor conta do vídeo, um JSON por mensagem
bool framed = true;
static byte[] Frame(string json) { var b = Encoding.UTF8.GetBytes(json); return [0, (byte)(b.Length >> 24), (byte)(b.Length >> 16), (byte)(b.Length >> 8), (byte)b.Length, .. b]; }
string Playhead(int position, bool paused = false) => JsonSerializer.Serialize(new { status = new { casting = new { playhead = new { position = $"{position}s", duration = "600s", paused } } } });
using var fake = new HttpListener();
fake.Prefixes.Add(Api + "/");
fake.Start();
_ = Task.Run(async () => { while (true) { var c = await fake.GetContextAsync(); _ = Task.Run(() => Answer(c)); } });
async Task Answer(HttpListenerContext c)
{
    var url = c.Request.RawUrl!; var body = new StreamReader(c.Request.InputStream).ReadToEnd(); var reply = "{}";
    if (url == "/lento.mp4") { await Task.Delay(1500); c.Response.StatusCode = 404; }
    if (url == "/erro.mp4") c.Response.StatusCode = 404;
    // Site falso para os agentes de avaliação: página com links diretos de vídeo.
    if (url == "/site/anime/z") { c.Response.ContentType = "text/html"; reply = """<html><head><meta property="og:site_name" content="Fansub Teste"></head><body><a href="http://localhost:18091/site/ep1.mp4">Episódio 1</a><a href="http://localhost:18091/site/ep2.mp4">Episódio 2</a></body></html>"""; }
    if (url.StartsWith("/site/ep")) { c.Response.StatusCode = 206; reply = "video"; }
    // Site falso do TopAnimes: página do anime, episódio com players (jwplayer 1080p
    // que exige o Referer da página do player + JSON com HLS 720p e legendas).
    if (url == "/ta/anime/x/") { c.Response.ContentType = "text/html"; reply = """<title>Assistir Teste Online em PT-BR - TOPANIMES.ORG</title><ul class='episodios'><li class='mark-1' data-id='1'><div class='episodiotitle'><a href='http://localhost:18091/ta/episodio/teste-episodio-1/'>Episódio 1</a></div></li></ul>"""; }
    if (url == "/ta/episodio/teste-episodio-1/") { c.Response.ContentType = "text/html"; reply = """<div id='source-player-1' class='source-box'><div class='pframe'><iframe src='http://localhost:18091/ta/player?id=zu'></iframe></div></div><div id='source-player-2' class='source-box'><div class='pframe'><iframe src='http://localhost:18091/ta/player?id=json'></iframe></div></div>"""; }
    if (url == "/ta/episodio/fallback-episodio-1/") { c.Response.ContentType = "text/html"; reply = """<div id='source-player-1' class='source-box'><div class='pframe'><iframe src='http://localhost:18091/ta/player?id=bloqueado'></iframe></div></div><div id='source-player-2' class='source-box'><div class='pframe'><iframe src='http://localhost:18091/ta/player?id=json'></iframe></div></div>"""; }
    if (url == "/ta/player?id=zu") { c.Response.ContentType = "text/html"; reply = """<script>var V="http://localhost:18091/ta/1080.mp4",T="mp4";jwplayer("p").setup({sources:[{file:V,type:T}]});</script>"""; }
    if (url == "/ta/player?id=bloqueado") { c.Response.ContentType = "text/html"; reply = """<script>jwplayer("p").setup({sources:[{"file":"http://localhost:18091/ta/bad.mp4","type":"video/mp4","label":"1080p"}]});</script>"""; }
    if (url.StartsWith("/ta/player") && !url.Contains("id=zu") && !url.Contains("id=bloqueado"))
    {
        c.Response.ContentType = "application/json";
        reply = """{"status":"success","midias":[{"qualidade":"FD","url":"http://localhost:18091/ta/fd.m3u8"},{"qualidade":"SD","url":"http://localhost:18091/ta/sd.m3u8"},{"qualidade":"LD","url":"http://localhost:18091/ta/ld.m3u8"}],"legendas":[{"label":"English","url":"http://localhost:18091/ta/en.vtt"},{"label":"Português","url":"http://localhost:18091/ta/pt.vtt"}]}""";
    }
    if (url == "/ta/1080.mp4")
    {
        // A Akamai do ep 13 exige Referer + Sec-Fetch-Dest + Sec-Fetch-Mode; sem um deles, 403.
        if (c.Request.Headers["Referer"] == Api + "/ta/player?id=zu" && c.Request.Headers["Sec-Fetch-Dest"] == "video" && c.Request.Headers["Sec-Fetch-Mode"] == "no-cors") { c.Response.StatusCode = 206; c.Response.ContentType = "video/mp4"; }
        else { c.Response.StatusCode = 403; reply = "403"; }
    }
    if (url == "/ta/bad.mp4") { c.Response.StatusCode = 403; c.Response.ContentType = "text/plain"; reply = "403"; }
    // Site falso para o agente "players do site": lista DooPlay + 2 players (jwplayer bloqueado e JSON).
    if (url == "/gen/animes/show/") { c.Response.ContentType = "text/html"; reply = """<title>Assistir Gen Show Online em PT-BR - GEN.TO</title><ul class='episodios'><li class='mark-1'><div class='episodiotitle'><a href='http://localhost:18091/gen/episodio/show-episodio-1/'>Episódio 1</a></div></li><li class='mark-2'><div class='episodiotitle'><a href='http://localhost:18091/gen/episodio/show-episodio-2/'>Episódio 2</a></div></li></ul>"""; }
    if (url == "/gen/episodio/show-episodio-1/") { c.Response.ContentType = "text/html"; reply = """<div id='source-player-1' class='source-box'><div class='pframe'><iframe src='http://localhost:18091/gen/player?id=zu'></iframe></div></div><div id='source-player-2' class='source-box'><div class='pframe'><iframe src='http://localhost:18091/gen/player?id=json'></iframe></div></div>"""; }
    if (url.StartsWith("/gen/player"))
    {
        if (url.Contains("id=json")) { c.Response.ContentType = "application/json"; reply = """{"status":"success","midias":[{"qualidade":"SD","url":"http://localhost:18091/gen/sd.m3u8"},{"qualidade":"FD","url":"http://localhost:18091/gen/fd.m3u8"}]}"""; }
        else { c.Response.ContentType = "text/html"; reply = """<script>jwplayer("p").setup({ sources: [{"file":"http://localhost:18091/gen/bad.mp4","type":"video/mp4"}] });</script>"""; }
    }
    if (url == "/gen/bad.mp4") c.Response.StatusCode = 403;
    if (url == "/gen/sd.m3u8") { c.Response.ContentType = "application/vnd.apple.mpegurl"; reply = "#EXTM3U\n#EXT-X-VERSION:3\n"; }
    // Site falso para os agentes no estilo TopAnimes: o JSON do player só tem o
    // HLS SD e as legendas; o HTML do mesmo player tem o MP4 1080p rotulado, que
    // exige Referer da página do player + Sec-Fetch-Dest: video.
    if (url == "/pl/animes/show/") { c.Response.ContentType = "text/html"; reply = """<title>Assistir Player Show Online em PT-BR - PLAYER.TO</title><ul class='episodios'><li class='mark-1'><div class='episodiotitle'><a href='http://localhost:18091/pl/episodio/show-episodio-1/'>Episódio 1</a></div></li></ul>"""; }
    if (url == "/pl/episodio/show-episodio-1/") { c.Response.ContentType = "text/html"; reply = """<div id='source-player-1' class='source-box'><div class='pframe'><iframe src='http://localhost:18091/pl/player?id=1'></iframe></div></div>"""; }
    if (url == "/pl/player?id=1")
    {
        if ((c.Request.Headers["Accept"] ?? "").Contains("application/json"))
        {
            c.Response.ContentType = "application/json";
            reply = """{"status":"success","midias":[{"qualidade":"SD","url":"http://localhost:18091/pl/sd.m3u8"}],"legendas":[{"label":"Português","url":"http://localhost:18091/pl/pt.vtt"},{"label":"English","url":"http://localhost:18091/pl/en.vtt"}]}""";
        }
        else
        {
            c.Response.ContentType = "text/html";
            reply = """<script>jwplayer("p").setup({sources:[{"file":"http://localhost:18091/pl/720.mp4","label":"720p"},{"file":"http://localhost:18091/pl/1080.mp4","label":"1080p"}]});</script>""";
        }
    }
    if (url == "/pl/1080.mp4")
    {
        if (c.Request.Headers["Referer"] == Api + "/pl/player?id=1" && c.Request.Headers["Sec-Fetch-Dest"] == "video" && c.Request.Headers["Sec-Fetch-Mode"] == "no-cors") { c.Response.StatusCode = 206; c.Response.ContentType = "video/mp4"; }
        else { c.Response.StatusCode = 403; reply = "403"; }
    }
    if (url == "/pl/720.mp4") { c.Response.StatusCode = 206; c.Response.ContentType = "video/mp4"; }
    if (url == "/pl/sd.m3u8") { c.Response.ContentType = "application/vnd.apple.mpegurl"; reply = "#EXTM3U\n#EXT-X-VERSION:3\n"; }
    // Site falso do Gogoanime (tema WordPress): episódio no slug e player em data-src.
    if (url == "/gg/category/show/") { c.Response.ContentType = "text/html"; reply = """<html lang="en-US"><head><meta property="og:site_name" content="Gogoanime"><meta property="og:title" content="Show Archives - Gogoanime"></head><body><a href="http://localhost:18091/gg/show-episode-1-english-subbed/">Show Episode 1 English Subbed</a><a href="http://localhost:18091/gg/show-episode-2-english-subbed/">Show Episode 2 English Subbed</a><a href="http://localhost:18091/gg/category/show/page/2/">2</a><div id="sidebar"><a href="http://localhost:18091/gg/other-episode-9-english-subbed/">Other Episode 9</a></div></body></html>"""; }
    if (url == "/gg/category/show/page/2/") { c.Response.ContentType = "text/html"; reply = """<html lang="en-US"><body><a href="http://localhost:18091/gg/show-episode-3-english-subbed/">Show Episode 3 English Subbed</a></body></html>"""; }
    if (url == "/gg/show-episode-1-english-subbed/") { c.Response.ContentType = "text/html"; reply = """<html lang="en-US"><body><li class="player-type-link" data-src="http://localhost:18091/gg/player?source=blogger"><span>SD</span></li></body></html>"""; }
    if (url.StartsWith("/gg/player")) { c.Response.ContentType = "text/html"; reply = """<script>var fileUrl = "http://localhost:18091/gg/sd.mp4";</script>"""; }
    if (url == "/gg/sd.mp4") { c.Response.StatusCode = 206; reply = "video"; }
    // Site falso do Meus Animes: lista com temporadas (se-t) e player meusdoramas
    // (SPA #/video/<tmdb>/<temp>/<ep> que resolve por posts/get-video.php).
    if (url == "/ms/a/show/") { c.Response.ContentType = "text/html"; reply = """<html lang="pt-BR"><head><title>Assistir MS Show Todos os Episodios Online - Meus Animes</title></head><body><div class='se-c'><div class='se-q'><span class='se-t se-o'>1</span></div><ul class='episodios'><li class='mark-1'><div class='numerando'>1 - 1</div><div class='episodiotitle'><a href='http://localhost:18091/ms/e/show-1-episodio-1/'>Episódio 1</a></div></li></ul></div><div class='se-c'><div class='se-q'><span class='se-t'>2</span></div><ul class='episodios'><li class='mark-1'><div class='numerando'>2 - 1</div><div class='episodiotitle'><a href='http://localhost:18091/ms/e/show-2-episodio-1/'>Episódio 1</a></div></li></ul></div></body></html>"""; }
    if (url == "/ms/e/show-1-episodio-1/") { c.Response.ContentType = "text/html"; reply = """<div id='option-2'><iframe src='http://localhost:18091/ms/serv/#/video/62255/1/1/'></iframe></div>"""; }
    if (url == "/ms/e/show-2-episodio-1/") { c.Response.ContentType = "text/html"; reply = """<div id='option-2'><iframe src='http://localhost:18091/ms/serv/#/video/62255/2/1/'></iframe></div>"""; }
    if (url == "/posts/get-video.php?episode_number=1&season_number=1&tmdb=62255") { c.Response.ContentType = "application/json"; reply = """{"success":true,"videoUrl":"http://localhost:18091/ms/720.mp4"}"""; }
    if (url == "/posts/get-video.php?episode_number=1&season_number=2&tmdb=62255") { c.Response.ContentType = "application/json"; reply = """{"success":true,"videoUrl":[{"label":"720p","file":"http://localhost:18091/ms/720.mp4"}]}"""; }
    if (url == "/ms/720.mp4") { c.Response.StatusCode = 206; c.Response.ContentType = "video/mp4"; reply = "video"; }
    // Site falso com "protetor" (tap_secure_issue): o episódio não tem iframe; o
    // link sai pelo admin-ajax → prot.php (destination) → bridge (302) → página
    // com timer/cookie → unlock → player.php?id= → iframe do player de verdade.
    if (url == "/pt/animes/show/") { c.Response.ContentType = "text/html"; reply = """<title>Assistir Show Online em PT-BR - PROTEGIDO</title><meta property="og:site_name" content="Protegido"><ul class='episodios'><li class='mark-1'><div class='numerando'>1 - 1</div><div class='episodiotitle'><a href='http://localhost:18091/pt/episodio/show-episodio-1/'>Episódio 1</a></div></li></ul>"""; }
    if (url == "/pt/episodio/show-episodio-1/") { c.Response.ContentType = "text/html"; reply = """<div class="tap-episode-player"><div class="tap-episode-servers"><button type="button" class="tap-open" data-num="1">Zuplay</button><button type="button" class="tap-open" data-num="2">Vidstreaming</button></div></div><script>(function(){let d=new URLSearchParams({action:"tap_secure_issue",episode:"99",num:selected.dataset.num,nonce:"abc"});fetch("http://localhost:18091/wp-admin/admin-ajax.php",{method:"POST",body:d});})();</script>"""; }
    if (url == "/wp-admin/admin-ajax.php")
    {
        c.Response.ContentType = "application/json";
        var num = body.Contains("num=1") ? "1" : body.Contains("num=2") ? "2" : "";
        reply = body.Contains("action=tap_secure_issue") && body.Contains("episode=99") && body.Contains("nonce=abc") && num != ""
            ? "{\"success\":true,\"data\":{\"url\":\"http://localhost:18091/pt/prot.php?go=" + num + "\"}}" : "{\"success\":false}";
    }
    if (url.StartsWith("/pt/prot.php?go="))
    {
        c.Response.ContentType = "text/html";
        var num = url.EndsWith("1") ? "1" : "2";
        reply = $"""<script>var destination="/pt/bridge.php?u={Uri.EscapeDataString($"http://localhost:18091/pt/final.php?token=tok{num}")}";</script>""";
    }
    if (url.StartsWith("/pt/bridge.php?"))
    {
        c.Response.StatusCode = 302;
        c.Response.RedirectLocation = Uri.UnescapeDataString(url[(url.IndexOf("?u=", StringComparison.Ordinal) + 3)..]);
        reply = "";
    }
    if (url.StartsWith("/pt/final.php"))
    {
        var num = url.Contains("tok1") ? "1" : "2";
        if (url.Contains("unlock=1"))
        {
            c.Response.ContentType = "application/json";
            var ok = (c.Request.Headers["Cookie"] ?? "").Contains("PHPSESSID=s" + num) && (c.Request.Headers["Accept"] ?? "").Contains("application/json");
            reply = ok ? $$"""{"ok":true,"proplayer":"http://localhost:18091/player.php?id={{num}}"}""" : """{"ok":false}""";
        }
        else
        {
            c.Response.ContentType = "text/html";
            c.Response.AppendCookie(new Cookie("PHPSESSID", "s" + num, "/"));
            reply = "<title>Preparando player...</title>";
        }
    }
    if (url == "/player.php?id=1") { c.Response.ContentType = "text/html"; reply = """<iframe src="http://localhost:18091/pt/p1"></iframe>"""; }
    if (url == "/player.php?id=2") { c.Response.ContentType = "text/html"; reply = """<iframe src="http://localhost:18091/pt/p2"></iframe>"""; }
    if (url == "/pt/p1") { c.Response.ContentType = "text/html"; reply = """<script>jwplayer("p").setup({sources:[{"file":"http://localhost:18091/pt/1080.mp4","type":"video/mp4","label":"1080p"}]});</script>"""; }
    if (url == "/pt/p2") { c.Response.ContentType = "application/json"; reply = """{"status":"success","midias":[{"qualidade":"SD","url":"http://localhost:18091/pt/sd.m3u8"}],"legendas":[{"label":"Português","url":"http://localhost:18091/pt/pt.vtt"},{"label":"English","url":"http://localhost:18091/pt/en.vtt"}]}"""; }
    if (url == "/pt/1080.mp4")
    {
        if (c.Request.Headers["Referer"] == Api + "/player.php?id=1" && c.Request.Headers["Sec-Fetch-Dest"] == "video" && c.Request.Headers["Sec-Fetch-Mode"] == "no-cors") { c.Response.StatusCode = 206; c.Response.ContentType = "video/mp4"; reply = "video"; }
        else { c.Response.StatusCode = 403; c.Response.ContentType = "text/plain"; reply = "403"; }
    }
    if (url == "/pt/sd.m3u8") { c.Response.ContentType = "application/vnd.apple.mpegurl"; reply = "#EXTM3U\n#EXT-X-VERSION:3\n"; }
    // Site falso do AnimesDigital: lista de episódios em item_ep.
    if (url == "/ad/anime/a/1") { c.Response.ContentType = "text/html"; reply = """<html lang="pt-BR"><head><meta property="og:title" content="Teste Todos Episódios Online"></head><body><div class="item_ep b_flex"><a href="http://localhost:18091/ad/video/a/11/" class="b_flex"><div class="title_anime">Teste Episódio 13</div></a></div><div class="item_ep b_flex"><a href="http://localhost:18091/ad/video/a/12/" class="b_flex"><div class="title_anime">Teste Episódio 12</div></a></div></body></html>"""; }
    if (url.EndsWith("Watch"))
    {
        framed &= body == Encoding.UTF8.GetString(Frame("""{"castId":"c1"}""")) && c.Request.ContentType == "application/connect+json";
        c.Response.Close((await watch.Task).SelectMany(Frame).ToArray(), false);
        return;
    }
    if (url.EndsWith("Seek")) lock (seeks) seeks.Add(body);
    if (url.EndsWith("/Cast")) { lock (casts) casts.Add(body); reply = """{"castId":"c1"}"""; }
    if (url.EndsWith("ListDevices"))
    {
        if (Interlocked.Increment(ref finds) <= findFailures) c.Response.StatusCode = 500;
        reply = tvOn ? """{"devices":[{"id":"1","name":"TV","type":"DEVICE_TYPE_DLNA"}]}""" : "{}";
    }
    c.Response.Close(Encoding.UTF8.GetBytes(reply), false);
}

// Começar antes do fim: a folga, a lista completa e o pedaço que espera.
Check(!Enhancer.CanStart(1440, 28, 10) && Enhancer.CanStart(1440, 32, 21) && !Enhancer.CanStart(1440, 60, 60) && !Enhancer.CanStart(null, 300, 10), "só começa com folga até o fim do episódio");
{
    using var act = ActivityLog.Begin();
    act.Set("Analisando o link…");
    Check(ActivityLog.Current == "Analisando o link…", "atividade aparece enquanto o pedido roda");
}
Check(ActivityLog.Current == null, "atividade some quando o pedido termina");
Check(Enhancer.LivePlaylist(13.5).EndsWith("#EXTINF:5.500,\nseg00002.ts\n#EXT-X-ENDLIST\n"), "a lista já sai completa, com ponto decimal");
{
    var enh = new Enhancer(root); var dir = Directory.CreateDirectory(Path.Combine(root, "vivo")).FullName;
    var s = enh.Sessions["x"] = new Session { Id = "x", Dir = dir, Duration = 9 };
    void Seg(int n) => File.WriteAllText(Path.Combine(dir, $"seg0000{n}.ts"), $"{n}");
    async Task<string?> Get(string name) => await enh.Serve("x", name) is { } b ? Encoding.UTF8.GetString(b) : null;
    Seg(0);
    Check(await Get("index.m3u8") == Enhancer.LivePlaylist(9) && await Get("seg00000.ts") == "0" && (await Get("ready"))!.Contains("\"seconds\":4"), "entrega o que já está pronto");
    var last = Get("seg00001.ts"); Seg(1); Seg(2);
    Check(await Task.WhenAny(last, Task.Delay(400)) != last, "o pedaço que falta espera");
    s.Phase = "ready";
    Check(await last == "12", "o último pedaço leva a sobra");
    s.Phase = "transcoding"; s.Made = 1; last = Get("seg00001.ts"); enh.Stop("x");
    Check(await last == null, "parar solta quem esperava");
    byte[] a = [0xFF, 0xD8, 1, 0xFF, 0xD9], b = [0xFF, 0xD8, 2, 3, 0xFF, 0xD9]; var imgs = new List<byte[]>();
    await foreach (var x in Enhancer.Jpegs(new MemoryStream([.. a, .. b, .. a]))) imgs.Add(x);
    Check(imgs.Count == 3 && imgs[1].SequenceEqual(b), "separa as imagens do Real-ESRGAN");
    var limpo = new Enhancer(root, cacheDir: Path.Combine(root, "limpo")); var tmp = Directory.CreateDirectory(Path.Combine(root, "tmp")).FullName;
    foreach (var d in new[] { "meio", "pronto" }) File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(limpo.CacheDir, d)).FullName, d == "pronto" ? "meta.json" : "seg00000.ts"), "x");
    foreach (var f in new[] { "senpaicast-src-1.bin", "outro.txt" }) File.WriteAllText(Path.Combine(tmp, f), "x");
    foreach (var d in new[] { "senpaicast-a4k-1", "senpaicast-local-1", "outra" }) Directory.CreateDirectory(Path.Combine(tmp, d));
    limpo.CleanLeftovers(tmp);
    Check(Directory.GetDirectories(limpo.CacheDir).Single().EndsWith("pronto") && Directory.GetFiles(tmp).Single().EndsWith("outro.txt") && Directory.GetDirectories(tmp).Single().EndsWith("outra"), "ao abrir, apaga só o que ficou pela metade");
    QueueItem Item(string json, bool tv) => MidiServer.Item("l", JsonDocument.Parse(json).RootElement, new Resolved { StreamUrl = "s" }, tv);
    Check(Item("""{"quality":2160}""", true).Quality == 1080 && Item("""{"quality":2160}""", false).Quality == 2160 && Item("""{"quality":5}""", false).Quality == 1080, "na TV vai até 1080p");
    Check(Item("""{"engine":"esrgan","live":true,"fast":true}""", false) is { Engine: "esrgan", Live: false, Fast: false } && Item("""{"live":true}""", true).Live, "Real-ESRGAN só depois de terminar");
}

// Um episódio já melhorado, com a duração pedida.
QueueItem Ready(string name, double seconds)
{
    var dir = Directory.CreateDirectory(Path.Combine(root, ".cache", name)).FullName;
    File.WriteAllText(Path.Combine(dir, "index.m3u8"), "#EXTM3U\n#EXT-X-ENDLIST");
    File.WriteAllText(Path.Combine(dir, "meta.json"), FormattableString.Invariant($$"""{"duration":{{seconds}},"height":720}"""));
    return new() { Link = "http://v/" + name, Title = name, StreamUrl = "http://v/" + name, CacheKey = name };
}
QueueItem Broken(string path) => new() { Link = "http://v/" + path, Title = path, StreamUrl = $"{Api}/{path}.mp4" };

// Sair pelo menu trava a thread da janela até o servidor fechar.
var exited = new TaskCompletionSource<long>();
var ui = new Thread(() =>
{
    using var form = new System.Windows.Forms.Form(); // instala o contexto de janela, como no app
    var server = new MidiServer(root, 18090, Api);
    server.StartAsync().GetAwaiter().GetResult();
    Drive().GetAwaiter().GetResult();
    var t = Stopwatch.StartNew();
    server.StopAsync().GetAwaiter().GetResult();
    exited.SetResult(t.ElapsedMilliseconds);
}) { IsBackground = true };
ui.SetApartmentState(ApartmentState.STA);

Task Drive() => Task.Run(async () =>
{
    using var http = new HttpClient();
    async Task<JsonElement> State() => await http.GetFromJsonAsync<JsonElement>(Web + "/api/state");
    var res = await http.PostAsJsonAsync(Web + "/api/setup", new { password = "1234" });
    Check(res.IsSuccessStatusCode, "cria a senha");
    var browseHtml = await http.GetStringAsync(Web + "/browse");
    Check(browseHtml.Contains("<h1>Navegar nos sites</h1>") && browseHtml.Contains("https://meusanimes.blog/") && browseHtml.Contains("Meus Animes"), "página /browse lista os sites suportados para o navegador embutido");
    var casting = http.PostAsJsonAsync(Web + "/api/cast", new { url = Api + "/lento.mp4", enhance = true });
    await Task.Delay(400);
    var busyState = await State();
    Check(busyState.GetProperty("enhancing").ValueKind == JsonValueKind.Object, "mostra a melhoria enquanto baixa");
    Check(busyState.GetProperty("activity").ValueKind == JsonValueKind.String, "o estado mostra em tempo real o que está acontecendo (atividade)");
    Check((await http.PostAsJsonAsync(Web + "/api/stop", new { })).IsSuccessStatusCode && (await casting).IsSuccessStatusCode, "Parar cancela a melhoria antes de chegar à TV");
    Check((await State()).GetProperty("enhancing").ValueKind == JsonValueKind.Null, "nada continua melhorando depois de Parar");
    var pr = await http.PostAsJsonAsync(Web + "/api/sites/probe", new { url = Api + "/site/anime/z" });
    var pj = await pr.Content.ReadFromJsonAsync<JsonElement>();
    Check(pr.IsSuccessStatusCode && pj.GetProperty("ok").GetBoolean() && pj.GetProperty("site").GetProperty("kind").GetString() == "direct", "agentes avaliam o site e cadastram sozinho");
    Check((await State()).GetProperty("sites").EnumerateArray().Any(s => s.GetProperty("host").GetString() == "localhost" && !s.GetProperty("builtin").GetBoolean()), "lista de sites mostra o cadastrado");
    Check(new Enhancer(root).Label(2160, false, 1080, "none") == "2160p → 1080p · com legenda" && new Enhancer(root).Label(480, false, 1080, "none") == "480p → 480p · com legenda", "sem melhoria, a imagem não é ampliada");
    // Vídeo do PC no lugar do link: vai para a TV pelo próprio servidor, em pedaços.
    var mine = Path.Combine(root, "Meu anime #1.mkv"); File.WriteAllText(mine, "0123456789");
    var before = (await State()).GetProperty("lastLink").GetString();
    var sent = await http.PostAsJsonAsync(Web + "/api/cast", new { url = mine, title = "Meu anime #1" });
    string castBody; lock (casts) castBody = casts.LastOrDefault() ?? "";
    var fileUrl = System.Text.RegularExpressions.Regex.Match(castBody, @"http://127\.0\.0\.1:18090/file/[a-f0-9]{16}/video\.mkv").Value;
    Check(sent.IsSuccessStatusCode && fileUrl != "" && castBody.Contains("DELIVERY_SERVE"), "arquivo do PC vai para a TV sem melhoria");
    var piece = new HttpRequestMessage(HttpMethod.Get, fileUrl); piece.Headers.Range = new(2, 4);
    var got = await http.SendAsync(piece);
    Check(got.StatusCode == HttpStatusCode.PartialContent && await got.Content.ReadAsStringAsync() == "234" && await http.GetStringAsync(fileUrl) == "0123456789", "o Castor lê o arquivo inteiro ou em pedaços");
    Check((await http.GetAsync(Web + "/file/0123456789abcdef/video.mkv")).StatusCode == HttpStatusCode.NotFound, "endereço de arquivo inventado não abre nada");
    var after = await State();
    Check(after.GetProperty("history")[0].GetProperty("link").GetString() == mine && after.GetProperty("lastLink").GetString() == before, "entra nos já assistidos sem tomar o campo do link");
    foreach (var bad in new[] { Path.Combine(root, "senha.json"), Path.Combine(root, "sumiu.mkv") })
        Check((await http.PostAsJsonAsync(Web + "/api/cast", new { url = bad })).StatusCode == HttpStatusCode.BadRequest, "recusa " + Path.GetFileName(bad));
    await http.PostAsJsonAsync(Web + "/api/stop", new { });
    _ = http.PostAsJsonAsync(Web + "/api/cast", new { url = Api + "/lento.mp4", enhance = true }).ContinueWith(_ => { });
    await Task.Delay(200); // sai com um pedido aberto
});
ui.Start();
Check(await Task.WhenAny(exited.Task, Task.Delay(20_000)) == exited.Task && exited.Task.Result < 6000, "Sair não trava, mesmo com um pedido em andamento");

var lan = (string)typeof(MidiServer).GetMethod("LanAddress", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;
Check(!lan.StartsWith("169.254."), "o QR code não usa placa desconectada");

// O Castor que cai é religado; o que o app encerrou, não. (O cmd sai na hora, como se tivesse caído.)
{
    var svc = new Services(root); int ups = 0;
    svc.Log += line => { if (line.Contains("iniciado")) Interlocked.Increment(ref ups); };
    typeof(Services).GetMethod("RunCastor", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(svc, ["cmd.exe", "/c exit", 18099]);
    Check(await Until(() => ups == 2), "o Castor que cai é religado");
    svc.StopCastor();
    await Task.Delay(2500);
    Check(ups == 2, "e fica parado quando o app o encerra");
}

// A primeira consulta falha (Castor ainda abrindo); o servidor precisa continuar procurando.
finds = 0;
var every = typeof(MidiServer).GetMethod("Every", BindingFlags.NonPublic | BindingFlags.Static)!;
using (var stop = new CancellationTokenSource())
{
    var probe = new Castor(Api);
    _ = (Task)every.Invoke(null, [50, (Func<Task>)probe.FindTv, stop.Token])!;
    Check(await Until(() => probe.DeviceName == "TV"), "continua procurando a TV depois de uma falha");
    stop.Cancel();
}

(Castor, Queue) New() { lock (casts) casts.Clear(); var c = new Castor(Api); return (c, new Queue(c, new Enhancer(root))); }
bool Played(params string[] names) { lock (casts) return casts.Count == names.Length; }

var (castor, queue) = New();
var links = new List<string>();
queue.OnCast = i => links.Add(i.Title!);
await queue.PlayNow(Ready("ep1", 600));
await castor.Control("seek", 642.4580000000001);
Check(seeks[0].Contains("\"642.458s\""), "posição vai com ponto e até 3 casas, mesmo no Windows em português");
castor.Cast!.Duration = 0.01; castor.Cast.Phase = "casting";
queue.Add(Broken("erro"));
queue.Add(Ready("ep3", 600));
Parallel.For(0, 8, _ => castor.TickEnhance()); // várias telas ao mesmo tempo
Check(await Until(() => links.Count == 2) && links[1] == "ep3" && queue.Error!.Contains("erro"), "episódio com erro é pulado com aviso");

(castor, queue) = New();
await castor.Start("http://v/direto.mp4", "http://v/direto.mp4");
queue.Add(Ready("ep4", 600));
var over = watch; watch = new(); over.SetResult(["""{"ended":{"completed":{}}}"""]);
Check(await Until(() => Played("direto", "ep4")), "a fila anda quando um vídeo sem melhoria termina");
Check(framed, "o pedido do Watch vai no envelope do Connect");

foreach (var last in new[] { """{"ended":{"completed":{}}}""", """{"ended":{"failed":{"code":"FAILURE_CODE_DEVICE_UNREACHABLE"}}}""" })
{
    watch = new();
    (castor, queue) = New();
    await queue.PlayNow(Ready("ep1", 600));
    queue.Add(Ready("ep2", 600)); queue.Add(Ready("ep3", 600));
    over = watch; watch = new(); over.SetResult([Playhead(100), last]);
    Check(await Until(() => queue.Pending != null) && Played("ep1") && queue.Pending!.Value.info.Title == "ep2", "sair do vídeo pela TV ou perder a TV deixa o próximo esperando");
}
(castor, queue) = New();
await queue.PlayNow(Ready("ep1", 600));
queue.Add(Ready("ep2", 600)); queue.Add(Ready("ep3", 600));
over = watch; watch = new(); over.SetResult([Playhead(598), """{"ended":{"completed":{}}}"""]);
Check(await Until(() => Played("ep1", "ep2")), "o fim avisado pela TV passa para o próximo");
await Task.Delay(300);
Check(Played("ep1", "ep2"), "e uma vez só");
{
    var c = new CastState { Id = "x", Phase = "connecting", EnhanceId = "e", Duration = 600, TickAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 9000 };
    var k = new Castor(Api); typeof(Castor).GetProperty("Cast")!.SetValue(k, c);
    void Says(string json) => Castor.ApplyUpdate(c, JsonDocument.Parse(json).RootElement);
    k.TickEnhance(); Check(c.PosBase == 0, "a TV ainda abrindo não conta tempo");
    Says(Playhead(500)); c.TickAt -= 3000; k.TickEnhance(); Check(c.Position is >= 503 and < 504, "a posição parte da que a TV disse");
    Says(Playhead(501, paused: true)); c.TickAt -= 3000; k.TickEnhance(); Check(c.Position == 501 && c.Paused, "a pausa feita no controle da TV aparece");
    Says(Playhead(501)); Check(!c.Paused, "e a volta também");
}

(castor, queue) = New();
await castor.Start("https://topanimes.org/episodio/x-episodio-1/", "http://cdn/1080.mp4", "DELIVERY_SERVE",
    headers: new() { ["Referer"] = "https://player.booonceivu.shop/?poxy=x" }, captions: new() { new Caption { Url = "https://lara.booonceivu.shop/legenda.vtt?url=x_pt.srt", Language = "pt", Name = "Português" } });
lock (casts)
    Check(casts[0].Contains("\"headers\":{\"Referer\":\"https://player.booonceivu.shop/?poxy=x\"}") && casts[0].Contains("\"captions\":[{\"url\":\"https://lara.booonceivu.shop/legenda.vtt?url=x_pt.srt\",\"language\":\"pt\","), "Castor manda headers (Referer) e captions (WebVTT) no stream pro DLNA");

(castor, queue) = New();
var slow = queue.PlayNow(Broken("lento"));
await Task.Delay(200);
await queue.PlayNow(Ready("ep5", 600));
await slow;
await Task.Delay(1800);
Check(castor.Cast!.Url.EndsWith("ep5") && Played("ep5"), "trocar de episódio desiste do anterior");

(castor, queue) = New();
await queue.PlayNow(Ready("na-tv", 600));
queue.Add(Ready("ep8", 600));
var ep9 = Ready("ep9", 600);
var watched = await queue.Watch(ep9);
Check(ep9.Mode == "720p → 1080p" && new SourceInfo(null, 800, null, "", "", 1920).Lines == 1080 && new SourceInfo(null, 480, null, "", "", 640).Lines == 480, "mostra a qualidade original e a de saída, mesmo em vídeo de cinema");
Check(File.Exists(watched) && watched!.Contains("ep9") && Played("na-tv") && JsonSerializer.Serialize(queue.Status()).Contains("ep8"), "Assistir no PC devolve o arquivo sem mexer na TV nem na fila");
var gone = queue.Watch(Broken("lento"));
await Task.Delay(200);
Check(queue.CancelAll() && await gone == null, "Parar cancela o que ia ser assistido no PC");

(castor, queue) = New();
tvOn = false;
queue.Add(Ready("ep6", 600)); queue.Add(Ready("ep7", 600));
Check(await Until(() => queue.Pending != null) && queue.Pending!.Value.info.Title == "ep6", "TV desligada guarda o episódio pronto");
tvOn = true;
Check(await queue.StartPending() && Played("ep6"), "e ele toca quando a TV volta");

var video = Path.Combine(root, "ep.mkv"); var good = Path.Combine(root, "melhorados", "ep.mp4");
Directory.CreateDirectory(Path.GetDirectoryName(good)!);
File.WriteAllText(video, "não é vídeo"); File.WriteAllText(good, "cópia boa");
var local = new LocalEnhancer(new Enhancer(root, ffmpeg: "nao-existe", ffprobe: "nao-existe"));
local.Add(video, false, 1080);
Check(await Until(() => local.Jobs[0].Phase == "failed") && File.ReadAllText(good) == "cópia boa", "falhar preserva a cópia melhorada que já existia");
var twin = Path.Combine(root, "ep.mp4"); File.WriteAllText(twin, "outro formato");
local.Add(video, false, 1080); local.Add(twin, false, 1080);
Check(local.Jobs[^2].OutPath.EndsWith("ep.mkv.mp4") && local.Jobs[^1].OutPath.EndsWith("ep.mp4.mp4"), "mesmo nome em outro formato: uma cópia não apaga a outra");
{
    var f = Path.Combine(root, "auth.json"); var a = new Auth(f); a.Create("1234");
    var text = File.ReadAllText(f); var at = File.GetLastWriteTimeUtc(f);
    Check(new Auth(f).Cookie() == a.Cookie() && File.GetLastWriteTimeUtc(f) == at && !File.Exists(f + ".tmp"), "a senha certa não é regravada ao abrir");
    File.WriteAllText(f, text[..40]);
    Check(!new Auth(f).Configured, "arquivo de senha cortado não impede de abrir");
}

// Agentes de sites: parsing, persistência e o site cadastrado resolvendo como nativo.
{
    var html = """<html><head><meta property="og:site_name" content="Fansub Legal"></head><body><a href="https://od.lk/abc">Episódio 1</a><a href="/v/anime-episodio-2.mp4">2</a><a href="/pagina/2">próxima</a></body></html>""";
    var eps = Resolvers.ParseDirectLinks(html, "https://fansub.example");
    Check(eps.Count == 2 && eps[0].Id == "https://od.lk/abc" && eps[1].Number == 2, "agente de links diretos acha os episódios");
    Check(Resolvers.IsDirectVideo("https://od.lk/x") && !Resolvers.IsDirectVideo("https://x.com/pagina"), "só link de vídeo conta");
    Check(Resolvers.ParseEpisodes("""<div class="episode-card" data-episode-number="1" data-episode-title="Começo"><a href="/episodio/anime-episodio-1">1</a></div>""", "https://x.to").Count == 1, "agente WordPress lê o layout de cartões");

    var store = new SiteStore(Path.Combine(root, "sites.json"));
    Check(store.ForHost("localhost") != null && store.ForHost("www.localhost") != null, "o cadastro da rota persistiu e www. não duplica");
    Resolvers.Sites = store;
    var choose = await Resolvers.ResolveLink(Api + "/site/anime/z", null, null);
    Check(choose.Choose != null && JsonSerializer.Serialize(choose.Choose).Contains("ep1.mp4"), "site cadastrado resolve a lista de episódios");
    var one = await Resolvers.ResolveLink(Api + "/site/anime/z", Api + "/site/ep2.mp4", null);
    Check(one.StreamUrl == Api + "/site/ep2.mp4", "episódio escolhido no site cadastrado vira stream direto");
    try { await Resolvers.ResolveLink(Api + "/site/anime/z", "https://evil.com/pagina", null); Check(false, "episódio que não é vídeo é recusado"); }
    catch (HttpErr e) { Check(e.Message.Contains("Episódio inválido"), "episódio que não é vídeo é recusado"); }

    store.Remove("localhost");
    Check(new SiteStore(Path.Combine(root, "sites.json")).ForHost("localhost") == null, "remover persiste");
    var auto = await Resolvers.ResolveLink(Api + "/site/anime/z", null, null);
    Check(auto.Choose != null && store.ForHost("localhost") != null, "link desconhecido passa pelos agentes e cadastra na hora");

    // TopAnimes: lista do anime, players do episódio, MP4 1080p do jwplayer (com
    // Referer exigido pela CDN) e legendas do JSON do outro player.
    var tapAnime = """<title>Assistir Teste Online em PT-BR - TOPANIMES.ORG</title><ul class='episodios'><li class='mark-1' data-id='1'><div class='episodiotitle'><a href='https://topanimes.org/episodio/teste-episodio-1/'>Episódio 1</a></div></li></ul>""";
    Check(Resolvers.TopanimesParseEpisodes(tapAnime, "https://topanimes.org").Count == 1 && Resolvers.TopanimesKind("https://topanimes.org/episodio/x/") == "episode" && Resolvers.TopanimesKind("https://evil.com/animes/x/") == null, "TopAnimes lê a lista do layout com atributos");
    var tapProt = """<div id="tap-episode-player"><div class="tap-episode-servers"><button type="button" class="tap-open" data-num="1">Zuplay</button><button type="button" class="tap-open" data-num="2">Vidstreaming</button></div></div><script>(function(){let d=new URLSearchParams({action:"tap_secure_issue",episode:"722881",num:selected.dataset.num,nonce:"40344ecaad"});fetch("https://topanimes.org/wp-admin/admin-ajax.php",{method:"POST",body:d});})();</script>""";
    var tapAccess = Resolvers.ProtectorAccess(tapProt, "https://topanimes.org/episodio/x/");
    Check(tapAccess != null && tapAccess.Value.episode == "722881" && tapAccess.Value.nonce == "40344ecaad" && tapAccess.Value.nums.SequenceEqual(new[] { "1", "2" }) && tapAccess.Value.ajaxUrl == "https://topanimes.org/wp-admin/admin-ajax.php" && Resolvers.ProtectorAccess("<html></html>", "https://topanimes.org/episodio/x/") == null, "TopAnimes lê id, nonce, servidores e admin-ajax do protetor");
    Check(await Resolvers.AnimeLinkFor("https://topanimes.org/episodio/black-clover-2-episodio-13/") == "https://topanimes.org/animes/black-clover-2/"
        && await Resolvers.AnimeLinkFor("https://animesonlinecc.to/episodio/black-clover-2nd-season-episodio-01") == "https://animesonlinecc.to/anime/black-clover-2nd-season/"
        && await Resolvers.AnimeLinkFor("https://topanimes.org/animes/black-clover-2/") == null, "link de episódio vira link do anime (TopAnimes e WordPress)");
    var tapChoose = await Resolvers.TopanimesEpisodes(Api + "/ta/anime/x/");
    Check(JsonSerializer.Serialize(tapChoose).Contains("teste-episodio-1"), "TopAnimes lista episódios da página do anime");
    var tapStream = await Resolvers.TopanimesStream(Api + "/ta/episodio/teste-episodio-1/");
    Check(tapStream.StreamUrl == Api + "/ta/1080.mp4" && tapStream.Format == null && tapStream.Delivery == "DELIVERY_SERVE", "TopAnimes pega o MP4 1080p do jwplayer (a CDN exige Referer: Castor serve a TV)");
    Check(tapStream.Referer == Api + "/ta/player?id=zu" && tapStream.Headers?["Referer"] == Api + "/ta/player?id=zu" && tapStream.Headers?["Sec-Fetch-Dest"] == "video" && tapStream.Headers?["Sec-Fetch-Mode"] == "no-cors" && tapStream.Subtitle == null && tapStream.Captions == null && tapStream.CacheTag == "tap4", "TopAnimes manda o Referer/Sec-Fetch-Mode no MP4 1080p e não duplica a legenda (o MP4 já é hardsub)");
    Check(tapStream.Captions == null, "MP4 hardsub não leva legenda externa por cima");
    var tapFallback = await Resolvers.TopanimesStream(Api + "/ta/episodio/fallback-episodio-1/");
    Check(tapFallback.StreamUrl == Api + "/ta/sd.m3u8" && tapFallback.Format == "hls" && tapFallback.Delivery == null && tapFallback.Headers?["Referer"] == Api + "/ta/player?id=json" && tapFallback.Subtitle == Api + "/ta/pt.vtt" && tapFallback.Captions?.Any(c => c.Language == "pt" && c.Name == "Português") == true && tapFallback.Captions?.Any(c => c.Language == "en") == true && tapFallback.CacheTag == "tap4", "MP4 bloqueado (403) cai pro HLS do JSON, mantendo header e legenda PT-BR/EN (só o HLS leva legendas)");

    // Agente players com o mesmo "protetor": aprova o site e resolve pelo player.php.
    var ptStore = new SiteStore();
    var ptProbe = await SiteAgents.Probe(Api + "/pt/animes/show/", ptStore);
    Check(ptProbe.Ok && ptProbe.Site!.Kind == "players" && ptStore.ForHost("localhost") != null, "agente players aprova site com protetor (tap_secure_issue)");
    var ptOne = await Resolvers.EmbedStream(Api + "/pt/episodio/show-episodio-1/", true);
    Check(ptOne?.Url == Api + "/pt/1080.mp4" && ptOne.Referer == Api + "/player.php?id=1" && ptOne.NeedsReferer && ptOne.Captions?.Any(cp => cp.Language == "pt" && cp.Name == "Português") == true && ptOne.Subtitle == Api + "/pt/pt.vtt", "protetor: agente pega o MP4 1080p do player.php com as legendas do JSON");

    // Agente players: a mesma análise do TopAnimes aplicada a um site novo.
    var genFrames = Resolvers.IframeSrcs($"<iframe src='/aviso/?url={Uri.EscapeDataString("https://p.example/x")}'></iframe>", "https://site.to/ep/");
    Check(genFrames.Count == 1 && genFrames[0] == "https://p.example/x", "iframes desembrulham o aviso/?url=");
    Check(Resolvers.IsEpisodeLikeUrl("https://x.to/episodio/a/") && !Resolvers.IsEpisodeLikeUrl("https://x.to/animes/a/"), "reconhece página de episódio");
    var genStore = new SiteStore();
    var genProbe = await SiteAgents.Probe(Api + "/gen/animes/show/", genStore);
    Check(genProbe.Ok && genProbe.Site!.Kind == "players" && genProbe.Site.Episodes == 2, "agente players aprova site com lista DooPlay e player JSON");
    Resolvers.Sites = genStore;
    var genChoose = await Resolvers.ResolveLink(Api + "/gen/animes/show/", null, null);
    Check(JsonSerializer.Serialize(genChoose.Choose).Contains("show-episodio-2"), "site players cadastrado lista episódios");
    var genOne = await Resolvers.ResolveLink(Api + "/gen/animes/show/", Api + "/gen/episodio/show-episodio-1/", null);
    Check(genOne.StreamUrl == Api + "/gen/sd.m3u8" && genOne.Format == "hls", "site players resolve o episódio pulando o player bloqueado (403)");
    try { await Resolvers.ResolveLink(Api + "/gen/animes/show/", "https://outro.example/episodio/x/", null); Check(false, "episódio de outro site é recusado no players"); }
    catch (HttpErr e) { Check(e.Message.Contains("Episódio inválido"), "episódio de outro site é recusado no players"); }

    // Lição do TopAnimes no agente players: JSON só tem HLS SD + legendas; o HTML
    // do mesmo player tem o MP4 1080p rotulado, que exige Referer + Sec-Fetch-Dest.
    Check(Resolvers.PlayerSourcesFromHtml("""<script>var V="https://x.example/1080.mp4",T="mp4";</script>""")[0].url == "https://x.example/1080.mp4", "player HTML: var V vira fonte de vídeo");
    Check(Resolvers.QualityRank("1080p", "https://x.example/a.mp4") > Resolvers.QualityRank("720p", "https://x.example/b.mp4") && Resolvers.QualityRank("SD", "https://x.example/sd.m3u8") == 0, "qualidade pelo rótulo numérico, ignorando rótulos SD/LD/FD");
    Check(Resolvers.PlayerSourcesFromJson("""{"sources":[{"file":"https://x.example/1080.mp4","label":"1080p"}]}""")[0] is ("https://x.example/1080.mp4", "1080p"), "fontes do JSON vêm com o rótulo do objeto");
    Check(Resolvers.PlayerCaptionsFromJson("""{"legendas":[{"label":"en-US","url":"https://x.example/e.vtt"}]}""")[0] is { Language: "en" }, "legendas do JSON viram códigos de idioma");
    var plStore = new SiteStore();
    var plProbe = await SiteAgents.Probe(Api + "/pl/animes/show/", plStore);
    Check(plProbe.Ok && plProbe.Site!.Kind == "players", "agente players lê o HTML e o JSON do player e aprova o site");
    Resolvers.Sites = plStore;
    var plOne = await Resolvers.ResolveLink(Api + "/pl/animes/show/", Api + "/pl/episodio/show-episodio-1/", null);
    Check(plOne.StreamUrl == Api + "/pl/1080.mp4" && plOne.Format == null && plOne.Delivery == "DELIVERY_SERVE", "site players pega o MP4 1080p do HTML (não o HLS SD do JSON) e manda o Castor servir com Referer");
    Check(plOne.Referer == Api + "/pl/player?id=1" && plOne.Headers?["Referer"] == Api + "/pl/player?id=1" && plOne.Headers?["Sec-Fetch-Dest"] == "video" && plOne.Headers?["Sec-Fetch-Mode"] == "no-cors" && plOne.Subtitle == Api + "/pl/pt.vtt" && plOne.Captions?.Any(c => c.Language == "en") == true && plOne.CacheTag == "pl2", "stream genérico leva o Referer do player, Sec-Fetch-Dest/Mode e as legendas do JSON");

    // Tema WordPress com episódio no slug (Gogoanime): player em data-src e idiomas.
    Check(Resolvers.IsEpisodeLikeUrl("https://x.to/show-episode-12-english-subbed/") && !Resolvers.IsEpisodeLikeUrl("https://x.to/category/show/"), "reconhece episódio no slug");
    var ggStore = new SiteStore();
    var ggProbe = await SiteAgents.Probe(Api + "/gg/category/show/", ggStore);
    Check(ggProbe.Ok && ggProbe.Site!.Kind == "players" && ggProbe.Site.Episodes == 2 && ggProbe.Site.Langs.Contains("en"), "agente players aprova site com episódio no slug e player data-src");
    Resolvers.Sites = ggStore;
    var ggChoose = await Resolvers.ResolveLink(Api + "/gg/category/show/", null, null);
    var ggJson = JsonSerializer.Serialize(ggChoose.Choose);
    Check(ggJson.Contains("show-episode-2") && ggJson.Contains("show-episode-3") && !ggJson.Contains("Archives") && !ggJson.Contains("other-episode"), "site com slug lista episódios de todas as páginas, sem sidebar nem Archives");
    var ggOne = await Resolvers.ResolveLink(Api + "/gg/category/show/", Api + "/gg/show-episode-1-english-subbed/", null);
    Check(ggOne.StreamUrl == Api + "/gg/sd.mp4", "site com slug resolve o episódio pelo player data-src");

    // Meus Animes: lista com temporadas (se-t) e player meusdoramas (SPA get-video.php).
    var msStore = new SiteStore();
    var msList = Resolvers.ParseDooPlayEpisodes("""<div class='se-c'><span class='se-t se-o'>1</span><div class='episodiotitle'><a href='/e/show-1-episodio-1/'>Episódio 1</a></div></div><div class='se-c'><span class='se-t'>2</span><div class='episodiotitle'><a href='/e/show-2-episodio-1/'>Episódio 1</a></div></div>""", Api);
    Check(msList.Count == 2 && msList[0].Season == 1 && msList[1].Season == 2 && msList[1].Number == 1, "lista DooPlay separa temporadas pelos marcadores se-t");
    Check(Resolvers.MeusPlayerVideo(Api + "/ms/serv/#/video/62255/2/1/") == (Api, "62255", "2", "1") && Resolvers.MeusPlayerVideo("https://outro.example/embed/1") == null, "reconhece o hash #/video/<tmdb>/<temp>/<ep> do player meusdoramas");
    var msProbe = await SiteAgents.Probe(Api + "/ms/a/show/", msStore);
    Check(msProbe.Ok && msProbe.Site!.Kind == "players" && msProbe.Site.Episodes == 2 && msProbe.Site.Langs.Contains("pt-BR"), "agente players aprova Meus Animes pelo player meusdoramas");
    Resolvers.Sites = msStore;
    var msJson = JsonSerializer.Serialize((await Resolvers.ResolveLink(Api + "/ms/a/show/", null, null)).Choose);
    Check(msJson.Contains("show-2-episodio-1") && msJson.Contains("MS Show"), "Meus Animes lista as duas temporadas com o título limpo");
    var msOne = await Resolvers.ResolveLink(Api + "/ms/a/show/", Api + "/ms/e/show-1-episodio-1/", null);
    var msTwo = await Resolvers.ResolveLink(Api + "/ms/a/show/", Api + "/ms/e/show-2-episodio-1/", null);
    Check(msOne.StreamUrl == Api + "/ms/720.mp4" && msTwo.StreamUrl == Api + "/ms/720.mp4", "player meusdoramas resolve videoUrl em texto e em lista rotulada");

    // AnimesDigital: lista item_ep e o base64 escondido no iframe.
    Check(Resolvers.AnimesdigitalKind("https://animesdigital.org/anime/a/1") == "anime" && Resolvers.AnimesdigitalKind("https://animesdigital.org/video/a/11/") == "episode" && Resolvers.AnimesdigitalKind("https://evil.com/anime/a/1") == null, "AnimesDigital reconhece anime e episódio");
    var adB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("http://localhost:18091/ad/blog.html"));
    var adFrames = Resolvers.IframeSrcs($"<iframe src='/ad/{adB64}/12/bg.mp4?p=2'></iframe>", Api + "/ad/video/a/11/");
    Check(adFrames.Count == 1 && adFrames[0] == Api + "/ad/blog.html", "iframe desembrulha o base64 do AnimesDigital");
    var adJson = JsonSerializer.Serialize(await Resolvers.AnimesdigitalEpisodes(Api + "/ad/anime/a/1"));
    Check(adJson.Contains("video/a/11") && adJson.Contains("Teste") && !adJson.Contains("Todos Episódios"), "AnimesDigital lista episódios do item_ep");
    Check(SiteAgents.DetectLangs("<html lang='pt-BR'>x</html>").Contains("pt-BR") && SiteAgents.DetectLangs("<html lang='en-US'>Episode 1 English Subbed</html>").Contains("en"), "detecta idiomas do site");

    // Dailymotion: id no iframe lazy/embed/script/csg, config URL e SRT → WebVTT.
    var dmHtml = """<iframe src="about:blank" data-litespeed-src="https://geo.dailymotion.com/player/x1.html?video=AbC123"></iframe><script src="https://geo.dailymotion.com/player/xd.js" data-video="XyZ789"></script><iframe src="https://www.dailymotion.com/embed/video/Emb456"></iframe>""";
    Check(Resolvers.DailymotionIds(dmHtml).SequenceEqual(new[] { "AbC123", "Emb456", "XyZ789" }), "Dailymotion: acha o id no iframe lazy, embed e script data-video");
    var dmCsg = Convert.ToBase64String(Encoding.UTF8.GetBytes("""<iframe src="https://geo.dailymotion.com/player/y.html?video=Csg123"></iframe>"""));
    Check(Resolvers.DailymotionIds($"""<iframe data-csg="{dmCsg}"></iframe>""").SequenceEqual(new[] { "Csg123" }), "Dailymotion: acha o id dentro do data-csg em base64");
    Check(Resolvers.IframeSrcs(dmHtml, "https://site.example/").FirstOrDefault() == "https://geo.dailymotion.com/player/x1.html?video=AbC123", "iframe aceita data-litespeed-src");
    Check(Resolvers.DailymotionConfigUrls("""<iframe data-player-config-url="/api/player-config?episode_id=821&amp;server_id=4791"></iframe>""", "https://site.example/watch/x").FirstOrDefault() == "https://site.example/api/player-config?episode_id=821&server_id=4791", "lê a URL do player-config do iframe");
    Check(Resolvers.SrtToVtt("\uFEFF1\r\n00:00:00,000 --> 00:00:06,200\r\nOlá\r\n") == "WEBVTT\n\n1\n00:00:00.000 --> 00:00:06.200\nOlá\n", "SRT do Dailymotion vira WebVTT");

    // Adblock do navegador embutido: hosts, regras ABP com opções, exceções e cosméticos.
    var ad = new AdFilter();
    foreach (var line in new[]
    {
        "||ads.example^", "||3p.example^$third-party", "||first.example^$~third-party", "||scr.example^$script",
        "||img.example^$image,domain=site.example", "||white.example^", "@@||white.example^",
        "||excluded.example^$domain=~allow.example", "||unknown.example^$redirect=noop.js",
        "@@||whitelisted.example^$document", "0.0.0.0 hosts.example", "127.0.0.1 localhost",
        "site.example##.ad-box", "site.example,other.example##.sponsor", "##.generic-ad", "##+js(nope)",
        "anything.example#@#.x", "||dns.example^$document",
    }) ad.AddLine(line);
    Check(ad.IsBlocked("https://x.ads.example/a.js", "https://site.example/", "script") && ad.IsBlocked("https://hosts.example/a.js", "https://site.example/", "script"), "adblock: bloqueia dominio e subdominio (||dominio^ e hosts)");
    Check(ad.IsBlocked("https://3p.example/a.js", "https://site.example/", "script") && !ad.IsBlocked("https://3p.example/a.js", "https://3p.example/", "script"), "adblock: $third-party só vale em terceiros");
    Check(ad.IsBlocked("https://first.example/a.js", "https://first.example/", "script") && !ad.IsBlocked("https://first.example/a.js", "https://other.example/", "script"), "adblock: $~third-party só vale em primeira parte");
    Check(ad.IsBlocked("https://scr.example/a.js", "https://site.example/", "script") && !ad.IsBlocked("https://scr.example/a.css", "https://site.example/", "stylesheet"), "adblock: $script não pega css");
    Check(ad.IsBlocked("https://img.example/a.png", "https://site.example/", "image") && !ad.IsBlocked("https://img.example/a.png", "https://other.example/", "image") && !ad.IsBlocked("https://img.example/a.js", "https://site.example/", "script"), "adblock: $image,domain= respeita tipo e página");
    Check(!ad.IsBlocked("https://white.example/a.js", "https://site.example/", "script") && !ad.IsBlocked("https://excluded.example/a.js", "https://allow.example/", "script") && ad.IsBlocked("https://excluded.example/a.js", "https://site.example/", "script"), "adblock: exceções @@ e domain=~ liberam");
    Check(!ad.IsBlocked("https://unknown.example/a.js", "https://site.example/", "script") && !ad.IsBlocked("https://localhost/a.js", "https://site.example/", "script"), "adblock: opção desconhecida e localhost ficam de fora");
    Check(ad.IsBlocked("https://dns.example/a.js", "https://site.example/", "document") && !ad.IsBlocked("https://dns.example/a.js", "https://site.example/", "script"), "adblock: $document vale para navegação (redirect de anúncio)");
    Check(!ad.IsBlocked("https://ads.example/a.js", "https://whitelisted.example/", "script") && !ad.IsBlocked("https://ads.example/a.js", "https://sub.whitelisted.example/", "script"), "adblock: página com @@$document fica liberada inteira");
    var adCss = ad.CssFor("sub.site.example") ?? "";
    Check(adCss.Contains(".generic-ad{display:none!important}") && adCss.Contains(".ad-box{display:none!important}") && adCss.Contains(".sponsor{display:none!important}") && !adCss.Contains("+js") && !adCss.Contains(".x{"), "adblock: CSS cosmético junta genérico e do domínio (sem scriptlets nem exceções)");
    Check(ad.CssFor("whitelisted.example") == null, "adblock: página liberada não recebe CSS");
    var adFallback = AdBlock.Fallback();
    Check(adFallback.IsBlocked("https://pagead2.googlesyndication.com/pagead/js/adsbygoogle.js", "https://meusanimes.blog/", "script") && !adFallback.IsBlocked("https://meusanimes.blog/e/x/", "https://meusanimes.blog/", "document"), "adblock: lista mínima embutida já bloqueia o básico e não o site");
    Check(BrowseHome.Html(Array.Empty<object>()).Contains("Usar este link") && BrowseHome.Html(Array.Empty<object>(), en: true) is var enHome && enHome.Contains("Use this link") && !enHome.Contains("Navegar"), "página do navegador embutido em português e em inglês");
    Check(AdBlock.CleanScript.Contains("getComputedStyle") && AdBlock.CleanScript.Contains("beforeunload"), "adblock: script cosmético anti-overlay/popunder presente");

    // Catálogo pré-aprovado: entra na loja e removido não ressuscita.
    var seedStore = new SiteStore(Path.Combine(root, "sites-seed.json"));
    Check(seedStore.ForHost("gogoanime.by") != null && seedStore.ForHost("gogoanime.by")!.Langs.Contains("en"), "catálogo pré-aprovado entra na loja");
    seedStore.Remove("gogoanime.by");
    Check(new SiteStore(Path.Combine(root, "sites-seed.json")).ForHost("gogoanime.by") == null, "removido do catálogo não ressuscita");
}

// Usa a internet: instala o Castor como a tela Dependências, com o npm que já está no PC.
var clean = Directory.CreateDirectory(Path.Combine(root, "pasta nova")).FullName;
foreach (var f in new[] { "package.json", "package-lock.json" }) File.Copy(Path.Combine(repo, f), Path.Combine(clean, f));
var setup = new SenpaiCast.Setup(clean);
var log = new List<string>();
try { await setup.NpmInstall(default, new Log(log.Add)); } catch (Exception e) { log.Add(e.Message); }
Check(setup.HasCastor, "instala o Castor em uma pasta nova" + (setup.HasCastor ? "" : ": " + string.Join(" ", log)));

try { Directory.Delete(root, true); } catch { }
Environment.Exit(0);

sealed class Log(Action<string> write) : IProgress<string> { public void Report(string line) => write(line); }
