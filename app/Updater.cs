using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.IO.Compression;

namespace SenpaiCast;

// Atualiza pelas versões publicadas no GitHub: baixa para .update/ com o app aberto e
// troca os arquivos com ele fechado, usando o próprio executável novo como instalador.
// shortcut: não reinstala o Castor; se uma versão mudar o package.json, comparar aqui e rodar npm install.
public sealed class Updater
{
    const string Asset = "SenpaiCast-win-x64.zip";
    static readonly HttpClient Http = new() { DefaultRequestHeaders = { { "User-Agent", "SenpaiCast" } } };
    readonly string _root, _api, _dir, _new, _mark;
    public Version Current { get; }

    public Updater(string root, string api = "https://api.github.com/repos/nicolastd5/Senpai-Cast/releases/latest", Version? current = null)
    {
        _root = root; _api = api;
        _dir = Path.Combine(root, ".update");
        _new = Path.Combine(_dir, "novo");
        _mark = Path.Combine(_dir, "pronto.txt");
        Current = current ?? typeof(Updater).Assembly.GetName().Version!;
    }

    // Numa cópia do git a troca sobrescreveria código; ali quem atualiza é o git pull.
    public bool Enabled => !Path.Exists(Path.Combine(_root, ".git"));

    // Versão já baixada e conferida, esperando o app fechar.
    public Version? Ready => Enabled && File.Exists(_mark) && Version.TryParse(File.ReadAllText(_mark), out var v) && v > Current ? v : null;

    public async Task<Version?> CheckAsync()
    {
        if (!Enabled) return null;
        if (Ready is { } ready) return ready;
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);

        using var res = await Http.GetAsync(_api);
        if (res.StatusCode == HttpStatusCode.NotFound) return null; // nenhuma versão publicada
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        if (!Version.TryParse(doc.RootElement.GetProperty("tag_name").GetString()!.TrimStart('v'), out var latest) || latest <= Current) return null;
        var asset = doc.RootElement.GetProperty("assets").EnumerateArray().FirstOrDefault(a => a.GetProperty("name").GetString() == Asset);
        if (asset.ValueKind == JsonValueKind.Undefined) return null; // versão ainda sendo publicada

        Directory.CreateDirectory(_dir);
        var zip = Path.Combine(_dir, "pacote.zip");
        using (var file = File.Create(zip))
        using (var body = await Http.GetStreamAsync(asset.GetProperty("browser_download_url").GetString()))
            await body.CopyToAsync(file);
        using (var file = File.OpenRead(zip))
            if ("sha256:" + Convert.ToHexStringLower(await SHA256.HashDataAsync(file)) != asset.GetProperty("digest").GetString())
                throw new InvalidDataException(L.T("O arquivo baixado não confere com o publicado.", "The downloaded file does not match the published one."));
        await Task.Run(() => ZipFile.ExtractToDirectory(zip, _new));
        File.Delete(zip);
        if (!File.Exists(Path.Combine(_new, "dist", "SenpaiCast.exe"))) throw new InvalidDataException(L.T("O pacote da atualização está incompleto.", "The update package is incomplete."));
        File.WriteAllText(_mark, latest.ToString());
        return latest;
    }

    // Quem chama precisa encerrar o app em seguida.
    public void StartInstall(bool reopen)
    {
        File.Delete(_mark); // se a troca falhar, a próxima abertura não tenta de novo sem parar
        var psi = new ProcessStartInfo(Path.Combine(_new, "dist", "SenpaiCast.exe")) { WorkingDirectory = _root };
        foreach (var a in new[] { "--install-update", _root, Environment.ProcessId.ToString(), reopen ? "1" : "0" }) psi.ArgumentList.Add(a);
        Process.Start(psi);
    }

    // Roda no executável novo, dentro de .update/.
    public static void Install(string root, int pid, bool reopen)
    {
        try { using var app = Process.GetProcessById(pid); if (!app.WaitForExit(60_000)) return; }
        catch (ArgumentException) { } // já fechou
        try { Replace(Path.Combine(root, ".update", "novo"), root, Path.Combine(root, ".update", "antigo")); }
        catch (Exception e)
        {
            var log = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SenpaiCast", "app.log");
            try { File.AppendAllText(log, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Atualização desfeita: {e.Message}{Environment.NewLine}"); } catch { }
        }
        if (reopen) Process.Start(new ProcessStartInfo(Path.Combine(root, "dist", "SenpaiCast.exe")) { WorkingDirectory = Path.Combine(root, "dist") });
    }

    // Troca só o que vem no pacote (senha, histórico, cache e tools/ não vêm). Falhou, volta tudo.
    public static void Replace(string from, string root, string backup)
    {
        if (Directory.Exists(backup)) Directory.Delete(backup, true);
        Directory.CreateDirectory(backup);
        var done = new Stack<string>();
        try
        {
            // dist primeiro: se algo ainda a estiver usando, para antes de mexer no resto.
            foreach (var name in Directory.GetFileSystemEntries(from).Select(p => Path.GetFileName(p)).OrderBy(n => n != "dist"))
            {
                var target = Path.Combine(root, name);
                if (name == "config.yaml" && File.Exists(target)) continue; // pode ter ajustes de quem usa
                if (Path.Exists(target)) Move(target, Path.Combine(backup, name));
                done.Push(name);
                Copy(Path.Combine(from, name), target);
            }
        }
        catch
        {
            foreach (var name in done)
            {
                var target = Path.Combine(root, name);
                if (Directory.Exists(target)) Directory.Delete(target, true); else File.Delete(target);
                if (Path.Exists(Path.Combine(backup, name))) Move(Path.Combine(backup, name), target);
            }
            throw;
        }
    }

    // Antivírus e WebView2 seguram arquivos por alguns instantes depois que o app fecha.
    static void Move(string from, string to)
    {
        for (int i = 0; ; i++)
            try { Directory.Move(from, to); return; }
            catch (Exception e) when (i < 10 && e is (IOException or UnauthorizedAccessException)) { Thread.Sleep(500); }
    }

    static void Copy(string from, string to)
    {
        if (File.Exists(from)) { File.Copy(from, to); return; }
        Directory.CreateDirectory(to);
        foreach (var e in Directory.GetFileSystemEntries(from)) Copy(e, Path.Combine(to, Path.GetFileName(e)));
    }
}
