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
using SenpaiCast.Server;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = new("pt-BR"); // vírgula decimal
void Check(bool ok, string what) { if (!ok) { Console.WriteLine("FALHOU: " + what); Environment.Exit(1); } Console.WriteLine("ok  " + what); }
async Task<bool> Until(Func<bool> ok, int ms = 8000) { for (var t = Stopwatch.StartNew(); t.ElapsedMilliseconds < ms; await Task.Delay(20)) if (ok()) return true; return ok(); }

var repo = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, ".."));
static string Here([System.Runtime.CompilerServices.CallerFilePath] string p = "") => p;
var root = Directory.CreateTempSubdirectory("senpaicast-servidor-").FullName;
Directory.CreateDirectory(Path.Combine(root, "anime4k"));
foreach (var f in Directory.GetFiles(Path.Combine(repo, "anime4k"))) File.Copy(f, Path.Combine(root, "anime4k", Path.GetFileName(f)));

const string Api = "http://localhost:18091", Web = "http://127.0.0.1:18090";
List<string> casts = [], seeks = [];
bool tvOn = true; int finds = 0, findFailures = 1;
var watch = new TaskCompletionSource();
using var fake = new HttpListener();
fake.Prefixes.Add(Api + "/");
fake.Start();
_ = Task.Run(async () => { while (true) { var c = await fake.GetContextAsync(); _ = Task.Run(() => Answer(c)); } });
async Task Answer(HttpListenerContext c)
{
    var url = c.Request.RawUrl!; var body = new StreamReader(c.Request.InputStream).ReadToEnd(); var reply = "{}";
    if (url == "/lento.mp4") { await Task.Delay(1500); c.Response.StatusCode = 404; }
    if (url == "/erro.mp4") c.Response.StatusCode = 404;
    if (url.EndsWith("Watch")) { await watch.Task; reply = ""; }
    if (url.EndsWith("Seek")) lock (seeks) seeks.Add(body);
    if (url.EndsWith("/Cast")) { lock (casts) casts.Add(body); reply = """{"castId":"c1"}"""; }
    if (url.EndsWith("ListDevices"))
    {
        if (Interlocked.Increment(ref finds) <= findFailures) c.Response.StatusCode = 500;
        reply = tvOn ? """{"devices":[{"id":"1","name":"TV","type":"DEVICE_TYPE_DLNA"}]}""" : "{}";
    }
    c.Response.Close(Encoding.UTF8.GetBytes(reply), false);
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
    var casting = http.PostAsJsonAsync(Web + "/api/cast", new { url = Api + "/lento.mp4", enhance = true });
    await Task.Delay(400);
    Check((await State()).GetProperty("enhancing").ValueKind == JsonValueKind.Object, "mostra a melhoria enquanto baixa");
    Check((await http.PostAsJsonAsync(Web + "/api/stop", new { })).IsSuccessStatusCode && (await casting).IsSuccessStatusCode, "Parar cancela a melhoria antes de chegar à TV");
    Check((await State()).GetProperty("enhancing").ValueKind == JsonValueKind.Null, "nada continua melhorando depois de Parar");
    _ = http.PostAsJsonAsync(Web + "/api/cast", new { url = Api + "/lento.mp4", enhance = true }).ContinueWith(_ => { });
    await Task.Delay(200); // sai com um pedido aberto
});
ui.Start();
Check(await Task.WhenAny(exited.Task, Task.Delay(20_000)) == exited.Task && exited.Task.Result < 6000, "Sair não trava, mesmo com um pedido em andamento");

var lan = (string)typeof(MidiServer).GetMethod("LanAddress", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;
Check(!lan.StartsWith("169.254."), "o QR code não usa placa desconectada");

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
castor.Cast!.Duration = 0.01;
queue.Add(Broken("erro"));
queue.Add(Ready("ep3", 600));
Parallel.For(0, 8, _ => castor.TickEnhance()); // várias telas ao mesmo tempo
Check(await Until(() => links.Count == 2) && links[1] == "ep3" && queue.Error!.Contains("erro"), "episódio com erro é pulado com aviso");

(castor, queue) = New();
await castor.Start("http://v/direto.mp4", "http://v/direto.mp4");
queue.Add(Ready("ep4", 600));
watch.SetResult();
Check(await Until(() => Played("direto", "ep4")), "a fila anda quando um vídeo sem melhoria termina");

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
var watched = await queue.Watch(Ready("ep9", 600));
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
