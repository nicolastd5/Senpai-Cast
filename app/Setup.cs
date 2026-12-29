using System.Diagnostics;
using System.IO.Compression;

namespace SenpaiCast;

// Verifica e instala (portátil, em tools/) o que o Senpai Cast precisa pra rodar:
// Node.js (servidor), ffmpeg com Vulkan/libplacebo (Anime4K) e Castor (npm).
// Nada é instalado no sistema — tudo fica dentro da pasta do projeto.
sealed class Setup
{
    public string Root { get; }
    public string ToolsDir => Path.Combine(Root, "tools");
    public string NodeDir => Path.Combine(ToolsDir, "node");
    public string FfmpegDir => Path.Combine(ToolsDir, "ffmpeg");
    public string NodeExe => Path.Combine(NodeDir, "node.exe");
    public string NpmCmd => Path.Combine(NodeDir, "npm.cmd");
    public string FfmpegExe => Path.Combine(FfmpegDir, "ffmpeg.exe");
    public string CastorExe => Path.Combine(Root, "node_modules", "@castor-dev", "cli-win32-x64", "castor.exe");

    const string NodeUrl = "https://nodejs.org/dist/v22.14.0/node-v22.14.0-win-x64.zip";
    const string FfmpegUrl = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip";
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(15) };

    public Setup(string root) { Root = root; }

    public bool HasNode => File.Exists(NodeExe) || Which("node.exe") != null;
    public bool HasFfmpeg => File.Exists(FfmpegExe) || Which("ffmpeg.exe") != null;
    public bool HasCastor => File.Exists(CastorExe);
    public bool HasGit => Which("git.exe") != null;
    public bool Ready => HasNode && HasFfmpeg && HasCastor;

    static string? Which(string exe)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(';'))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            try { var f = Path.Combine(dir.Trim(), exe); if (File.Exists(f)) return f; } catch { }
        }
        return null;
    }

    public async Task InstallAsync(IProgress<string> log, CancellationToken ct = default)
    {
        Directory.CreateDirectory(ToolsDir);
        if (!HasNode) { log.Report(L.T("Baixando Node.js portátil (~30 MB)…", "Downloading portable Node.js (~30 MB)…")); await InstallNode(ct); log.Report(L.T("✔ Node.js pronto em tools/node.", "✔ Node.js ready in tools/node.")); }
        else log.Report(L.T("✔ Node.js já disponível.", "✔ Node.js already available."));
        if (!HasFfmpeg) { log.Report(L.T("Baixando ffmpeg com Vulkan/libplacebo (~200 MB)…", "Downloading ffmpeg with Vulkan/libplacebo (~200 MB)…")); await InstallFfmpeg(ct); log.Report(L.T("✔ ffmpeg pronto em tools/ffmpeg.", "✔ ffmpeg ready in tools/ffmpeg.")); }
        else log.Report(L.T("✔ ffmpeg já disponível.", "✔ ffmpeg already available."));
        if (!HasCastor) { log.Report(L.T("Instalando o Castor (npm install)…", "Installing Castor (npm install)…")); await NpmInstall(ct, log); log.Report(L.T("✔ Castor pronto.", "✔ Castor ready.")); }
        else log.Report(L.T("✔ Castor já instalado.", "✔ Castor already installed."));
    }

    async Task Download(string url, string dest, CancellationToken ct)
    {
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var fs = File.Create(dest);
        var buf = new byte[1 << 16];
        int n;
        while ((n = await src.ReadAsync(buf, ct)) > 0) await fs.WriteAsync(buf.AsMemory(0, n), ct);
    }

    // Ao lado do destino: mover uma pasta de um disco para outro não funciona no Windows.
    string TempDir() => Path.Combine(ToolsDir, "tmp-" + Guid.NewGuid().ToString("N"));

    async Task InstallNode(CancellationToken ct)
    {
        var zip = Path.Combine(Path.GetTempPath(), "senpaicast-node.zip");
        await Download(NodeUrl, zip, ct);
        var tmp = TempDir();
        ZipFile.ExtractToDirectory(zip, tmp);
        var inner = Directory.GetDirectories(tmp)[0];
        if (Directory.Exists(NodeDir)) Directory.Delete(NodeDir, true);
        Directory.Move(inner, NodeDir);
        try { Directory.Delete(tmp, true); File.Delete(zip); } catch { }
    }

    async Task InstallFfmpeg(CancellationToken ct)
    {
        var zip = Path.Combine(Path.GetTempPath(), "senpaicast-ffmpeg.zip");
        await Download(FfmpegUrl, zip, ct);
        var tmp = TempDir();
        ZipFile.ExtractToDirectory(zip, tmp);
        var bin = Path.Combine(Directory.GetDirectories(tmp)[0], "bin");
        Directory.CreateDirectory(FfmpegDir);
        File.Copy(Path.Combine(bin, "ffmpeg.exe"), FfmpegExe, true);
        File.Copy(Path.Combine(bin, "ffprobe.exe"), Path.Combine(FfmpegDir, "ffprobe.exe"), true);
        try { Directory.Delete(tmp, true); File.Delete(zip); } catch { }
    }

    public async Task NpmInstall(CancellationToken ct, IProgress<string> log)
    {
        // Caminho completo: chamado só pelo nome, o npm.cmd procura a si mesmo na pasta do app.
        var npm = File.Exists(NpmCmd) ? NpmCmd : Which("npm.cmd") ?? throw new Exception(L.T("Não encontrei o npm. Reinstale o Node.js e tente de novo.", "Could not find npm. Reinstall Node.js and try again."));
        var psi = new ProcessStartInfo
        {
            FileName = npm, Arguments = "install", WorkingDirectory = Root,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        psi.EnvironmentVariables["PATH"] = NodeDir + ";" + FfmpegDir + ";" + Environment.GetEnvironmentVariable("PATH");
        using var p = Process.Start(psi) ?? throw new Exception(L.T("Não consegui iniciar o npm.", "Could not start npm."));
        p.OutputDataReceived += (_, e) => { if (e.Data != null) log.Report(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) log.Report(e.Data); };
        p.BeginOutputReadLine(); p.BeginErrorReadLine();
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0) throw new Exception(L.T($"npm install falhou (código {p.ExitCode}).", $"npm install failed (code {p.ExitCode})."));
    }
}