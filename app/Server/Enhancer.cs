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
    public Process? Proc { get; set; }
    public string SourceUrl { get; set; } = "";
    public string Mode { get; set; } = "";
    public string Phase { get; set; } = "transcoding";
    public int Progress { get; set; }
    public double? Duration { get; set; }
    public bool Queued { get; set; }
    public bool Cached { get; set; }
}

sealed record PrepareResult(string Id, Session Session, Task<DoneResult> Done);
sealed record DoneResult(string Id, string Url, double? Duration, string Mode);

// Porte do Enhancer: transcodifica com Anime4K (Vulkan/libplacebo) em HLS
// VOD completo antes de castar. Probe/legendas/cache/eviction iguais ao server.mjs.
sealed class Enhancer
{
    public const string A4kFilter = "hwupload,libplacebo=w='min(iw*2,1920)':h='min(ih*2,1080)':force_original_aspect_ratio=decrease:custom_shader_path=anime4k.glsl:format=yuv420p,hwdownload,format=yuv420p";
    // Gravação em H.264 da mais rápida para a que roda em qualquer PC: NVIDIA, AMD, processador.
    static readonly string[][] Encoders =
    {
        new[] { "-c:v", "h264_nvenc", "-preset", "p4", "-cq", "23", "-profile:v", "high" },
        new[] { "-c:v", "h264_amf", "-usage", "transcoding", "-quality", "balanced", "-rc", "cqp", "-qp_i", "21", "-qp_p", "23", "-qp_b", "25", "-profile:v", "high" },
        new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", "21", "-profile:v", "high" },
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
        return (vf, passes, new() { ["p1.glsl"] = p1, ["up.glsl"] = up }, $"{srcH}p → {targetH}p{(fast ? " · rápido" : "")}");
    }

