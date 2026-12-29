using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace SenpaiCast.Server;

// Um pedido de melhoria: o que ler, onde trabalhar e como o ffmpeg deve gravar (Out).
sealed record EncodeJob(string Input, string Work, SourceInfo Info, string[] Out)
{
    public List<string> Options { get; init; } = [];
    public string Burn { get; init; } = "";
    public bool Fast { get; init; }
    public int TargetH { get; init; } = 1080;
    public string? Engine { get; init; }
    public required Action<Action> OnKill { get; init; } // recebe como interromper
    public required Action<double> OnProgress { get; init; } // segundos já gravados
}

// Porte do encode() do server.mjs: Anime4K dentro do ffmpeg ou Real-ESRGAN em lotes de imagens.
sealed partial class Enhancer
{
    const string EsrganUrl = "https://github.com/xinntao/Real-ESRGAN/releases/download/v0.2.5.0/realesrgan-ncnn-vulkan-20220424-windows.zip";
    const string EsrganSha = "ABC02804E17982A3BE33675E4D471E91EA374E65B70167ABC09E31ACB412802D";
    const int EsrganFrames = 240; // por vez: o programa demora 1 s para abrir, e as imagens ocupam disco
    Task<string>? _esrgan;

    static Process Run(string exe, IEnumerable<string> args, string? cwd, bool stdin = false)
    {
        var psi = new ProcessStartInfo { FileName = exe, WorkingDirectory = cwd ?? "", UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = stdin };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return Process.Start(psi)!;
    }

    static Exception Bad(string err) => new($"Não consegui melhorar a imagem. {Tail(err)}".Trim());

