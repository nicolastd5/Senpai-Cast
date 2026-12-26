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
    public Process? Proc { get; set; }
}

// Porte do LocalEnhancer: navega pastas do PC e melhora um vídeo baixado com
// Anime4K (multipasse até o alvo), salvando MP4 em <pasta>\melhorados. 1 job por vez.
sealed class LocalEnhancer
{
    static readonly Regex VideoExt = new(@"\.(mp4|m4v|mkv|webm|mov|avi|ts|m2ts|flv|wmv)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly HashSet<string> SysDirs = new(StringComparer.OrdinalIgnoreCase) { "system volume information", "recovery", "config.msi", "msocache", "perflogs", "$windows.~bt", "$windows.~ws", "documents and settings" };
    readonly Enhancer _enh;
    readonly string _outDirName;
    public List<LocalJob> Jobs { get; } = new();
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

    public string Add(string filePath, bool fast, int quality)
    {
        if (!VideoExt.IsMatch(filePath)) throw new Exception("Escolha um arquivo de vídeo.");
        var resolved = Path.GetFullPath(filePath);
        if (!File.Exists(resolved)) throw new Exception("Arquivo não encontrado.");
        var targetH = quality is 1080 or 1440 or 2160 ? quality : 1080;
        var outPath = Path.Combine(Path.GetDirectoryName(resolved)!, _outDirName, Path.GetFileNameWithoutExtension(resolved) + ".mp4");
        var job = new LocalJob { Id = Guid.NewGuid().ToString("N")[..12], Name = Path.GetFileName(resolved), Path = resolved, OutPath = outPath, Fast = fast, TargetH = targetH };
        Jobs.Add(job);
        Pump();
        return job.Id;
    }

    public bool Cancel(string id)
    {
        var job = Jobs.FirstOrDefault(j => j.Id == id);
        if (job == null) return false;
        if (job.Phase == "queued") { Jobs.Remove(job); return true; }
        if (job.Phase == "transcoding") { job.Phase = "cancelled"; try { job.Proc?.Kill(true); } catch { } }
        return true;
    }

    public void ClearDone() => Jobs.RemoveAll(j => j.Phase != "queued" && j.Phase != "transcoding");

    void Pump()
    {
        if (_running != null) return;
        var job = Jobs.FirstOrDefault(j => j.Phase == "queued");
        if (job == null) return;
        _running = job;
        _ = Run(job).ContinueWith(_ => { _running = null; Trim(); Pump(); });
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
            job.Phase = "transcoding";
            var (duration, height, subtitle) = await _enh.Probe(job.Path, null, false);
            var (vf, _, shaders, mode) = _enh.LocalUpscale(height, job.Fast, job.TargetH);
            job.Mode = mode;
            work = Path.Combine(Path.GetTempPath(), "senpaicast-local-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            foreach (var kv in shaders) File.WriteAllText(Path.Combine(work, kv.Key), kv.Value);
            var burn = "";
            if (subtitle != null && await _enh.ExtractSubtitles(job.Path, null, false, work, subtitle.Value)) burn = ",subtitles=subs.ass:fontsdir=.";
            var encoder = await _enh.Encoder();
            Check();
            Directory.CreateDirectory(Path.GetDirectoryName(job.OutPath)!);
            var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-nostats", "-i", job.Path, "-init_hw_device", "vulkan=vk", "-filter_hw_device", "vk", "-vf", vf + burn, "-map", "0:v:0", "-map", "0:a:0?" };
            args.AddRange(encoder);
            args.AddRange(new[] { "-c:a", "aac", "-b:a", "192k", "-ac", "2", "-movflags", "+faststart", "-f", "mp4", "-y", partial, "-progress", "pipe:1" });
            var psi = new ProcessStartInfo { FileName = _enh.Ffmpeg, WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi)!;
            job.Proc = proc;
            if (job.Phase == "cancelled") proc.Kill(true); // cancelado enquanto o processo abria
            var errTail = new System.Text.StringBuilder();
            proc.ErrorDataReceived += (_, e) => { if (e.Data != null) { errTail.Append(e.Data); if (errTail.Length > 4000) errTail.Remove(0, errTail.Length - 4000); } };
            proc.BeginErrorReadLine();
            proc.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                var m = Regex.Match(e.Data, @"^out_time_us=(\d+)");
                if (m.Success && duration != null) job.Progress = Math.Min(99, (int)Math.Round(long.Parse(m.Groups[1].Value) / 1e6 / duration.Value * 100));
            };
            proc.BeginOutputReadLine();
            await proc.WaitForExitAsync();
            if (proc.ExitCode != 0 || !File.Exists(partial)) { var t = errTail.ToString(); throw new Exception($"Não consegui melhorar a imagem. {(t.Length > 300 ? t[^300..] : t)}"); }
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
            job.Proc = null;
            if (work != null) { try { Directory.Delete(work, true); } catch { } }
        }
    }

    public object Status() => Jobs.Select(j => new { id = j.Id, name = j.Name, path = j.Path, outPath = j.OutPath, fast = j.Fast, phase = j.Phase, progress = j.Progress, mode = j.Mode, error = j.Error }).ToList();
}