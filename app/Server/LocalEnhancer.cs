using System.Diagnostics;
using System.Text.RegularExpressions;

namespace SenpaiCast.Server;

sealed class LocalJob
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string OutPath { get; set; } = "";
    public bool Fast { get; set; }
    public int TargetH { get; set; } = 1080;
    public string Phase { get; set; } = "queued";
    public int Progress { get; set; }
    public string? Mode { get; set; }
    public string? Error { get; set; }
    public Action? Kill { get; set; }
    public long StartedAt { get; set; }
    public string Engine { get; set; } = "anime4k";
}

// Porte do LocalEnhancer: navega pastas do PC e melhora um vídeo baixado com
// Anime4K (multipasse até o alvo), salvando MP4 em <pasta>\melhorados. 1 job por vez.
sealed class LocalEnhancer
{
    static readonly Regex VideoExt = new(@"\.(mp4|m4v|mkv|webm|mov|avi|ts|m2ts|flv|wmv)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly HashSet<string> SysDirs = new(StringComparer.OrdinalIgnoreCase) { "system volume information", "recovery", "config.msi", "msocache", "perflogs", "$windows.~bt", "$windows.~ws", "documents and settings" };
    readonly Enhancer _enh;
    readonly string _outDirName;
    public List<LocalJob> Jobs { get; } = new(); // telas e ffmpeg chegam por threads diferentes: só mexer com lock (Jobs)
    LocalJob? _running;

    public LocalEnhancer(Enhancer enh, string outDirName = "melhorados") { _enh = enh; _outDirName = outDirName; }

    public object Shortcuts()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var defs = new (string name, string icon, string[] paths)[]
        {
            ("Downloads", "📥", new[] { Path.Combine(home, "Downloads") }),
            ("Vídeos", "🎬", new[] { Path.Combine(home, "Videos") }),
            ("Documentos", "📄", new[] { Path.Combine(home, "Documents") }),
            ("Área de Trabalho", "🖥️", new[] { Path.Combine(home, "Desktop"), Path.Combine(home, "OneDrive", "Desktop"), Path.Combine(home, "OneDrive", "Área de Trabalho") }),
        };
        return defs.Select(d => new { name = d.name, icon = d.icon, path = d.paths.FirstOrDefault(Directory.Exists) }).Where(s => s.path != null).ToList();
    }

    static bool Hidden(string n) => n.StartsWith('$') || n.StartsWith('.') || SysDirs.Contains(n);

    public object List(string? dir)
    {
        var shortcuts = Shortcuts();
        if (string.IsNullOrEmpty(dir))
        {
            var drives = new List<string>();
            for (char c = 'C'; c <= 'Z'; c++) { var d = $"{c}:\\"; if (Directory.Exists(d)) drives.Add(d); }
            return new { path = (string?)null, name = (string?)null, parent = (string?)null, drives, shortcuts, dirs = Array.Empty<object>(), files = Array.Empty<object>() };
        }
        var resolved = Path.GetFullPath(dir);
        if (!Directory.Exists(resolved)) throw new Exception("Pasta não encontrada.");
        var entries = new DirectoryInfo(resolved).GetFileSystemInfos();
        var dirs = entries.OfType<DirectoryInfo>().Where(e => !Hidden(e.Name)).OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(e => new { name = e.Name, path = e.FullName }).ToList();
        var files = entries.OfType<FileInfo>().Where(e => VideoExt.IsMatch(e.Name)).OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(e => new { name = e.Name, path = e.FullName, size = e.Length }).ToList();
        var up = Path.GetDirectoryName(resolved);
        return new { path = resolved, name = Path.GetFileName(resolved).Length > 0 ? Path.GetFileName(resolved) : resolved, parent = up == resolved ? null : up, drives = Array.Empty<string>(), shortcuts, dirs, files };
    }

    static string Video(string filePath)
    {
        if (!VideoExt.IsMatch(filePath)) throw new Exception("Escolha um arquivo de vídeo.");
        var resolved = Path.GetFullPath(filePath);
        return File.Exists(resolved) ? resolved : throw new Exception("Arquivo não encontrado.");
    }

    // O vídeo do PC que veio no lugar de um link; null se não for um caminho do Windows.
    public static string? FromPath(string? value) => value != null && Path.IsPathFullyQualified(value) ? Video(value) : null;