    // Baixa o programa oficial na primeira vez que alguém escolhe o Real-ESRGAN.
    Task<string> EsrganExe()
    {
        var dir = Path.Combine(_root, "tools", "realesrgan"); var exe = Path.Combine(dir, "realesrgan-ncnn-vulkan.exe");
        lock (Shaders) return File.Exists(exe) ? Task.FromResult(exe) : _esrgan is { IsCompleted: false } ? _esrgan : _esrgan = Task.Run(Download);
        async Task<string> Download()
        {
            var tmp = dir + ".novo";
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
                var zip = await http.GetByteArrayAsync(EsrganUrl);
                if (Convert.ToHexString(SHA256.HashData(zip)) != EsrganSha) throw new InvalidDataException();
                if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
                using (var z = new ZipArchive(new MemoryStream(zip))) z.ExtractToDirectory(tmp);
                Directory.Move(tmp, dir);
                return exe;
            }
            catch { throw new Exception("Não consegui baixar o Real-ESRGAN. Veja a internet e tente de novo, ou use o Anime4K."); }
        }
    }

    public async Task Encode(EncodeJob job)
    {
        string[] start = ["-hide_banner", "-loglevel", "error", "-nostats"];
        string[] tail = [.. await Encoder(), "-c:a", "aac", "-b:a", "192k", "-ac", "2", .. job.Out];
        if (job.Engine == "esrgan") { await EncodeEsrgan(job, start, tail); return; }

        var (vf, _, shaders, _) = LocalUpscale(job.Info.Height, job.Fast, job.TargetH);
        string[] gpu = ["-init_hw_device", "vulkan=vk", "-filter_hw_device", "vk"];
        // Sem melhoria: só grava a legenda na imagem, que a TV não mostra sozinha.
        if (job.Engine == "none") (vf, shaders, gpu) = ($"scale=w='min(iw,{(int)Math.Round(job.TargetH * 16.0 / 9)})':h='min(ih,{job.TargetH})':force_original_aspect_ratio=decrease:force_divisible_by=2,format=yuv420p", new(), []);
        foreach (var kv in shaders) File.WriteAllText(Path.Combine(job.Work, kv.Key), kv.Value);
        using var p = Run(Ffmpeg, [.. start, "-nostdin", .. job.Options, "-i", job.Input, .. gpu,
            "-vf", vf + job.Burn, "-map", "0:v:0", "-map", "0:a:0?", .. tail, "-progress", "pipe:1"], job.Work);
        job.OnKill(() => p.Kill(true));
        var err = p.StandardError.ReadToEndAsync();
        while (await p.StandardOutput.ReadLineAsync() is { } line)
            if (Regex.Match(line, @"^out_time_us=(\d+)") is { Success: true } m) job.OnProgress(long.Parse(m.Groups[1].Value) / 1e6);
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) throw Bad(await err);
    }

    // O ffmpeg solta as imagens, o programa melhora um lote por vez e outro ffmpeg grava.
    async Task EncodeEsrgan(EncodeJob job, string[] start, string[] tail)
    {
        var exe = await EsrganExe();
        var fps = job.Info.Fps.Split('/').Select(double.Parse).ToArray();
        var scale = Math.Clamp((int)Math.Ceiling(job.TargetH / (job.Info.Height ?? 720)), 2, 4);
        var procs = new List<Process>(); var killed = false;
        Process Track(Process p) { lock (procs) { procs.Add(p); if (killed) try { p.Kill(true); } catch { } } return p; }
        void Kill() { lock (procs) { killed = true; foreach (var p in procs) try { p.Kill(true); } catch { } } }
        job.OnKill(Kill);
        string src = Path.Combine(job.Work, "antes"), dst = Path.Combine(job.Work, "depois");
        try
        {
            var dec = Track(Run(Ffmpeg, [.. start, "-nostdin", "-i", job.Input, "-map", "0:v:0", "-r", job.Info.Fps, "-fps_mode", "cfr", "-pix_fmt", "yuvj420p", "-c:v", "mjpeg", "-q:v", "2", "-f", "image2pipe", "pipe:1"], null));
            var decErr = dec.StandardError.ReadToEndAsync();
            var enc = Track(Run(Ffmpeg, [.. start, "-f", "image2pipe", "-c:v", "mjpeg", "-framerate", job.Info.Fps, "-i", "pipe:0", "-i", job.Input,
                "-vf", $"scale=w='min(iw,{(int)Math.Round(job.TargetH * 16.0 / 9)})':h='min(ih,{job.TargetH})':force_original_aspect_ratio=decrease:force_divisible_by=2:flags=lanczos:in_range=full:out_range=tv,format=yuv420p,setparams=colorspace={job.Info.Matrix}{job.Burn}",
                "-map", "0:v:0", "-map", "1:a:0?", .. tail], job.Work, stdin: true));
            var encErr = enc.StandardError.ReadToEndAsync();
            var batch = new List<byte[]>(); var frames = 0; string[] tile = ["-t", "1000"];
            async Task Flush()
            {
                if (batch.Count == 0) return;
                while (true)
                {
                    foreach (var x in new[] { src, dst }) { await DeleteDir(x); Directory.CreateDirectory(x); }
                    for (var i = 0; i < batch.Count; i++) await File.WriteAllBytesAsync(Path.Combine(src, $"{i:D4}.jpg"), batch[i]);
                    var p = Track(Run(exe, ["-i", src, "-o", dst, "-n", "realesr-animevideov3", "-s", $"{scale}", "-f", "jpg", "-j", "2:2:4", .. tile], null));
                    _ = p.StandardOutput.ReadToEndAsync();
                    var err = await p.StandardError.ReadToEndAsync();
                    await p.WaitForExitAsync();
                    lock (procs) procs.Remove(p);
                    if (killed) throw new OperationCanceledException("Cancelado.");
                    if (p.ExitCode == 0 && Directory.GetFiles(dst).Length == batch.Count && !err.Contains("failed", StringComparison.OrdinalIgnoreCase)) break;
                    if (tile.Length == 0) throw Bad(err);
                    tile = []; // faltou memória na placa: deixa o programa escolher blocos menores
                }
                try { foreach (var f in Directory.GetFiles(dst).Order(StringComparer.Ordinal)) await enc.StandardInput.BaseStream.WriteAsync(await File.ReadAllBytesAsync(f)); }
                catch (IOException) { throw Bad(await encErr); }
                job.OnProgress((frames += batch.Count) / (fps[0] / fps[1]));
                batch.Clear();
            }
            await foreach (var img in Jpegs(dec.StandardOutput.BaseStream)) { batch.Add(img); if (batch.Count == EsrganFrames) await Flush(); }
            await dec.WaitForExitAsync();
            if (dec.ExitCode != 0 || frames == 0 && batch.Count == 0) throw Bad(await decErr);
            await Flush();
            enc.StandardInput.Close();
            await enc.WaitForExitAsync();
            if (killed || enc.ExitCode != 0) throw Bad(await encErr);
        }
        finally
        {
            Kill();
            foreach (var x in new[] { src, dst }) try { await DeleteDir(x); } catch { }
        }
    }

    // Separa as imagens JPEG que o ffmpeg manda coladas uma na outra.
    public static async IAsyncEnumerable<byte[]> Jpegs(Stream stream)
    {
        var buf = new byte[1 << 20]; int size = 0, n;
        while ((n = await stream.ReadAsync(buf.AsMemory(size))) > 0)
        {
            size += n;
            int start = 0, i;
            while ((i = buf.AsSpan(start, size - start).IndexOf<byte>([0xFF, 0xD9, 0xFF, 0xD8])) >= 0) { yield return buf[start..(start + i + 2)]; start += i + 2; }
            size -= start;
            buf.AsSpan(start, size).CopyTo(buf);
            if (size == buf.Length) Array.Resize(ref buf, size * 2);
        }
        if (size > 0) yield return buf[..size];
    }
}
