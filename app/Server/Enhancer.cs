using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SenpaiCast.Server;

sealed class Session
{
    public string Id { get; set; } = "";
    public string Dir { get; set; } = "";
    public string SourceUrl { get; set; } = "";
    public string Mode { get; set; } = "";
    public string Phase { get; set; } = "transcoding";
    public int Progress { get; set; }
    public double? Duration { get; set; }
    public bool Queued { get; set; }
    public bool Cached { get; set; }
    public long StartedAt { get; } = Environment.TickCount64;
    public int Made; // pedaços já prontos
    public volatile bool Live; // alguém recebeu a lista antes do fim
    public volatile bool Stopped;
    public Action? Kill;
    public double? Eta => Enhancer.EtaOf(Progress, StartedAt);
}

// O que a fonte tem. Matrix é a etiqueta de cor, que o JPEG do Real-ESRGAN perde pelo caminho.
sealed record SourceInfo(double? Duration, double? Height, int? Subtitle, string Fps, string Matrix, double Width = 0)
{
    // 1920x800, de cinema, também é 1080p.
    public double? Lines => Height is { } h ? Math.Max(h, Math.Round(Width * 9 / 16)) : null;
}

sealed record PrepareResult(string Id, Session Session, Task<DoneResult> Started, Task<DoneResult> Done);
sealed record DoneResult(string Id, string Url, double? Duration, string Mode);

// Porte do Enhancer: transcodifica com Anime4K (Vulkan/libplacebo) em HLS
// VOD completo antes de castar. Probe/legendas/cache/eviction iguais ao server.mjs.
sealed partial class Enhancer
{
    // Gravação em H.264 da mais rápida para a que roda em qualquer PC: NVIDIA, AMD, processador.
    static readonly string[][] Encoders =
    {
        new[] { "-c:v", "h264_nvenc", "-preset", "p4", "-cq", "23", "-profile:v", "high", "-forced-idr", "1" },
        new[] { "-c:v", "h264_amf", "-usage", "transcoding", "-quality", "balanced", "-rc", "cqp", "-qp_i", "21", "-qp_p", "23", "-qp_b", "25", "-profile:v", "high", "-forced_idr", "1" },
        new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", "21", "-profile:v", "high", "-forced-idr", "1" },
    };
    Task<string[]>? _encoder;
    readonly string _root;
    public int Port { get; }
    public string Ffmpeg { get; }
    public string Ffprobe { get; }
    public string CacheDir { get; }
    public Dictionary<string, string> Shaders { get; } = new();
    public ConcurrentDictionary<string, Session> Sessions { get; } = new();
    public string? Current { get; private set; }

    public Enhancer(string root, int port = 8090, string? ffmpeg = null, string? ffprobe = null, string? cacheDir = null)
    {
        _root = root;
        Port = port;
        Ffmpeg = ffmpeg ?? ToolBin(root, "ffmpeg");
        Ffprobe = ffprobe ?? ToolBin(root, "ffprobe");
        CacheDir = cacheDir ?? Path.Combine(root, ".cache");
        string Read(string f) => File.ReadAllText(Path.Combine(root, "anime4k", f));
        Shaders["clamp"] = Read("Anime4K_Clamp_Highlights.glsl");
        Shaders["upscale"] = Read("Anime4K_Upscale_CNN_x2_M.glsl");
        Shaders["restoreA"] = Read("Anime4K_Restore_CNN_M.glsl");
        Shaders["restoreB"] = Read("Anime4K_Restore_CNN_Soft_M.glsl");
        Shaders["denoiseC"] = Read("Anime4K_Upscale_Denoise_CNN_x2_M.glsl");
        Shaders["denoiseS"] = Read("Anime4K_Upscale_Denoise_CNN_x2_S.glsl");
    }

    public static string ToolBin(string root, string exe)
    {
        var local = Path.Combine(root, "tools", "ffmpeg", exe + ".exe");
        return File.Exists(local) ? local : exe;
    }

