#:project ../app/SenpaiCast.csproj
#:property TargetFramework=net10.0-windows
#:property PublishAot=false
// Rodar: dotnet run tests/updater.cs
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using SenpaiCast;

var tmp = Directory.CreateTempSubdirectory("senpaicast-updater-").FullName;
void Write(string rel, string text) { var p = Path.Combine(tmp, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
string Read(string rel) => File.ReadAllText(Path.Combine(tmp, rel));
void Check(bool ok, string what) { if (!ok) throw new Exception("FALHOU: " + what); Console.WriteLine("ok  " + what); }

foreach (var (f, t) in new[] { ("dist/SenpaiCast.exe", "exe"), ("index.html", "pagina"), ("config.yaml", "config") }) { Write("app/" + f, t + " antigo"); Write("pkg/" + f, t + " novo"); }
Write("app/senha.json", "minha senha");
ZipFile.CreateFromDirectory(Path.Combine(tmp, "pkg"), Path.Combine(tmp, "p.zip"));
var zip = File.ReadAllBytes(Path.Combine(tmp, "p.zip"));
var goodDigest = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(zip));
var digest = goodDigest;

const string Base = "http://localhost:8098/";
using var web = new HttpListener();
web.Prefixes.Add(Base);
web.Start();
_ = Task.Run(async () =>
{
    while (true)
    {
        var c = await web.GetContextAsync();
        var body = c.Request.RawUrl == "/zip" ? zip : Encoding.UTF8.GetBytes($$"""{"tag_name":"v1.2.0","assets":[{"name":"SenpaiCast-win-x64.zip","digest":"{{digest}}","browser_download_url":"{{Base}}zip"}]}""");
        if (c.Request.RawUrl == "/vazio") c.Response.StatusCode = 404;
        c.Response.Close(body, false);
    }
});

var root = Path.Combine(tmp, "app");
Updater With(string version, string path = "latest") => new(root, Base + path, new Version(version));

Check(await With("1.2.0.0").CheckAsync() == null, "mesma versão não baixa");
Check(await With("1.3.0.0").CheckAsync() == null, "nunca volta para versão mais antiga");
Check(await With("1.1.0.0", "vazio").CheckAsync() == null, "sem versão publicada não é erro");

digest = "sha256:errado";
var refused = false;
try { await With("1.1.0.0").CheckAsync(); } catch (InvalidDataException) { refused = true; }
Check(refused && With("1.1.0.0").Ready == null, "arquivo adulterado é recusado");
digest = goodDigest;

Directory.CreateDirectory(Path.Combine(root, ".git"));
Check(await With("1.1.0.0").CheckAsync() == null, "cópia do git não atualiza");
Directory.Delete(Path.Combine(root, ".git"));

Check(await With("1.1.0.0").CheckAsync() == new Version(1, 2, 0) && With("1.1.0.0").Ready != null, "versão nova é baixada e fica pronta");
Check(With("1.2.0.0").Ready == null, "a mesma versão não é instalada duas vezes");

var (from, backup) = (Path.Combine(root, ".update", "novo"), Path.Combine(root, ".update", "antigo"));
using (File.Open(Path.Combine(root, "index.html"), FileMode.Open, FileAccess.Read, FileShare.None))
{
    var failed = false;
    try { Updater.Replace(from, root, backup); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed = true; }
    Check(failed && Read("app/dist/SenpaiCast.exe") == "exe antigo", "arquivo em uso desfaz a troca inteira");
}
Updater.Replace(from, root, backup);
Check(Read("app/dist/SenpaiCast.exe") == "exe novo" && Read("app/index.html") == "pagina novo", "troca os arquivos do app");
Check(Read("app/senha.json") == "minha senha" && Read("app/config.yaml") == "config antigo", "preserva senha e configuração");
Directory.Delete(tmp, true);