    public string Add(string filePath, bool fast, int quality, string engine = "anime4k")
    {
        var resolved = Video(filePath);
        var targetH = quality is 1080 or 1440 or 2160 ? quality : 1080;
        // ep.mkv e ep.mp4 na mesma pasta: o nome completo evita que uma cópia apague a outra.
        var dir = Path.GetDirectoryName(resolved)!; var stem = Path.GetFileNameWithoutExtension(resolved);
        var twin = Directory.EnumerateFiles(dir).Any(f => VideoExt.IsMatch(f) && Path.GetFileNameWithoutExtension(f).Equals(stem, StringComparison.OrdinalIgnoreCase) && !f.Equals(resolved, StringComparison.OrdinalIgnoreCase));
        var outPath = Path.Combine(dir, _outDirName, (twin ? Path.GetFileName(resolved) : stem) + ".mp4");
        var job = new LocalJob { Id = Guid.NewGuid().ToString("N")[..12], Name = Path.GetFileName(resolved), Path = resolved, OutPath = outPath, Fast = fast, TargetH = targetH, Engine = engine };
        lock (Jobs) Jobs.Add(job);
        Pump();
        return job.Id;
    }

    public bool Cancel(string id)
    {
        lock (Jobs)
        {
            var job = Jobs.FirstOrDefault(j => j.Id == id);
            if (job == null) return false;
            if (job.Phase == "queued") { Jobs.Remove(job); return true; }
            if (job.Phase == "transcoding") { job.Phase = "cancelled"; try { job.Kill?.Invoke(); } catch { } }
            return true;
        }
    }

    public void ClearDone() { lock (Jobs) Jobs.RemoveAll(j => j.Phase != "queued" && j.Phase != "transcoding"); }

    void Pump()
    {
        lock (Jobs)
        {
            if (_running != null) return;
            var job = Jobs.FirstOrDefault(j => j.Phase == "queued");
            if (job == null) return;
            _running = job;
            job.Phase = "transcoding"; // já aqui, para um Cancelar agora não o deixar voltar
            job.StartedAt = Environment.TickCount64;
            _ = Task.Run(() => Run(job)).ContinueWith(_ => { lock (Jobs) { _running = null; Trim(); } Pump(); });
        }
    }

    void Trim()
    {
        var done = Jobs.Where(j => j.Phase != "queued" && j.Phase != "transcoding").ToList();
        if (done.Count <= 10) return;
        var drop = done.Take(done.Count - 10).ToHashSet();
        Jobs.RemoveAll(j => drop.Contains(j));
    }

    async Task Run(LocalJob job)
    {
        // Grava ao lado e só troca no fim: falhar ou cancelar não toca na cópia que já existia.
        var partial = Path.ChangeExtension(job.OutPath, ".parcial.mp4");
        void Check() { if (job.Phase == "cancelled") throw new Exception("Cancelado."); }
        string? work = null;
        try
        {
            var info = await _enh.Probe(job.Path, null, false);
            job.Mode = _enh.Label(info.Lines, job.Fast, job.TargetH, job.Engine);
            work = Path.Combine(Path.GetTempPath(), "senpaicast-local-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            var burn = "";
            if (info.Subtitle != null && await _enh.ExtractSubtitles(job.Path, null, false, work, info.Subtitle.Value)) burn = ",subtitles=subs.ass:fontsdir=.";
            Check();
            Directory.CreateDirectory(Path.GetDirectoryName(job.OutPath)!);
            await _enh.Encode(new(job.Path, work, info, ["-movflags", "+faststart", "-f", "mp4", "-y", partial])
            {
                Burn = burn, Fast = job.Fast, TargetH = job.TargetH, Engine = job.Engine,
                OnKill = kill => { job.Kill = kill; if (job.Phase == "cancelled") kill(); },
                OnProgress = secs => { if (info.Duration != null) job.Progress = Math.Min(99, (int)Math.Round(secs / info.Duration.Value * 100)); },
            });
            Check();
            File.Move(partial, job.OutPath, true);
            job.Phase = "ready"; job.Progress = 100;
        }
        catch (Exception e)
        {
            if (job.Phase != "cancelled") { job.Phase = "failed"; job.Error = e.Message; }
            try { File.Delete(partial); } catch { }
        }
        finally
        {
            job.Kill = null;
            if (work != null) { try { Directory.Delete(work, true); } catch { } }
        }
    }

    public object Status() { lock (Jobs) return Jobs.Select(j => new { id = j.Id, name = j.Name, path = j.Path, outPath = j.OutPath, fast = j.Fast, phase = j.Phase, progress = j.Progress, eta = j.Phase == "transcoding" ? Enhancer.EtaOf(j.Progress, j.StartedAt) : null, mode = j.Mode, error = j.Error }).ToList(); }
}