    // Testa uma vez por execução; o processador é o último e dispensa teste.
    public Task<string[]> Encoder() => _encoder ??= PickEncoder();
    async Task<string[]> PickEncoder()
    {
        var gpu = GpuName();
        var pick = Encoders[^1];
        // Grava meio segundo de teste: o ffmpeg lista os encoders mesmo sem a placa.
        foreach (var e in Encoders[..^1])
        {
            var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-f", "lavfi", "-i", "color=s=1280x720:r=24:d=0.5", "-pix_fmt", "yuv420p" };
            args.AddRange(e);
            args.AddRange(new[] { "-f", "null", "-" });
            try { if ((await RunCapture(Ffmpeg, args, timeoutMs: 15_000)).code == 0) { pick = e; break; } } catch { }
        }
        Hardware = new { gpu = await gpu, encoder = pick[1] };
        return pick;
    }

    public object? Hardware { get; private set; } // só se sabe depois da primeira melhoria

    // A placa em que o Vulkan roda os filtros; null se ele só achou o processador.
    async Task<string?> GpuName()
    {
        var log = "";
        try { log = (await RunCapture(Ffmpeg, new[] { "-hide_banner", "-v", "verbose", "-nostdin", "-init_hw_device", "vulkan=vk", "-f", "lavfi", "-i", "color=s=64x64:d=0.05", "-f", "null", "-" }, timeoutMs: 15_000)).stderr; } catch { }
        var m = System.Text.RegularExpressions.Regex.Match(log, @"Device \d+ selected: (.+) \((\w+)\) \(0x");
        return m.Groups[2].Value == "software" ? null : m.Success ? m.Groups[1].Value : "modelo não identificado";
    }

    public string Url(string id) => $"http://127.0.0.1:{Port}/hls/{id}/index.m3u8";
    public string ModeLabel(double? height, bool fast) => $"{(int)(height ?? 720)}p{(fast ? " · rápido" : "")}";

    public (string mode, string shader) ChainFor(double? height, bool fast)
    {
        var mode = ModeLabel(height, fast);
        var h = height ?? 720;
        if (fast) return (mode, string.Join("\n", Shaders["clamp"], Shaders["denoiseS"]));
        if (h >= 900) return (mode, string.Join("\n", Shaders["clamp"], Shaders["restoreA"], Shaders["upscale"]));
        if (h >= 600) return (mode, string.Join("\n", Shaders["clamp"], Shaders["restoreB"], Shaders["upscale"]));
        return (mode, string.Join("\n", Shaders["clamp"], Shaders["denoiseC"]));
    }

    public string Label(double? height, bool fast, int targetH = 1080, string? engine = null) =>
        engine == "none" ? $"{(int)(height ?? 720)}p → {Math.Min((int)(height ?? 720), targetH)}p · com legenda" :
        $"{(int)(height ?? 720)}p → {targetH}p{(engine == "esrgan" ? " · Real-ESRGAN" : fast ? " · rápido" : "")}";

    public (string vf, int passes, Dictionary<string, string> shaders, string mode) LocalUpscale(double? height, bool fast, int targetH)
    {
        var srcH = (int)(height ?? 720);
        var capW = (int)Math.Round(targetH * 16.0 / 9);
        var passes = Math.Min(3, Math.Max(1, (int)Math.Ceiling(Math.Log2((double)targetH / srcH))));
        var p1 = ChainFor(height, fast).shader;
        var up = string.Join("\n", Shaders["clamp"], Shaders["upscale"]);
        string Lp(string sh) => $"libplacebo=w='min(iw*2,{capW})':h='min(ih*2,{targetH})':force_original_aspect_ratio=decrease:custom_shader_path={sh}:format=yuv420p";
        var vf = "hwupload," + Lp("p1.glsl");
        for (int i = 1; i < passes; i++) vf += "," + Lp("up.glsl");
        vf += ",hwdownload,format=yuv420p";
        return (vf, passes, new() { ["p1.glsl"] = p1, ["up.glsl"] = up }, Label(height, fast, targetH));
    }