    public List<string> SourceOptions(string? referer, bool hls)
    {
        if (!hls) return new() { "-protocol_whitelist", "file,http,https,tcp,tls,crypto" };
        var opts = new List<string> { "-user_agent", Resolvers.BrowserUa };
        if (referer != null) opts.AddRange(new[] { "-headers", $"Referer: {referer}\r\n" });
        opts.AddRange(new[] { "-protocol_whitelist", "file,http,https,tcp,tls,crypto", "-reconnect", "1", "-reconnect_on_network_error", "1", "-reconnect_delay_max", "5", "-f", "hls", "-allowed_extensions", "ALL", "-allowed_segment_extensions", "ALL", "-extension_picky", "0" });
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

    public async Task<string?> DownloadSource(string url, string? referer)
    {
        var local = Path.Combine(Path.GetTempPath(), $"senpaicast-src-{Guid.NewGuid():N}.bin");
        var args = new List<string> { "-sL", "--fail", "--retry", "3", "--retry-delay", "2", "-A", Resolvers.BrowserUa };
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

    public async Task<(double? duration, double? height, int? subtitle)> Probe(string sourceUrl, string? referer, bool hls)
    {
        var args = new List<string> { "-v", "error" };
        args.AddRange(SourceOptions(referer, hls));
        args.AddRange(new[] { "-show_entries", "stream=index,codec_type,codec_name,height:stream_tags=language:format=duration", "-of", "json", sourceUrl });
        var (code, stdout, stderr) = await RunCapture(Ffprobe, args, timeoutMs: 20_000);
        if (code != 0) throw new Exception(stderr.Length > 0 ? stderr : "timeout");
        JsonDocument doc;
        try { doc = JsonDocument.Parse(stdout); } catch { doc = JsonDocument.Parse("{}"); }
        double? duration = null, height = null; int? subtitle = null;
        if (doc.RootElement.TryGetProperty("format", out var fmt) && fmt.TryGetProperty("duration", out var d) && double.TryParse(d.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var dv) && dv > 0) duration = dv;
        var subs = new List<(int index, string lang)>();
        if (doc.RootElement.TryGetProperty("streams", out var streams))
            foreach (var s in streams.EnumerateArray())
            {
                var type = s.TryGetProperty("codec_type", out var ct) ? ct.GetString() : "";
                if (type == "video" && height == null && s.TryGetProperty("height", out var hh) && hh.TryGetInt32(out var hv) && hv > 0) height = hv;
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
        return (duration, height, subtitle);
    }

    public async Task<bool> ExtractSubtitles(string input, string? referer, bool hls, string dir, int index)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-dump_attachment:t", "" };
        args.AddRange(SourceOptions(referer, hls));
        args.AddRange(new[] { "-i", input, "-map", $"0:{index}", "-c:s", "ass", "-y", "subs.ass" });
        var (code, _, _) = await RunCapture(Ffmpeg, args, cwd: dir);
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

    public async Task<PrepareResult> Prepare(string sourceUrl, string? referer = null, string? format = null, bool queued = false, bool fast = false, string? cacheKey = null, Func<bool>? cancelled = null)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        if (cacheKey != null)
        {
            var dir = Path.Combine(CacheDir, cacheKey);
            var meta = ReadMeta(dir);
            if (meta != null)
            {
                double? height = meta.Value.TryGetProperty("height", out var hh) && hh.ValueKind == JsonValueKind.Number ? hh.GetDouble() : null;
                if (height == null && meta.Value.TryGetProperty("mode", out var mm)) height = mm.GetString() switch { "A" => 1080, "B" => 720, "C" => 480, _ => null };
                var mode = ModeLabel(height, fast);
                var dur = meta.Value.GetProperty("duration").GetDouble();
                var session = new Session { Id = id, Dir = dir, SourceUrl = sourceUrl, Mode = mode, Phase = "ready", Progress = 100, Duration = dur, Queued = queued, Cached = true };
                Sessions[id] = session; Current = id;
                return new PrepareResult(id, session, Task.FromResult(new DoneResult(id, Url(id), dur, mode)));
            }
        }
        var hls = format == "hls" || Regex.IsMatch(sourceUrl, @"\.m3u8($|\?)", RegexOptions.IgnoreCase);
        var input = hls ? await BestVariant(sourceUrl, referer) : sourceUrl;
        string? sourceTmp = null;
        if (!hls && Regex.IsMatch(input, @"^https?:", RegexOptions.IgnoreCase))
        {
            sourceTmp = await DownloadSource(input, referer);
            if (sourceTmp == null) throw new Exception("Não consegui baixar o vídeo da fonte. Tente de novo.");
            input = sourceTmp;
        }
        void DropSource() { if (sourceTmp != null) { try { File.Delete(sourceTmp); } catch { } } }
        // shortcut: desistir não interrompe o download da fonte, só o descarta no fim; se pesar na rede, matar o curl.
        void Check() { if (cancelled?.Invoke() == true) throw new OperationCanceledException("Cancelado."); }
        double? duration, height2; string mode2, dir2, burn = ""; string[] encoder; Session sess;
        try
        {
            Check();
            (duration, height2, var subtitle) = await Probe(input, referer, hls);
            (mode2, var shader) = ChainFor(height2, fast);
            encoder = await Encoder();
            Check(); // antes de limpar a pasta: outro pedido do mesmo episódio pode estar usando
            dir2 = cacheKey != null ? Path.Combine(CacheDir, cacheKey) : Path.Combine(Path.GetTempPath(), "senpaicast-a4k-" + Guid.NewGuid().ToString("N"));
            if (cacheKey != null) await DeleteDir(dir2);
            Directory.CreateDirectory(dir2);
            File.WriteAllText(Path.Combine(dir2, "anime4k.glsl"), shader);
            sess = new Session { Id = id, Dir = dir2, SourceUrl = sourceUrl, Mode = mode2, Phase = "transcoding", Progress = 0, Duration = duration, Queued = queued, Cached = cacheKey != null };
            Sessions[id] = sess; Current = id;
            if (subtitle != null && await ExtractSubtitles(input, referer, hls, dir2, subtitle.Value)) burn = ",subtitles=subs.ass:fontsdir=.";
            Check();
        }
        catch { DropSource(); Stop(id); throw; }
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-nostats" };
        args.AddRange(SourceOptions(referer, hls));
        args.AddRange(new[] { "-i", input, "-init_hw_device", "vulkan=vk", "-filter_hw_device", "vk", "-vf", A4kFilter + burn, "-map", "0:v:0", "-map", "0:a:0?" });
        args.AddRange(encoder);
        args.AddRange(new[] { "-g", "96", "-keyint_min", "96", "-c:a", "aac", "-b:a", "192k", "-ac", "2", "-f", "hls", "-hls_time", "4", "-hls_list_size", "0", "-hls_playlist_type", "vod", "-hls_flags", "independent_segments", "-hls_segment_filename", "seg%05d.ts", "index.m3u8", "-progress", "pipe:1" });
        var psi = new ProcessStartInfo { FileName = Ffmpeg, WorkingDirectory = dir2, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        var proc = Process.Start(psi)!;
        sess.Proc = proc;
        var errTail = new StringBuilder();
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) { errTail.Append(e.Data); if (errTail.Length > 4000) errTail.Remove(0, errTail.Length - 4000); } };
        proc.BeginErrorReadLine();
        var tcs = new TaskCompletionSource<DoneResult>();
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            var m = Regex.Match(e.Data, @"^out_time_us=(\d+)");
            if (m.Success && duration != null) sess.Progress = Math.Min(99, (int)Math.Round(long.Parse(m.Groups[1].Value) / 1e6 / duration.Value * 100));
        };
        proc.BeginOutputReadLine();
        proc.EnableRaisingEvents = true;
        proc.Exited += (_, _) =>
        {
            try
            {
                var playlist = Path.Combine(dir2, "index.m3u8");
                if (proc.ExitCode != 0 || !File.Exists(playlist) || !File.ReadAllText(playlist).Contains("#EXT-X-ENDLIST")) throw new Exception($"Não consegui melhorar a imagem. {Tail(errTail)}");
                var total = Regex.Matches(File.ReadAllText(playlist), @"#EXTINF:([\d.]+)").Sum(m => double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
                if (duration != null && total < duration * 0.9) throw new Exception($"Não consegui melhorar a imagem. vídeo incompleto ({total:F0}s de {duration:F0}s)");
                DropSource();
                sess.Phase = "ready"; sess.Progress = 100;
                if (cacheKey != null) { try { File.WriteAllText(Path.Combine(dir2, "meta.json"), JsonSerializer.Serialize(new { duration, height = height2 })); } catch { } EvictCache(); }
                tcs.TrySetResult(new DoneResult(id, Url(id), duration, mode2));
            }
            catch (Exception e)
            {
                DropSource();
                Stop(id);
                tcs.TrySetException(e);
            }
        };
        return new PrepareResult(id, sess, tcs.Task);
    }

    static string Tail(StringBuilder sb) { var s = sb.ToString(); return s.Length > 300 ? s[^300..] : s; }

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
        try { session.Proc?.Kill(true); } catch { }
        if (!session.Cached) { try { Directory.Delete(session.Dir, true); } catch { } }
    }

