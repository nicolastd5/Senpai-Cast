using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SenpaiCast.Server;

sealed class CastState
{
    public string Id { get; set; } = "";
    public string Url { get; set; } = "";
    public string Device { get; set; } = "";
    public string Phase { get; set; } = "connecting";
    public double? Position { get; set; }
    public double? Duration { get; set; }
    public double Volume { get; set; } = 1;
    public bool Muted { get; set; }
    public bool Paused { get; set; }
    public string? EnhanceId { get; set; }
    public string? EnhanceMode { get; set; }
    public double Offset { get; set; }
    public double PosBase { get; set; }
    public long TickAt { get; set; }
    public double? SeekTarget { get; set; }
    public long SeekAt { get; set; }
    public string? Error { get; set; }
    public bool Stopped { get; set; }
}

// Porte do Castor: fala com a API Connect do Castor (castor.v1.*), acompanha o
// Watch (stream com envelopes de 5 bytes) e o tickEnhance (posição por tempo).
sealed class Castor
{
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.Never };
    readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    readonly string _api;
    public string? DeviceId { get; private set; }
    public string? DeviceName { get; private set; }
    public CastState? Cast { get; private set; }
    public Enhancer? Enhancer { get; set; }
    public Action? OnEnded { get; set; }

    public Castor(string api) { _api = api; }

    static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    static double? ParseFloat(string? s)
    {
        if (s == null) return null;
        var m = Regex.Match(s, @"^\s*[+-]?(\d+(\.\d+)?|\.\d+)");
        return m.Success && double.TryParse(m.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    async Task<HttpResponseMessage> Request(string method, object message, bool streaming = false)
    {
        var content = new StringContent(JsonSerializer.Serialize(message, Json), Encoding.UTF8, streaming ? "application/connect+json" : "application/json");
        using var cts = streaming ? null : new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var res = await _http.PostAsync($"{_api}/castor.v1.{method}", content, cts?.Token ?? CancellationToken.None);
        if (!res.IsSuccessStatusCode)
        {
            var data = await res.Content.ReadAsStringAsync();
            string msg = $"Castor respondeu {(int)res.StatusCode}";
            try { var doc = JsonDocument.Parse(data); if (doc.RootElement.TryGetProperty("message", out var m)) msg = m.GetString()!; else if (doc.RootElement.TryGetProperty("error", out var e)) msg = e.GetString()!; } catch { }
            throw new Exception(msg);
        }
        return res;
    }

    async Task<JsonDocument> Call(string method, object message)
    {
        using var res = await Request(method, message);
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync());
    }

    public async Task<bool> FindTv()
    {
        using var doc = await Call("DeviceService/ListDevices", new { });
        if (!doc.RootElement.TryGetProperty("devices", out var devices)) { DeviceId = null; DeviceName = null; return false; }
        foreach (var d in devices.EnumerateArray())
        {
            var type = d.TryGetProperty("type", out var t) ? t.GetString() : "";
            if (type == "DEVICE_TYPE_DLNA" || type == "DEVICE_TYPE_CHROMECAST")
            {
                DeviceId = d.GetProperty("id").GetString()!;
                DeviceName = d.GetProperty("name").GetString()!;
                return true;
            }
        }
        DeviceId = null; DeviceName = null;
        return false;
    }

    public async Task Start(string url, string? streamUrl, string? delivery = null, string? enhanceId = null, string? enhanceMode = null, double? duration = null, Dictionary<string, string>? headers = null, List<Caption>? captions = null)
    {
        if (enhanceId == null) Enhancer?.Stop();
        if (!await FindTv()) throw new Exception("Não achei a TV na rede. Ligue a TV e tente de novo.");
        var deviceId = DeviceId;
        var lang = new { languages = new[] { "pt", "por" } };
        object preferences = delivery != null
            ? new { audio = lang, subtitles = new { preferences = lang }, delivery }
            : new { audio = lang, subtitles = new { preferences = lang } };
        object source;
        if (streamUrl != null)
        {
            // headers = replay da origem (CDN que exige Referer); captions = WebVTT
            // que o Castor serve/queima pro DLNA, escolhendo o idioma das preferences.
            var stream = new Dictionary<string, object> { ["url"] = streamUrl };
            if (headers is { Count: > 0 }) stream["headers"] = headers;
            if (captions is { Count: > 0 }) stream["captions"] = captions.Select(c => new { url = c.Url, language = c.Language, name = c.Name }).ToList();
            source = new { stream };
        }
        else source = Resolvers.SourceFor(url);
        using var doc = await Call("CastService/Cast", new { target = new { deviceId }, source, preferences });
        var castId = doc.RootElement.GetProperty("castId").GetString()!;
        Cast = new CastState { Id = castId, Url = url, Device = DeviceName!, Phase = "connecting", Duration = duration, EnhanceId = enhanceId, EnhanceMode = enhanceMode, TickAt = Now() };
        _ = Watch(Cast).ContinueWith(_ => { });
    }

    public void TickEnhance()
    {
        var c = Cast;
        if (c?.EnhanceId == null) return;
        // O relógio do servidor e cada tela aberta passam por aqui; só um pode avisar o fim.
        lock (c) if (!Tick(c)) return;
        OnEnded?.Invoke();
    }

    static bool Tick(CastState c)
    {
        if (c.Phase == "failed" || c.Phase == "ended") return false;
        var now = Now();
        if (!c.Paused) c.PosBase += (now - c.TickAt) / 1000.0;
        c.TickAt = now;
        var pos = c.Offset + c.PosBase;
        if (c.SeekTarget != null && pos >= c.SeekTarget) c.SeekTarget = null;
        c.Position = c.Duration != null ? Math.Min(pos, c.Duration.Value) : pos;
        if (c.Duration == null || pos < c.Duration) return false;
        c.Phase = "ended";
        return true;
    }

    async Task Watch(CastState cast)
    {
        try
        {
            using var res = await Request("CastService/Watch", new { castId = cast.Id }, true);
            using var stream = await res.Content.ReadAsStreamAsync();
            var buf = new List<byte>();
            var chunk = new byte[8192];
            int n;
            while ((n = await stream.ReadAsync(chunk)) > 0)
            {
                buf.AddRange(chunk.AsSpan(0, n).ToArray());
                for (;;)
                {
                    if (buf.Count < 5) break;
                    var flag = buf[0];
                    var len = (buf[1] << 24) | (buf[2] << 16) | (buf[3] << 8) | buf[4];
                    if (buf.Count < 5 + len) break;
                    var payload = buf.GetRange(5, len).ToArray();
                    buf.RemoveRange(0, 5 + len);
                    if ((flag & 2) != 0) continue;
                    try { using var ev = JsonDocument.Parse(Encoding.UTF8.GetString(payload)); ApplyUpdate(cast, ev.RootElement); } catch { }
                }
            }
        }
        catch { }
        if (cast.Stopped) return;
        if (cast.Phase != "failed") cast.Phase = cast.EnhanceId != null ? "casting" : "ended";
        // Com melhoria, quem percebe o fim é o TickEnhance; aqui, o vídeo comum e o que falhou.
        if (cast.Phase != "casting" && Cast == cast) OnEnded?.Invoke();
    }

    public static void ApplyUpdate(CastState cast, JsonElement ev)
    {
        if (ev.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in status.EnumerateObject())
            {
                cast.Phase = prop.Name;
                var body = prop.Value;
                if (body.TryGetProperty("playhead", out var ph))
                {
                    var pos = ph.TryGetProperty("position", out var p) && p.ValueKind != JsonValueKind.Null ? ParseFloat(p.GetString()) : null;
                    if (cast.SeekTarget != null && pos != null)
                    {
                        if (Math.Abs(pos.Value - cast.SeekTarget.Value) <= 5 || Now() - cast.SeekAt > 10_000) cast.SeekTarget = null;
                        else pos = cast.SeekTarget;
                    }
                    cast.Position = pos;
                    if (ph.TryGetProperty("duration", out var d) && d.ValueKind != JsonValueKind.Null) cast.Duration = ParseFloat(d.GetString());
                }
                if (body.TryGetProperty("paused", out var pa) && pa.ValueKind != JsonValueKind.Null) cast.Paused = pa.ValueKind == JsonValueKind.True;
                break;
            }
        }
        if (ev.TryGetProperty("ended", out var ended))
        {
            if (ended.TryGetProperty("failed", out var failed) && failed.ValueKind == JsonValueKind.Object)
            {
                cast.Phase = "failed";
                cast.Error = FriendlyError(failed);
            }
            else cast.Phase = "ended";
        }
    }

    static string FriendlyError(JsonElement failed)
    {
        var code = failed.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
        if (Regex.IsMatch(code, "EXTRACTION")) return "Não consegui extrair o vídeo desta página (proteção ou DRM).";
        if (Regex.IsMatch(code, "DRM")) return "Este vídeo tem DRM e não pode ser reproduzido.";
        return failed.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : "O Castor não conseguiu tocar este link.";
    }

    public async Task Control(string action, double? position = null)
    {
        var cast = Cast;
        if (cast == null || cast.Phase == "ended") throw new Exception("Nada está tocando agora.");
        var method = action switch { "pause" => "Pause", "resume" => "Resume", "stop" => "Stop", "seek" => "Seek", _ => throw new Exception("ação inválida") };
        object message = action == "seek" ? new { castId = cast.Id, position = FormattableString.Invariant($"{Math.Round(position!.Value, 3)}s") } : new { castId = cast.Id };
        CastState? undo = null;
        if (action == "seek")
        {
            undo = new CastState { Position = cast.Position, Offset = cast.Offset, PosBase = cast.PosBase, TickAt = cast.TickAt, SeekTarget = cast.SeekTarget, SeekAt = cast.SeekAt };
            cast.SeekTarget = position;
            cast.SeekAt = Now();
            if (cast.EnhanceId != null) { cast.Offset = position!.Value; cast.PosBase = 0; cast.TickAt = Now(); }
            cast.Position = position;
        }
        if (action == "stop") cast.Stopped = true;
        try { using var _ = await Call($"CastService/{method}", message); }
        catch
        {
            cast.Stopped = false;
            if (undo != null) { cast.Position = undo.Position; cast.Offset = undo.Offset; cast.PosBase = undo.PosBase; cast.TickAt = undo.TickAt; cast.SeekTarget = undo.SeekTarget; cast.SeekAt = undo.SeekAt; }
            throw;
        }
        if (action == "pause") { TickEnhance(); cast.Paused = true; }
        if (action == "resume") { cast.TickAt = Now(); cast.Paused = false; }
        if (action == "stop") { cast.Phase = "ended"; Enhancer?.Stop(cast.EnhanceId); }
    }
}