    public List<string> SourceOptions(string? referer, bool hls)
    {
        if (!hls) return new() { "-protocol_whitelist", "file,http,https,tcp,tls,crypto" };
        var opts = new List<string> { "-user_agent", Resolvers.BrowserUa };
        // CDNs de player (Akamai do TopAnimes) exigem Sec-Fetch-Dest + Sec-Fetch-Mode além do Referer.
        opts.AddRange(new[] { "-headers", $"Sec-Fetch-Dest: video\r\nSec-Fetch-Mode: no-cors\r\n{(referer != null ? $"Referer: {referer}\r\n" : "")}" });
        opts.AddRange(new[] { "-protocol_whitelist", "file,http,https,tcp,tls,crypto", "-reconnect", "1", "-reconnect_on_network_error", "1", "-reconnect_delay_max", "5",
            "-rw_timeout", "30000000", // site que para de mandar no meio não segura a fila para sempre
            "-f", "hls", "-allowed_extensions", "ALL", "-allowed_segment_extensions", "ALL", "-extension_picky", "0" });
        return opts;
    }

    static async Task<(int code, string stdout, string stderr)> RunCapture(string exe, IEnumerable<string> args, string? cwd = null, int timeoutMs = 0)
    {
        var psi = new ProcessStartInfo { FileName = exe, WorkingDirectory = cwd ?? "", UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        if (timeoutMs > 0)
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (-1, "", "timeout"); }
        }
        else await p.WaitForExitAsync();
        return (p.ExitCode, await so, await se);
    }

    // Desiste de site mudo: 20 s sem conectar ou 1 min quase sem receber nada.
    static readonly string[] Curl = ["-sL", "--fail", "--retry", "3", "--connect-timeout", "20", "--speed-limit", "1000", "--speed-time", "60"];

    public async Task<string?> DownloadSource(string url, string? referer)
    {
        var local = Path.Combine(Path.GetTempPath(), $"senpaicast-src-{Guid.NewGuid():N}.bin");
        var args = new List<string>(Curl) { "--retry-delay", "2", "-A", Resolvers.BrowserUa, "-H", "Sec-Fetch-Dest: video", "-H", "Sec-Fetch-Mode: no-cors" };
        if (referer != null) args.AddRange(new[] { "-e", referer });
        args.AddRange(new[] { "-o", local, url });
        var (code, _, _) = await RunCapture("curl", args);
        if (code != 0 || !File.Exists(local)) { try { File.Delete(local); } catch { } return null; }
        return local;
    }

    public async Task<string> BestVariant(string masterUrl, string? referer)
    {
        string text;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var req = new HttpRequestMessage(HttpMethod.Get, masterUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", Resolvers.BrowserUa);
            req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "video");
            req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "no-cors");
            if (referer != null) req.Headers.TryAddWithoutValidation("Referer", referer);
            using var http = new HttpClient();
            using var res = await http.SendAsync(req, cts.Token);
            text = await res.Content.ReadAsStringAsync(cts.Token);
        }
        catch { return masterUrl; }
        if (!text.Contains("#EXT-X-STREAM-INF")) return masterUrl;
        string? best = null; double bestScore = -1; double? score = null;
        foreach (var line in Regex.Split(text, @"\r?\n"))
        {
            if (line.StartsWith("#EXT-X-STREAM-INF"))
            {
                var res = Regex.Match(line, @"RESOLUTION=(\d+)x(\d+)");
                score = res.Success ? double.Parse(res.Groups[1].Value) * double.Parse(res.Groups[2].Value) : (double.TryParse(Regex.Match(line, @"BANDWIDTH=(\d+)").Groups[1].Value, out var b) ? b : 0);
            }
            else if (line.Trim().Length > 0 && !line.StartsWith('#') && score != null)
            {
                if (score > bestScore) { bestScore = score.Value; best = line.Trim(); }
                score = null;
            }
        }
        return best != null ? new Uri(new Uri(masterUrl), best).AbsoluteUri : masterUrl;
    }

    public async Task<SourceInfo> Probe(string sourceUrl, string? referer, bool hls)
    {
        var args = new List<string> { "-v", "error" };
        args.AddRange(SourceOptions(referer, hls));
        args.AddRange(new[] { "-show_entries", "stream=index,codec_type,codec_name,width,height,avg_frame_rate,r_frame_rate,color_space:stream_tags=language:format=duration", "-of", "json", sourceUrl });
        var (code, stdout, stderr) = await RunCapture(Ffprobe, args, timeoutMs: 20_000);
        if (code != 0) throw new Exception(stderr.Length > 0 ? stderr : "timeout");
        JsonDocument doc;
        try { doc = JsonDocument.Parse(stdout); } catch { doc = JsonDocument.Parse("{}"); }
        double? duration = null, height = null; double width = 0; int? subtitle = null; string? fps = null, matrix = null;
        if (doc.RootElement.TryGetProperty("format", out var fmt) && fmt.TryGetProperty("duration", out var d) && double.TryParse(d.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var dv) && dv > 0) duration = dv;
        var subs = new List<(int index, string lang)>();
        if (doc.RootElement.TryGetProperty("streams", out var streams))
            foreach (var s in streams.EnumerateArray())
            {
                var type = s.TryGetProperty("codec_type", out var ct) ? ct.GetString() : "";
                if (type == "video" && height == null && s.TryGetProperty("height", out var hh) && hh.TryGetInt32(out var hv) && hv > 0) { height = hv; if (s.TryGetProperty("width", out var ww) && ww.TryGetInt32(out var wv)) width = wv; }
                if (type == "video" && fps == null)
                {
                    string Text(string k) => s.TryGetProperty(k, out var v) ? v.GetString() ?? "" : "";
                    fps = new[] { Text("avg_frame_rate"), Text("r_frame_rate") }.FirstOrDefault(r => Regex.IsMatch(r, @"^[1-9]\d*/[1-9]\d*$")) ?? "24000/1001";
                    matrix = Regex.IsMatch(Text("color_space"), @"^\w+$") ? Text("color_space") : null;
                }
                if (type == "subtitle")
                {
                    var codec = s.TryGetProperty("codec_name", out var cn) ? cn.GetString() ?? "" : "";
                    if (Regex.IsMatch(codec, @"^(ass|ssa|subrip|srt|mov_text|webvtt)$", RegexOptions.IgnoreCase))
                    {
                        var lang = s.TryGetProperty("tags", out var tg) && tg.TryGetProperty("language", out var lg) ? lg.GetString() ?? "" : "";
                        subs.Add((s.GetProperty("index").GetInt32(), lang));
                    }
                }
            }
        if (subs.Count > 0)
        {
            var pt = subs.FirstOrDefault(x => Regex.IsMatch(x.lang ?? "", @"^(por|pt|pob|pt-br)$", RegexOptions.IgnoreCase));
            subtitle = (pt.lang != null ? pt : subs[0]).index;
        }
        return new(duration, height, subtitle, fps ?? "24000/1001", matrix ?? "unknown", width);
    }

    public async Task<bool> ExtractSubtitles(string input, string? referer, bool hls, string dir, int index)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-dump_attachment:t", "" };
        args.AddRange(SourceOptions(referer, hls));
        args.AddRange(new[] { "-i", input, "-map", $"0:{index}", "-c:s", "ass", "-y", "subs.ass" });
        var (code, _, _) = await RunCapture(Ffmpeg, args, cwd: dir);
        return code == 0 && File.Exists(Path.Combine(dir, "subs.ass"));
    }

    // Legenda externa (WebVTT) do site: baixa, converte pra ASS e o transcode queima
    // igual à legenda embutida de MKV (a TV DLNA não renderiza legenda soft).
    public async Task<bool> DownloadSubtitle(string url, string dir)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var http = new HttpClient();
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", Resolvers.BrowserUa);
            using var res = await http.SendAsync(req, cts.Token);
            if (!res.IsSuccessStatusCode) return false;
            var text = await res.Content.ReadAsStringAsync(cts.Token);
            if (!text.TrimStart().StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase)) return false;
            await File.WriteAllTextAsync(Path.Combine(dir, "subs.vtt"), text, cts.Token);
        }
        catch { return false; }
        var args = new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-i", "subs.vtt", "-c:s", "ass", "-y", "subs.ass" };
        var (code, _, _) = await RunCapture(Ffmpeg, args, cwd: dir, timeoutMs: 30_000);
        return code == 0 && File.Exists(Path.Combine(dir, "subs.ass"));
    }

    JsonElement? ReadMeta(string dir)
    {
        try
        {
            var m = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "meta.json"))).RootElement;
            var pl = Path.Combine(dir, "index.m3u8");
            if (m.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number && File.Exists(pl) && File.ReadAllText(pl).Contains("#EXT-X-ENDLIST")) return m.Clone();
        }
        catch { }
        return null;
    }

    public async Task<PrepareResult> Prepare(string sourceUrl, string? referer = null, string? format = null, bool queued = false, bool fast = false, string? cacheKey = null, Func<bool>? cancelled = null, int quality = 1080, string? engine = null, string? subtitleUrl = null, Action<string>? progress = null)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        if (cacheKey != null)
        {
            var dir = Path.Combine(CacheDir, cacheKey);
            var meta = ReadMeta(dir);
            if (meta != null)
            {
                progress?.Invoke("Usando a cópia já melhorada…");
                double? height = meta.Value.TryGetProperty("height", out var hh) && hh.ValueKind == JsonValueKind.Number ? hh.GetDouble() : null;
                if (height == null && meta.Value.TryGetProperty("mode", out var mm)) height = mm.GetString() switch { "A" => 1080, "B" => 720, "C" => 480, _ => null };
                var mode = Label(height, fast, quality, engine);
                var dur = meta.Value.GetProperty("duration").GetDouble();
                var session = new Session { Id = id, Dir = dir, SourceUrl = sourceUrl, Mode = mode, Phase = "ready", Progress = 100, Duration = dur, Queued = queued, Cached = true };
                Sessions[id] = session; Current = id;
                var ready = Task.FromResult(new DoneResult(id, Url(id), dur, mode));
                return new PrepareResult(id, session, ready, ready);
            }
        }
        progress?.Invoke("Analisando o vídeo…");
        var hls = format == "hls" || Regex.IsMatch(sourceUrl, @"\.m3u8($|\?)", RegexOptions.IgnoreCase);
        var input = hls ? await BestVariant(sourceUrl, referer) : sourceUrl;
        string? sourceTmp = null;
        if (!hls && Regex.IsMatch(input, @"^https?:", RegexOptions.IgnoreCase))
        {
            progress?.Invoke("Baixando o vídeo da fonte…");
            sourceTmp = await DownloadSource(input, referer);
            if (sourceTmp == null) throw new Exception("Não consegui baixar o vídeo da fonte. Tente de novo.");
            input = sourceTmp;
        }
        void DropSource() { if (sourceTmp != null) { try { File.Delete(sourceTmp); } catch { } } }
        // shortcut: desistir não interrompe o download da fonte, só o descarta no fim; se pesar na rede, matar o curl.
        void Check() { if (cancelled?.Invoke() == true) throw new OperationCanceledException("Cancelado."); }
        SourceInfo info; string mode2, dir2, burn = ""; Session sess; var options = SourceOptions(referer, hls);
        try
        {
            Check();
            progress?.Invoke("Analisando o vídeo…");
            info = await Probe(input, referer, hls);
            mode2 = Label(info.Lines, fast, quality, engine);
            await Encoder();
            Check(); // antes de limpar a pasta: outro pedido do mesmo episódio pode estar usando
            // A TV já passa este episódio enquanto ele é melhorado: trabalha em outra pasta para não apagar a dela.
            if (cacheKey != null && Sessions.Values.Any(s => s.Phase == "transcoding" && s.Dir == Path.Combine(CacheDir, cacheKey))) cacheKey = null;
            dir2 = cacheKey != null ? Path.Combine(CacheDir, cacheKey) : Path.Combine(Path.GetTempPath(), "senpaicast-a4k-" + Guid.NewGuid().ToString("N"));
            if (cacheKey != null) await DeleteDir(dir2);
            Directory.CreateDirectory(dir2);
            sess = new Session { Id = id, Dir = dir2, SourceUrl = sourceUrl, Mode = mode2, Phase = "transcoding", Progress = 0, Duration = info.Duration, Queued = queued, Cached = cacheKey != null };
            Sessions[id] = sess; Current = id;
            if (info.Subtitle != null && await ExtractSubtitles(input, referer, hls, dir2, info.Subtitle.Value)) burn = ",subtitles=subs.ass:fontsdir=.";
            else if (subtitleUrl != null && await DownloadSubtitle(subtitleUrl, dir2)) burn = ",subtitles=subs.ass:fontsdir=."; // legenda externa do site (WebVTT)
            Check();
            progress?.Invoke(""); // a partir daqui a barra de progresso da melhoria assume
            if (hls && engine == "esrgan") // leva horas: guarda a fonte antes que o link do site vença
            {
                sourceTmp = Path.Combine(Path.GetTempPath(), $"senpaicast-src-{Guid.NewGuid():N}.mkv");
                using var copy = Run(Ffmpeg, ["-loglevel", "error", "-nostdin", .. options, "-i", input, "-map", "0:v:0", "-map", "0:a:0?", "-c", "copy", "-y", sourceTmp], null);
                sess.Kill = () => copy.Kill();
                Check();
                var err = await copy.StandardError.ReadToEndAsync();
                await copy.WaitForExitAsync();
                Check();
                if (copy.ExitCode != 0) throw new Exception($"Não consegui baixar o vídeo da fonte. {Tail(err)}");
                input = sourceTmp;
            }
            if (sourceTmp != null) options = SourceOptions(referer, false);
            Check();
        }
        catch { DropSource(); Stop(id); throw; }
        var duration = info.Duration;
        var result = new DoneResult(id, Url(id), duration, mode2);
        async Task<DoneResult> Work()
        {
            try
            {
                await Encode(new(input, dir2, info, [
                    "-force_key_frames", $"expr:gte(t,n_forced*{SegmentSeconds})",
                    "-f", "hls", "-hls_time", $"{SegmentSeconds}", "-hls_list_size", "0", "-hls_playlist_type", "vod",
                    "-hls_flags", "independent_segments+temp_file", "-hls_segment_filename", "seg%05d.ts", "index.m3u8"])
                {
                    Options = options, Burn = burn, Fast = fast, TargetH = quality, Engine = engine,
                    OnKill = kill => { sess.Kill = kill; if (sess.Stopped) kill(); },
                    OnProgress = secs => { if (duration != null) sess.Progress = Math.Min(99, (int)Math.Round(secs / duration.Value * 100)); },
                });
                var playlist = Path.Combine(dir2, "index.m3u8");
                var text = File.Exists(playlist) ? File.ReadAllText(playlist) : "";
                if (!text.Contains("#EXT-X-ENDLIST")) throw new Exception("Não consegui melhorar a imagem.");
                var total = Regex.Matches(text, @"#EXTINF:([\d.]+)").Sum(m => double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
                if (duration != null && total < duration * 0.9) throw new Exception($"Não consegui melhorar a imagem. vídeo incompleto ({total:F0}s de {duration:F0}s)");
                sess.Phase = "ready"; sess.Progress = 100;
                if (cacheKey != null) { try { File.WriteAllText(Path.Combine(dir2, "meta.json"), JsonSerializer.Serialize(new { duration, height = info.Lines })); } catch { } EvictCache(); }
                return result;
            }
            catch { Stop(id); throw; }
            finally { DropSource(); }
        }
        var done = Work();
        // Pronto para assistir antes do fim, com a folga do CanStart; no pior caso, junto com o done.
        async Task<DoneResult> Started()
        {
            while (!done.IsCompleted && !CanStart(duration, Ready(sess) ?? 0, (Environment.TickCount64 - sess.StartedAt) / 1000.0)) await Task.WhenAny(done, Task.Delay(500));
            return done.IsCompleted ? await done : result;
        }
        return new PrepareResult(id, sess, Started(), done);
    }

    public const int SegmentSeconds = 4; // de cada pedaço do HLS

    // Começa com pelo menos 30 s prontos e só se o resto terminar com 20% de sobra antes do fim do episódio.
    public static bool CanStart(double? duration, double made, double elapsed) =>
        duration != null && made >= 30 && (duration - made) / (made / elapsed) <= duration * 0.8;

    // Segundos que faltam, pelo ritmo até aqui; null enquanto não dá para saber.
    public static double? EtaOf(int progress, long startedAt) => progress > 0 ? Math.Round((Environment.TickCount64 - startedAt) / 1000.0 * (100 - progress) / progress) : null;

    // O último pedaço da lista leva junto o que sobrar, porque a duração informada pela fonte não é exata.
    static int SegmentCount(double duration) => Math.Max(1, (int)(duration / SegmentSeconds));
    public static string LivePlaylist(double duration)
    {
        var n = SegmentCount(duration);
        var segs = Enumerable.Range(0, n).Select(i => FormattableString.Invariant($"#EXTINF:{(i < n - 1 ? SegmentSeconds : duration - i * SegmentSeconds):F3},\nseg{i:D5}.ts\n"));
        return $"#EXTM3U\n#EXT-X-VERSION:6\n#EXT-X-TARGETDURATION:{SegmentSeconds * 2}\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-INDEPENDENT-SEGMENTS\n{string.Concat(segs)}#EXT-X-ENDLIST\n";
    }

    // Segundos já melhorados. O ffmpeg só dá o nome final ao pedaço quando ele está completo.
    public double? Ready(Session s)
    {
        if (s.Phase == "ready") return s.Duration;
        lock (s) while (File.Exists(Path.Combine(s.Dir, $"seg{s.Made:D5}.ts"))) s.Made++;
        return s.Made * SegmentSeconds;
    }

    // O que a TV e o player pedem. Pedaço que ainda não existe segura a resposta até ficar pronto.
    public async Task<byte[]?> Serve(string id, string name, CancellationToken gone = default)
    {
        if (!Sessions.TryGetValue(id, out var s)) return null;
        if (name == "ready") return JsonSerializer.SerializeToUtf8Bytes(new { seconds = Ready(s), done = s.Phase == "ready" });
        if (name == "index.m3u8" && s is { Phase: "transcoding", Duration: not null }) s.Live = true;
        if (name == "index.m3u8" && s.Live) return Encoding.UTF8.GetBytes(LivePlaylist(s.Duration!.Value));
        if (HlsFile(id, name) == null && !s.Live) return null;
        var i = name == "index.m3u8" ? 0 : int.Parse(name[3..8]);
        var last = s.Live && i == SegmentCount(s.Duration!.Value) - 1;
        while (s.Live && s.Phase == "transcoding" && (last || Ready(s) <= i * SegmentSeconds))
        {
            if (s.Stopped) return null;
            await Task.Delay(200, gone);
        }
        using var all = new MemoryStream();
        for (var f = HlsFile(id, name); f != null; f = last ? HlsFile(id, $"seg{++i:D5}.ts") : null) all.Write(await File.ReadAllBytesAsync(f, gone));
        return all.Length > 0 ? all.ToArray() : null;
    }

    static string Tail(string s) => s.Length > 300 ? s[^300..] : s;

    // O ffmpeg recém-encerrado ainda segura os arquivos por um instante.
    static async Task DeleteDir(string dir)
    {
        for (int i = 0; Directory.Exists(dir); i++)
            try { Directory.Delete(dir, true); }
            catch (Exception e) when (i < 20 && e is (IOException or UnauthorizedAccessException)) { await Task.Delay(250); }
    }

    public void Stop(string? id = null)
    {
        id ??= Current;
        if (id == null || !Sessions.TryGetValue(id, out var session)) return;
        Sessions.TryRemove(id, out _);
        if (Current == id) Current = null;
        session.Stopped = true;
        try { session.Kill?.Invoke(); } catch { }
        if (!session.Cached) { try { Directory.Delete(session.Dir, true); } catch { } }
    }

    // Guarda 5 de cada método: os do Anime4K não podem apagar os do Real-ESRGAN, que levam horas.
    public void EvictCache()
    {
        const int max = 5;
        if (!Directory.Exists(CacheDir)) return;
        var inUse = Sessions.Values.Select(s => s.Dir).ToHashSet();
        var list = Directory.GetDirectories(CacheDir).Where(d => !inUse.Contains(d))
            .Select(d => (path: d, mt: Directory.GetLastWriteTimeUtc(d))).OrderByDescending(x => x.mt).ToList();
        foreach (var x in list.GroupBy(x => x.path.EndsWith("-r")).SelectMany(g => g.Skip(max))) { try { Directory.Delete(x.path, true); } catch { } }
    }

    // Fechar no meio deixa o episódio baixado e a melhoria pela metade; só o que tem meta.json terminou.
    public void CleanLeftovers(string temp)
    {
        try { foreach (var f in Directory.GetFiles(temp, "senpaicast-src-*")) try { File.Delete(f); } catch { } } catch { }
        try { foreach (var d in Directory.GetDirectories(temp, "senpaicast-*").Where(d => Regex.IsMatch(Path.GetFileName(d), "^senpaicast-(a4k|local)-"))) try { Directory.Delete(d, true); } catch { } } catch { }
        if (!Directory.Exists(CacheDir)) return;
        var inUse = Sessions.Values.Select(s => s.Dir).ToHashSet();
        foreach (var d in Directory.GetDirectories(CacheDir))
            if (!inUse.Contains(d) && !File.Exists(Path.Combine(d, "meta.json"))) try { Directory.Delete(d, true); } catch { }
    }

    public int ClearCache()
    {
        if (!Directory.Exists(CacheDir)) return 0;
        var inUse = Sessions.Values.Select(s => s.Dir).ToHashSet();
        int freed = 0;
        foreach (var d in Directory.GetDirectories(CacheDir)) { if (inUse.Contains(d)) continue; try { Directory.Delete(d, true); freed++; } catch { } }
        return freed;
    }

    readonly ConcurrentDictionary<string, (DateTime at, long bytes)> _sizes = new();

    public (int count, long bytes) CacheInfo()
    {
        int count = 0; long bytes = 0;
        try
        {
            foreach (var d in Directory.GetDirectories(CacheDir))
            {
                var meta = new FileInfo(Path.Combine(d, "meta.json"));
                if (!meta.Exists) continue;
                // A tela pergunta a cada segundo e são centenas de pedaços por episódio: soma uma vez só.
                if (!_sizes.TryGetValue(d, out var size) || size.at != meta.LastWriteTimeUtc)
                    _sizes[d] = size = (meta.LastWriteTimeUtc, new DirectoryInfo(d).EnumerateFiles().Sum(f => f.Length));
                bytes += size.bytes;
                count++;
            }
        }
        catch (IOException) { } // sem cache ainda, ou apagado no meio
        return (count, bytes);
    }

    public string? HlsFile(string id, string name)
    {
        if (!Sessions.TryGetValue(id, out var session) || !Regex.IsMatch(name, @"^(index\.m3u8|seg\d{5}\.ts)\z")) return null;
        var file = Path.Combine(session.Dir, name);
        return System.IO.File.Exists(file) ? file : null;
    }
}