    public void EvictCache()
    {
        const int max = 5;
        if (!Directory.Exists(CacheDir)) return;
        var inUse = Sessions.Values.Select(s => s.Dir).ToHashSet();
        var list = Directory.GetDirectories(CacheDir).Where(d => !inUse.Contains(d))
            .Select(d => (path: d, mt: Directory.GetLastWriteTimeUtc(d))).OrderByDescending(x => x.mt).ToList();
        foreach (var x in list.Skip(max)) { try { Directory.Delete(x.path, true); } catch { } }
    }

    public int ClearCache()
    {
        if (!Directory.Exists(CacheDir)) return 0;
        var inUse = Sessions.Values.Select(s => s.Dir).ToHashSet();
        int freed = 0;
        foreach (var d in Directory.GetDirectories(CacheDir)) { if (inUse.Contains(d)) continue; try { Directory.Delete(d, true); freed++; } catch { } }
        return freed;
    }

    public (int count, long bytes) CacheInfo()
    {
        if (!Directory.Exists(CacheDir)) return (0, 0);
        int count = 0; long bytes = 0;
        foreach (var d in Directory.GetDirectories(CacheDir))
        {
            if (!File.Exists(Path.Combine(d, "meta.json"))) continue;
            count++;
            foreach (var f in Directory.GetFiles(d)) { try { bytes += new FileInfo(f).Length; } catch { } }
        }
        return (count, bytes);
    }

    public string? HlsFile(string id, string name)
    {
        if (!Sessions.TryGetValue(id, out var session) || !Regex.IsMatch(name, @"^(index\.m3u8|seg\d{5}\.ts)$")) return null;
        var file = Path.Combine(session.Dir, name);
        return System.IO.File.Exists(file) ? file : null;
    }
}