using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SenpaiCast.Server;

sealed class Episode
{
    public string Id { get; set; } = "";
    public int Season { get; set; } = 1;
    public double? Number { get; set; }
    public string? Title { get; set; }
    public string? Audio { get; set; }
}

sealed class Resolved
{
    public object? Choose { get; set; }
    public string? StreamUrl { get; set; }
    public string? Delivery { get; set; }
    public string? Referer { get; set; }
    public string? Format { get; set; }
    // Headers de replay (Referer/User-Agent) que a CDN exige na origem, e faixas
    // de legenda (WebVTT) do site; o Castor usa os dois ao servir pra TV.
    public Dictionary<string, string>? Headers { get; set; }
    public List<Caption>? Captions { get; set; }
    // Legenda preferida (pt) pra queimar no transcode da melhoria de imagem.
    public string? Subtitle { get; set; }
    // Sal na chave de cache: muda quando a fonte resolvida muda (ex.: 1080p no TopAnimes).
    public string? CacheTag { get; set; }
}

sealed class Caption
{
    public string Url { get; set; } = "";
    public string Language { get; set; } = "";
    public string Name { get; set; } = "";
}

// Porte dos resolvedores do server.mjs: AnimeFire (API), AnimesOnline (WordPress
// + Blogger/googlevideo), Infinite Fansub (od.lk/OpenDrive) e link de arquivo.
static class Resolvers
{
    // Sites aprovados pelos agentes (sites.json); o MidiServer instala a loja ao abrir.
    public static SiteStore? Sites;
    public const string BrowserUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string? ParseLink(string? value)
    {
        if (value == null) return null;
        try { var u = new Uri(value.Trim()); return u.Scheme == "http" || u.Scheme == "https" ? u.AbsoluteUri : null; }
        catch { return null; }
    }

    public static object SourceFor(string url)
    {
        var path = new Uri(url).AbsolutePath;
        return Regex.IsMatch(path, @"\.(mp4|m4v|mkv|webm|mov|avi|ts|m3u8|mpd)$", RegexOptions.IgnoreCase)
            ? new { stream = new { url } }
            : new { pages = new { urls = new[] { url } } };
    }

    static async Task<string> FetchString(string url, Dictionary<string, string>? headers, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
        if (headers != null) foreach (var kv in headers) req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        using var res = await Http.SendAsync(req, cts.Token);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadAsStringAsync(cts.Token);
    }

    // ---------- AnimeFire ----------
    public static string? AnimefireAnimeId(string url)
    {
        var u = new Uri(url);
        if (!Regex.IsMatch(u.Host, @"^(www\.)?animefire\.one$")) return null;
        var m = Regex.Match(u.AbsolutePath, @"^/anime/([A-Za-z0-9_-]+)/?$");
        return m.Success ? m.Groups[1].Value : null;
    }

    static async Task<JsonElement> AnimefireApi(string path)
    {
        string text;
        try
        {
            text = await FetchString($"https://api.animefire.one{path}?v=3", new() { ["Accept"] = "application/json", ["Origin"] = "https://animefire.one", ["Referer"] = "https://animefire.one/" }, 15_000);
        }
        catch (TaskCanceledException) { throw new Exception("O AnimeFire não respondeu. Tente de novo."); }
        catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound) { throw new Exception("Não achei isso no AnimeFire. Confira o link."); }
        catch (HttpRequestException e) { throw new Exception($"O AnimeFire recusou o pedido ({(int?)e.StatusCode}). Tente de novo."); }
        catch { throw new Exception("O AnimeFire não respondeu. Tente de novo."); }
        var doc = JsonDocument.Parse(text);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind == JsonValueKind.Null)
            throw new Exception("O AnimeFire mudou a resposta. O Senpai Cast pode precisar de atualização.");
        return data.Clone();
    }

    static async Task<object> AnimefireEpisodes(string animeId)
    {
        var data = await AnimefireApi($"/anime/{animeId}");
        var title = "Anime";
        if (data.TryGetProperty("hero", out var hero) && hero.TryGetProperty("titles", out var titles))
            foreach (var t in titles.EnumerateObject()) { title = t.Value.GetString() ?? "Anime"; break; }
        var eps = new List<Episode>();
        if (data.TryGetProperty("episodes", out var arr))
            foreach (var e in arr.EnumerateArray())
                eps.Add(new Episode
                {
                    Id = e.GetProperty("id").GetString()!,
                    Season = e.TryGetProperty("season", out var s) ? s.GetInt32() : 1,
                    Number = e.TryGetProperty("number", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetDouble() : null,
                    Title = e.TryGetProperty("title", out var ti) && ti.ValueKind == JsonValueKind.String ? ti.GetString() : null,
                    Audio = e.TryGetProperty("audio", out var au) && au.ValueKind == JsonValueKind.String ? au.GetString() : null,
                });
        if (eps.Count == 0) throw new Exception("Esse anime ainda não tem episódios no AnimeFire.");
        return new { title, episodes = eps };
    }

    static async Task<string> AnimefireStream(string episodeId, string? audio)
    {
        var data = await AnimefireApi($"/episode/{episodeId}");
        var available = new List<(string url, string audio)>();
        if (data.TryGetProperty("streams", out var streams))
            foreach (var s in streams.EnumerateArray())
            {
                var offline = s.TryGetProperty("is_offline", out var o) && o.ValueKind == JsonValueKind.True;
                var url = s.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                if (!offline && url != null) available.Add((url, s.TryGetProperty("audio", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString()! : ""));
            }
        if (available.Count == 0) throw new Exception("Este episódio está fora do ar no AnimeFire.");
        var wanted = audio == "legendado" || audio == "dublado" ? audio : null;
        var pick = wanted != null ? available.FirstOrDefault(x => x.audio.ToLowerInvariant() == wanted) : default;
        var stream = pick.url ?? available[0].url;
        if (!stream.StartsWith("https://")) throw new Exception("O AnimeFire devolveu um link de vídeo inválido.");
        return stream;
    }

    // ---------- WordPress + Blogger ----------
    static readonly (string name, Regex host, string origin)[] WpSites =
    {
        ("AnimesOnline", new Regex(@"^(www\.)?animesonlinecc\.to$"), "https://animesonlinecc.to"),
        ("AnimesOnline.cloud", new Regex(@"^(www\.)?animesonline\.cloud$"), "https://animesonline.cloud"),
    };

    public static (string name, string origin, string type, string slug)? WpSite(string url)
    {
        var u = new Uri(url);
        foreach (var (name, host, origin) in WpSites)
        {
            if (!host.IsMatch(u.Host)) continue;
            var anime = Regex.Match(u.AbsolutePath, @"^/anime/([a-z0-9-]+)/?$", RegexOptions.IgnoreCase);
            if (anime.Success) return (name, origin, "anime", anime.Groups[1].Value);
            var ep = Regex.Match(u.AbsolutePath, @"^/episodio/([a-z0-9-]+)/?$", RegexOptions.IgnoreCase);
            if (ep.Success) return (name, origin, "episode", ep.Groups[1].Value);
            return null;
        }
        var s = Sites?.ForHost(u.Host);
        if (s is { Kind: "wp" })
        {
            var m = Regex.Match(u.AbsolutePath, @"^/(anime|episodio)/([^/]+)/?$", RegexOptions.IgnoreCase);
            if (m.Success) return (s.Name, s.Origin, m.Groups[1].Value.ToLowerInvariant() == "anime" ? "anime" : "episode", m.Groups[2].Value);
        }
        return null;
    }

    internal static async Task<string> FetchHtml(string url, string? referer, string name, string accept = "text/html", int timeoutMs = 20_000)
    {
        try
        {
            var headers = new Dictionary<string, string> { ["Accept"] = accept };
            if (referer != null) headers["Referer"] = referer;
            return await FetchString(url, headers, timeoutMs);
        }
        catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound) { throw new Exception($"{name}: não achei essa página. Confira o link."); }
        catch (HttpRequestException e) { throw new Exception($"{name} recusou o pedido ({(int?)e.StatusCode}). Tente de novo."); }
        catch { throw new Exception($"{name} não respondeu. Tente de novo."); }
    }

    internal static async Task<string> BloggerStream(string bloggerUrl, string referer)
    {
        var html = await FetchHtml(bloggerUrl, referer, "O Blogger");
        var decoded = html.Replace("&quot;", "\"").Replace("&amp;", "&").Replace("&#39;", "'");
        var urls = Regex.Matches(decoded, @"https://[^""]*googlevideo\.com/videoplayback[^""]*")
            .Select(m => Regex.Replace(m.Value, @"\\+$", "").Replace("\\u003d", "=").Replace("\\u0026", "&").Replace("\\/", "/"))
            .Distinct().ToList();
        var height = GoogleVideoHeight;
        var progressive = urls.Select(u => (u, itag: int.TryParse(Regex.Match(new Uri(u).Query, @"[?&]itag=(\d+)").Groups[1].Value, out var i) ? i : 0))
            .Where(x => height.ContainsKey(x.itag))
            .OrderByDescending(x => height[x.itag]).ThenByDescending(x => x.itag).ToList();
        if (progressive.Count == 0) throw new Exception("Não achei um vídeo tocável neste episódio.");
        return progressive[0].u;
    }

    public static List<Episode> ParseEpisodes(string html, string origin)
    {
        var seasons = Regex.Matches(html, @"<span class=[""']se-t se-o[""']>\s*(\d+)\s*</span>").Select(m => (pos: m.Index, n: int.Parse(m.Groups[1].Value))).ToList();
        int SeasonAt(int pos) { int s = 1; foreach (var x in seasons) { if (x.pos <= pos) s = x.n; else break; } return s; }
        var found = new List<(int pos, string url, double? number, string? title)>();
        var seen = new HashSet<string>();
        void Add(int pos, string url, double? number, string? title)
        {
            var href = new Uri(new Uri(origin), url).AbsoluteUri;
            if (!seen.Add(href)) return;
            found.Add((pos, href, number, title));
        }
        foreach (Match m in Regex.Matches(html, @"<div class=[""']episode-card[""']([^>]*)>"))
        {
            var attrs = m.Groups[1].Value;
            var href = Regex.Match(html.Substring(m.Index, Math.Min(2000, html.Length - m.Index)), @"href=[""']([^""']*/episodio/[^""']+)[""']");
            if (!href.Success) continue;
            var num = Regex.Match(attrs, @"data-episode-number=[""'](\d+)[""']");
            var title = Regex.Match(attrs, @"data-episode-title=[""']([^""']*)[""']");
            Add(m.Index, href.Groups[1].Value, num.Success ? double.Parse(num.Groups[1].Value) : null, title.Success ? title.Groups[1].Value : null);
        }
        foreach (Match m in Regex.Matches(html, @"<li>([\s\S]*?)</li>"))
        {
            var a = Regex.Match(m.Groups[1].Value, @"class=[""']episodiotitle[""']>\s*<a href=[""']([^""']+)[""'][^>]*>([^<]*)<");
            if (!a.Success || !a.Groups[1].Value.Contains("/episodio/")) continue;
            var num = Regex.Match(m.Groups[1].Value, @"class=[""']numerando[""']>\s*Ep\s*-\s*(\d+)");
            Add(m.Index, a.Groups[1].Value, num.Success ? double.Parse(num.Groups[1].Value) : null, a.Groups[2].Value.Trim().Length > 0 ? a.Groups[2].Value.Trim() : null);
        }
        return found.OrderBy(e => e.pos).Select((e, i) =>
        {
            var number = e.number ?? (double.TryParse(Regex.Match(e.url, @"-episodio-(\d+)").Groups[1].Value, out var n) ? n : i + 1);
            var title = e.title;
            if (title != null) { title = Regex.Replace(title, @"^epis[oó]dio\s+\d+\s*[-–:]?\s*", "", RegexOptions.IgnoreCase).Trim(); if (title.Length == 0) title = null; }
            return new Episode { Id = e.url, Season = SeasonAt(e.pos), Number = number, Title = title };
        }).ToList();
    }

    internal static string PageTitle(string html, string fallback)
    {
        var raw = Regex.Match(html, @"<meta property=""og:title"" content=""([^""]*)""").Groups[1].Value;
        if (raw.Length == 0) return fallback;
        var title = Regex.Replace(raw, @"\s*online\s*$", "", RegexOptions.IgnoreCase).Trim();
        return title.Length > 0 ? title : raw;
    }

    static async Task<object> WpEpisodes(string name, string origin, string animeUrl)
    {
        var html = await FetchHtml(animeUrl, null, name);
        var title = PageTitle(html, "Anime");
        var episodes = ParseEpisodes(html, new Uri(animeUrl).GetLeftPart(UriPartial.Authority));
        if (episodes.Count == 0) throw new Exception($"Não achei episódios nesse anime no {name}.");
        return new { title, episodes };
    }

    static async Task<string> WpStream(string name, string epUrl)
    {
        var html = await FetchHtml(epUrl, null, name);
        var frame = Regex.Match(html, @"<iframe[^>]*src=[""']([^""']*blogger\.com/video\.g[^""']*)[""']", RegexOptions.IgnoreCase);
        if (!frame.Success) throw new Exception($"Não achei o vídeo neste episódio no {name}. Ele pode estar fora do ar.");
        return await BloggerStream(frame.Groups[1].Value, epUrl);
    }

    // ---------- Infinite Fansub ----------
    public static (string slug, int page)? IfProject(string url)
    {
        var u = new Uri(url);
        if (!Regex.IsMatch(u.Host, @"^(www\.)?infinitefansub\.com$")) return null;
        var m = Regex.Match(u.AbsolutePath, @"^/projeto/([a-z0-9-]+)(?:/pagina/(\d+))?/?$", RegexOptions.IgnoreCase);
        return m.Success ? (m.Groups[1].Value, m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 1) : null;
    }

    static List<(int number, string url)> IfParsePage(string html)
    {
        var markers = Regex.Matches(html, @"<span id=epi(\d+)></span>").Select(m => (pos: m.Index, n: int.Parse(m.Groups[1].Value))).ToList();
        var links = Regex.Matches(html, @"href=""(https://od\.lk/[^""]+)""").Select(m => (pos: m.Index, url: m.Groups[1].Value)).ToList();
        var eps = new List<(int, string)>();
        for (int i = 0; i < markers.Count; i++)
        {
            var end = i + 1 < markers.Count ? markers[i + 1].pos : int.MaxValue;
            var link = links.FirstOrDefault(l => l.pos > markers[i].pos && l.pos < end);
            if (link.url != null) eps.Add((markers[i].n, link.url));
        }
        return eps;
    }

    static async Task<object> IfEpisodes(string projectUrl)
    {
        var (slug, page) = IfProject(projectUrl)!.Value;
        var first = await FetchHtml(projectUrl, null, "O Infinite Fansub");
        var title = Regex.Match(first, @"property=og:title content=""([^""]*)""").Groups[1].Value;
        if (title.Length == 0) title = "Anime";
        var byNumber = new Dictionary<int, string>();
        void Add(string html) { foreach (var e in IfParsePage(html)) if (!byNumber.ContainsKey(e.number)) byNumber[e.number] = e.url; }
        Add(first);
        var pages = Regex.Matches(first, @"/projeto/[a-z0-9-]+/pagina/(\d+)", RegexOptions.IgnoreCase)
            .Select(m => int.Parse(m.Groups[1].Value)).Distinct().OrderBy(p => p).Where(p => p != page).Take(25).ToList();
        foreach (var p in pages) Add(await FetchHtml($"https://infinitefansub.com/projeto/{slug}/pagina/{p}", null, "O Infinite Fansub"));
        var episodes = byNumber.OrderBy(kv => kv.Key).Select(kv => new Episode { Id = kv.Value, Season = 1, Number = kv.Key, Title = null }).ToList();
        if (episodes.Count == 0) throw new Exception("Não achei episódios com link direto nesse projeto.");
        return new { title, episodes };
    }

    // ---------- TopAnimes ----------
    // DooPlay com os players já renderizados no HTML do episódio (source-player-N).
    // O 1º player (domínio booonceivu.shop) é HTML com jwplayer: um MP4 progressivo
    // do episódio INTEIRO em 1080p; a CDN dele só abre com o Referer da página do
    // player, então o stream vai com esses headers pro Castor (que serve a TV).
    // Outro player (domínio booonceivu.shop) devolve JSON com as faixas HLS (SD=720p,
    // LD=540p, FD=360p) e as legendas WebVTT em vários idiomas quando chamado com
    // Accept: application/json e o Referer da página do episódio. É o plano B quando
    // o MP4 não abre. Os demais (aviso/?url=) levam a players externos bloqueados.
    public static string? TopanimesKind(string url)
    {
        var u = new Uri(url);
        if (!Regex.IsMatch(u.Host, @"^(www\.)?topanimes\.org$")) return null;
        if (Regex.IsMatch(u.AbsolutePath, @"^/animes/[A-Za-z0-9_-]+/?$", RegexOptions.IgnoreCase)) return "anime";
        if (Regex.IsMatch(u.AbsolutePath, @"^/episodio/[A-Za-z0-9_-]+/?$", RegexOptions.IgnoreCase)) return "episode";
        return null;
    }

    public static List<Episode> TopanimesParseEpisodes(string html, string origin)
    {
        var found = new List<(int? num, string url, string? title)>();
        var seen = new HashSet<string>();
        foreach (Match m in Regex.Matches(html, @"<div class=[""']episodiotitle[""']><a href=[""']([^""']+)[""'][^>]*>([^<]*)<", RegexOptions.IgnoreCase))
        {
            string href;
            try { href = new Uri(new Uri(origin), WebUtility.HtmlDecode(m.Groups[1].Value)).AbsoluteUri; } catch { continue; }
            if (!seen.Add(href)) continue;
            var n = Regex.Match(href, @"-episodio-(\d+)", RegexOptions.IgnoreCase);
            var title = Regex.Replace(m.Groups[2].Value.Trim(), @"^epis[oó]dio\s+\d+\s*[-–:]?\s*", "", RegexOptions.IgnoreCase).Trim();
            found.Add((n.Success ? int.Parse(n.Groups[1].Value) : null, href, title.Length > 0 ? title : null));
        }
        found = found.OrderBy(e => e.num ?? int.MaxValue).ToList();
        return found.Select((e, i) => new Episode { Id = e.url, Season = 1, Number = e.num ?? i + 1, Title = e.title }).ToList();
    }

    public static List<string> TopanimesPlayerFrames(string html) =>
        Regex.Matches(html, @"<div[^>]*id=[""']source-player-\d+[""'][^>]*>[\s\S]{0,600}?<iframe[^>]*src=[""']([^""']+)[""']", RegexOptions.IgnoreCase)
            .Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)).ToList();

    // Vídeos do jwplayer no HTML do player: a fonte em variáveis (var V="...")
    // ou em JSON ({"file":"...","label":"1080p"}).
    public static List<(string url, string? label)> TopanimesPlayerVideos(string html)
    {
        var found = new List<(string url, string? label)>();
        var seen = new HashSet<string>();
        void Add(string raw, string? label)
        {
            var url = raw.Replace("\\/", "/").Trim();
            if (!Regex.IsMatch(url, @"^https?://", RegexOptions.IgnoreCase) || !seen.Add(url)) return;
            found.Add((url, label));
        }
        foreach (Match m in Regex.Matches(html, @"\bvar\s+V\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase)) Add(m.Groups[1].Value, null);
        foreach (Match m in Regex.Matches(html, @"\{[^{}]{0,4000}?\bfile\b[""']?\s*:\s*(?:""([^""]+)""|'([^']+)')[^{}]{0,400}?\}", RegexOptions.IgnoreCase))
        {
            var lb = Regex.Match(m.Value, @"\blabel\b[""']?\s*:\s*(?:""([^""]*)""|'([^']*)')", RegexOptions.IgnoreCase);
            Add(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, lb.Success ? (lb.Groups[1].Success ? lb.Groups[1].Value : lb.Groups[2].Value) : null);
        }
        return found;
    }

    // Código de 2-3 letras pro Castor, que só aceita ^[a-z]{2,3}$.
    static string? TopanimesLang(string label)
    {
        var l = label.ToLowerInvariant();
        if (l.Contains("portug")) return "pt";
        if (l.Contains("english")) return "en";
        if (l.Contains("espa")) return "es";
        if (l.Contains("fran")) return "fr";
        if (label.Contains("عرب")) return "ar";
        if (label.Contains("рус")) return "ru";
        if (l.Contains("türk")) return "tr";
        if (l.Contains("tiếng việt")) return "vi";
        if (label.Contains("ไทย")) return "th";
        if (l.Contains("filipino")) return "fil";
        if (l.Contains("indonesia")) return "id";
        if (l.Contains("melayu")) return "ms";
        if (label.Contains("中文")) return "zh";
        return null;
    }

    // Confere se a CDN do MP4 aceita o link com o Referer da página do player.
    static async Task<bool> TopanimesReachable(string url, string playerPage)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
            req.Headers.TryAddWithoutValidation("Referer", playerPage);
            req.Headers.TryAddWithoutValidation("Range", "bytes=0-0");
            using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var ct = res.Content.Headers.ContentType?.MediaType ?? "";
            return (res.StatusCode == HttpStatusCode.OK || res.StatusCode == HttpStatusCode.PartialContent) && ct.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    internal static async Task<object> TopanimesEpisodes(string animeUrl)
    {
        var html = await FetchHtml(animeUrl, null, "O TopAnimes");
        var episodes = TopanimesParseEpisodes(html, new Uri(animeUrl).GetLeftPart(UriPartial.Authority));
        if (episodes.Count == 0) throw new Exception("Não achei episódios nesse anime no TopAnimes.");
        var t = Regex.Match(html, @"<title>\s*Assistir\s+(.+?)\s+Online\s+em", RegexOptions.IgnoreCase);
        return new { title = t.Success ? t.Groups[1].Value.Trim() : "Anime", episodes };
    }

    internal static async Task<Resolved> TopanimesStream(string epUrl)
    {
        var html = await FetchHtml(epUrl, null, "O TopAnimes");
        Resolved? hls = null;
        (string? url, string? page) mp4 = default;
        var captions = new List<Caption>();
        var capSeen = new HashSet<string>();
        foreach (var frame in TopanimesPlayerFrames(html))
        {
            string url;
            try { url = new Uri(new Uri(epUrl), frame).AbsoluteUri; } catch { continue; }
            if (Regex.IsMatch(new Uri(url).Host, @"^(www\.)?topanimes\.org$")) continue; // aviso: leva a players externos bloqueados
            string reply;
            try { reply = await FetchHtml(url, epUrl, "O player", "application/json"); } catch { continue; }
            Resolved? found = null;
            try
            {
                using var doc = JsonDocument.Parse(reply);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("midias", out var midias) && midias.ValueKind == JsonValueKind.Array)
                {
                    if (root.TryGetProperty("legendas", out var legs) && legs.ValueKind == JsonValueKind.Array)
                        foreach (var l in legs.EnumerateArray())
                        {
                            if (l.ValueKind != JsonValueKind.Object || !l.TryGetProperty("url", out var lu) || lu.ValueKind != JsonValueKind.String) continue;
                            var luUrl = lu.GetString()!;
                            if (!Regex.IsMatch(luUrl, @"^https?://", RegexOptions.IgnoreCase) || !capSeen.Add(luUrl)) continue;
                            var label = l.TryGetProperty("label", out var ll) && ll.ValueKind == JsonValueKind.String ? ll.GetString()! : "";
                            var lang = TopanimesLang(label);
                            if (lang != null) captions.Add(new Caption { Url = luUrl, Language = lang, Name = label });
                        }
                    var best = midias.EnumerateArray()
                        .Where(m => m.ValueKind == JsonValueKind.Object && m.TryGetProperty("url", out var uu) && uu.ValueKind == JsonValueKind.String && Regex.IsMatch(uu.GetString()!, @"^https?://", RegexOptions.IgnoreCase))
                        .Select(m => (url: m.GetProperty("url").GetString()!, q: ((m.TryGetProperty("qualidade", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString() : "") ?? "").ToUpperInvariant()))
                        .OrderByDescending(x => x.q switch { "SD" => 3, "LD" => 2, "FD" => 1, _ => 0 })
                        .ToList();
                    if (best.Count > 0) found = new Resolved { StreamUrl = best[0].url, Referer = url, Format = "hls" };
                }
            }
            catch (JsonException) { }
            if (found != null) { hls ??= found; continue; }
            if (mp4.url != null) continue;
            foreach (var v in TopanimesPlayerVideos(reply))
                if (await TopanimesReachable(v.url, url)) { mp4 = (v.url, url); break; }
        }
        var pt = captions.FirstOrDefault(c => c.Language == "pt");
        if (mp4.url != null)
            return new Resolved
            {
                StreamUrl = mp4.url, Referer = mp4.page, Delivery = "DELIVERY_SERVE",
                Headers = new() { ["Referer"] = mp4.page!, ["User-Agent"] = BrowserUa },
                Captions = captions.Count > 0 ? captions : null, Subtitle = pt?.Url, CacheTag = "tap2",
            };
        if (hls != null)
        {
            hls.Headers = new() { ["Referer"] = hls.Referer!, ["User-Agent"] = BrowserUa };
            hls.Captions = captions.Count > 0 ? captions : null;
            hls.Subtitle = pt?.Url;
            hls.CacheTag = "tap2";
            return hls;
        }
        throw new Exception("Não achei um vídeo tocável neste episódio no TopAnimes.");
    }

    // ---------- AnimesDigital ----------
    // Tema próprio: anime em /anime/a/<id>, episódio em /video/a/<id> (lista em
    // "item_ep" com o número no título). O vídeo vem num iframe do próprio site
    // cujo caminho é a URL do Blogger em base64; o artigo do Blogger tem o token
    // video.g, que entrega o MP4 do googlevideo — preso ao IP de quem buscou,
    // então forçamos o relay (o Castor roda no mesmo PC).
    public static string? AnimesdigitalKind(string url)
    {
        var u = new Uri(url);
        if (!Regex.IsMatch(u.Host, @"^(www\.)?animesdigital\.org$")) return null;
        if (Regex.IsMatch(u.AbsolutePath, @"^/anime/a/[a-z0-9]+/?$", RegexOptions.IgnoreCase)) return "anime";
        if (Regex.IsMatch(u.AbsolutePath, @"^/video/a/[a-z0-9]+/?$", RegexOptions.IgnoreCase)) return "episode";
        return null;
    }

    public static List<Episode> AnimesdigitalParseEpisodes(string html, string origin)
    {
        var found = new List<Episode>();
        var seen = new HashSet<string>();
        foreach (Match m in Regex.Matches(html, @"<a href=[""']([^""']*/video/a/[a-z0-9]+/?)[""'][^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase))
        {
            string href;
            try { href = new Uri(new Uri(origin), m.Groups[1].Value).AbsoluteUri; } catch { continue; }
            if (!seen.Add(href)) continue;
            var t = Regex.Match(m.Groups[2].Value, @"class=[""']title_anime[""']>\s*([^<]+)").Groups[1].Value;
            var n = Regex.Match(t, @"epis[oó]dio\s+(\d+(?:[.,]\d+)?)", RegexOptions.IgnoreCase);
            found.Add(new Episode { Id = href, Season = 1, Number = n.Success ? double.Parse(n.Groups[1].Value.Replace(',', '.')) : found.Count + 1, Title = null });
        }
        return found.OrderBy(e => e.Number).ToList();
    }

    internal static async Task<object> AnimesdigitalEpisodes(string animeUrl)
    {
        var html = await FetchHtml(animeUrl, null, "O AnimesDigital");
        var episodes = AnimesdigitalParseEpisodes(html, new Uri(animeUrl).GetLeftPart(UriPartial.Authority));
        if (episodes.Count == 0) throw new Exception("Não achei episódios nesse anime no AnimesDigital.");
        var raw = Regex.Match(html, @"<meta property=""og:title"" content=""([^""]*)""").Groups[1].Value;
        var title = Regex.Replace(raw, @"\s*Todos Episódios.*$", "", RegexOptions.IgnoreCase).Trim();
        return new { title = title.Length > 0 ? title : PageTitle(html, "Anime"), episodes };
    }

    static async Task<string> AnimesdigitalStream(string epUrl)
    {
        var html = await FetchHtml(epUrl, null, "O AnimesDigital");
        foreach (var frame in IframeSrcs(html, epUrl)) // o base64 do caminho já sai desembrulhado
        {
            if (Regex.IsMatch(frame, @"blogger\.com/video\.g", RegexOptions.IgnoreCase)) return await BloggerStream(frame, epUrl);
            if (Regex.IsMatch(frame, @"blogspot\.com|blogger\.com", RegexOptions.IgnoreCase))
            {
                var page = await FetchHtml(frame, epUrl, "O Blogger");
                var vg = Regex.Match(page, @"https://www\.blogger\.com/video\.g\?token=[^""'\s]+", RegexOptions.IgnoreCase);
                if (vg.Success) return await BloggerStream(vg.Value, epUrl);
            }
        }
        throw new Exception("Não achei um vídeo tocável neste episódio no AnimesDigital.");
    }

    // ---------- Players do site (genérico, aprovado pelos agentes) ----------
    // Mesma análise feita à mão no TopAnimes: lista DooPlay e, no episódio, os
    // players em iframe. Cada iframe é consultado com Accept: application/json e o
    // Referer da página; o que responder JSON com mídias (midias[].url & cia.) ou
    // HTML de jwplayer/Playerjs com o arquivo vira candidato. Só vale o primeiro
    // que abrir de verdade (StreamOk) — players com CDN bloqueada são pulados.
    public static bool IsEpisodeLikeUrl(string url)
    {
        var u = new Uri(url);
        return Regex.IsMatch(u.AbsolutePath, @"/(episodio|episode)(/|-)|/ep[-_]?\d+|-(episodio|episode)-\d+", RegexOptions.IgnoreCase);
    }

    public static List<Episode> ParseDooPlayEpisodes(string html, string origin)
    {
        // A sidebar ("Ongoing Anime" &c.) lista episódios de OUTRAS séries: fica de fora.
        var side = Regex.Match(html, @"<div[^>]*id=[""']sidebar[""']", RegexOptions.IgnoreCase);
        if (side.Success) html = html[..side.Index];
        var found = new List<(double? num, string url, string? title)>();
        var seen = new HashSet<string>();
        void Add(string hrefRaw, string? text)
        {
            string href;
            try { href = new Uri(new Uri(origin), WebUtility.HtmlDecode(hrefRaw)).AbsoluteUri; } catch { return; }
            var path = new Uri(href).AbsolutePath;
            // DooPlay (/episodio/) e temas WordPress com o episódio no slug (-episode-N).
            if (!Regex.IsMatch(path, @"/(episodio|episode|episodios|episodes)(/|$)", RegexOptions.IgnoreCase) && !Regex.IsMatch(path, @"-(episodio|episode)-\d+", RegexOptions.IgnoreCase)) return;
            if (Regex.IsMatch(path, @"/feed/?$", RegexOptions.IgnoreCase)) return;
            if (!seen.Add(href)) return;
            double? num = null;
            var nm = Regex.Match(href, @"(?:episodio|episode|ep)[-_. ]?(\d+)", RegexOptions.IgnoreCase);
            if (nm.Success) num = double.Parse(nm.Groups[1].Value);
            else if (text != null) { var nt = Regex.Match(text, @"\d+"); if (nt.Success) num = double.Parse(nt.Value); }
            var title = text == null ? null : Regex.Replace(text.Trim(), @"^epis[oó]dio\s+\d+\s*[-–:]?\s*", "", RegexOptions.IgnoreCase).Trim();
            found.Add((num, href, title is { Length: > 0 } ? title : null));
        }
        // Layout DooPlay com episodiotitle (inclui <li class=...> com atributos).
        foreach (Match m in Regex.Matches(html, @"<div[^>]*class=[""'][^""']*episodiotitle[^""']*[""'][^>]*>\s*<a[^>]*href=[""']([^""']+)[""'][^>]*>([^<]*)<", RegexOptions.IgnoreCase))
            Add(m.Groups[1].Value, m.Groups[2].Value);
        if (found.Count == 0)
            foreach (Match m in Regex.Matches(html, @"<a[^>]*href=[""']([^""']+)[""'][^>]*>([^<]*)<", RegexOptions.IgnoreCase))
                Add(m.Groups[1].Value, m.Groups[2].Value);
        found = found.OrderBy(e => e.num ?? double.MaxValue).ToList();
        return found.Select((e, i) => new Episode { Id = e.url, Season = 1, Number = e.num ?? i + 1, Title = e.title }).ToList();
    }

    public static List<string> IframeSrcs(string html, string pageUrl)
    {
        var list = new List<string>();
        var seen = new HashSet<string>();
        void Push(string raw)
        {
            Uri u;
            try
            {
                u = new Uri(new Uri(pageUrl), WebUtility.HtmlDecode(raw));
                if (u.Scheme != "http" && u.Scheme != "https") return;
                // Alguns sites (AnimesDigital) escondem a URL do player em base64 no caminho.
                var b64 = u.AbsolutePath.Split('/').FirstOrDefault(p => Regex.IsMatch(p, @"^[A-Za-z0-9_+-]{16,}={0,2}$"));
                if (b64 != null)
                {
                    try
                    {
                        var pad = b64.Replace('-', '+').Replace('_', '/');
                        pad = pad.PadRight(pad.Length + (4 - pad.Length % 4) % 4, '=');
                        var dec = Encoding.UTF8.GetString(Convert.FromBase64String(pad));
                        if (Regex.IsMatch(dec, @"^https?://", RegexOptions.IgnoreCase) && Uri.TryCreate(dec, UriKind.Absolute, out var inner)) u = inner;
                    }
                    catch { }
                }
                // Desembrulha o intermediário aviso/?url=... (leva ao player de verdade).
                var wrapped = Regex.Match(u.Query, @"[?&]url=([^&]+)", RegexOptions.IgnoreCase);
                if (wrapped.Success && Uri.TryCreate(Uri.UnescapeDataString(wrapped.Groups[1].Value), UriKind.Absolute, out var wrappedUri) && (wrappedUri.Scheme == "http" || wrappedUri.Scheme == "https")) u = wrappedUri;
            }
            catch { return; }
            if (seen.Add(u.AbsoluteUri)) list.Add(u.AbsoluteUri);
        }
        foreach (Match m in Regex.Matches(html, @"<iframe[^>]*src=[""']([^""']+)[""']", RegexOptions.IgnoreCase)) Push(m.Groups[1].Value);
        // Temas WordPress (Gogoanime &c.): os players ficam em data-src, não em iframe.
        foreach (Match m in Regex.Matches(html, @"<[^>]*\bplayer-type-link\b[^>]*>", RegexOptions.IgnoreCase))
        {
            var src = Regex.Match(m.Value, @"data-src=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
            if (src.Success) Push(src.Groups[1].Value);
        }
        return list;
    }

    static bool IsMediaUrl(string s) => Regex.IsMatch(s, @"^https?://", RegexOptions.IgnoreCase)
        && (Regex.IsMatch(s, @"\.(m3u8|mp4)(\?|$)", RegexOptions.IgnoreCase) || Regex.IsMatch(s, @"googlevideo\.com/videoplayback", RegexOptions.IgnoreCase));

    // O googlevideo não tem extensão; a qualidade vem do itag (22=720p, 18=360p…).
    static readonly Dictionary<int, int> GoogleVideoHeight = new() { [18] = 360, [22] = 720, [37] = 1080, [38] = 2160, [59] = 480, [78] = 480 };
    static int GoogleVideoRank(string u)
    {
        if (!Regex.IsMatch(u, @"googlevideo\.com/videoplayback", RegexOptions.IgnoreCase)) return 0;
        var itag = Regex.Match(u, @"[?&]itag=(\d+)");
        return itag.Success && GoogleVideoHeight.TryGetValue(int.Parse(itag.Groups[1].Value), out var h) ? h : 0;
    }

    public static List<string> MediaUrlsFromJson(string json)
    {
        var found = new List<string>();
        var seen = new HashSet<string>();
        void Walk(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Object) { foreach (var p in e.EnumerateObject()) Walk(p.Value); }
            else if (e.ValueKind == JsonValueKind.Array) { foreach (var x in e.EnumerateArray()) Walk(x); }
            else if (e.ValueKind == JsonValueKind.String && e.GetString() is { } s && IsMediaUrl(s) && seen.Add(s)) found.Add(s);
        }
        try { using var doc = JsonDocument.Parse(json); Walk(doc.RootElement); } catch { }
        return found;
    }

    public static List<string> MediaUrlsFromHtml(string html)
    {
        var decoded = WebUtility.HtmlDecode(html).Replace("\\/", "/").Replace("\\u0026", "&").Replace("\\u003d", "=");
        var found = new List<string>();
        var seen = new HashSet<string>();
        void Add(string u)
        {
            u = Regex.Replace(u, @"\\+$", "").Trim();
            if (IsMediaUrl(u) && seen.Add(u)) found.Add(u);
        }
        foreach (Match m in Regex.Matches(decoded, @"[""']file[""']\s*:\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)) Add(m.Groups[1].Value);
        foreach (Match m in Regex.Matches(decoded, @"[""']?fileUrl[""']?\s*[:=]\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)) Add(m.Groups[1].Value);
        foreach (Match m in Regex.Matches(decoded, @"<(?:source|video)[^>]+src=[""']([^""']+)[""']", RegexOptions.IgnoreCase)) Add(m.Groups[1].Value);
        foreach (Match m in Regex.Matches(decoded, @"https?://[^\s""'<>\\]+?\.(?:m3u8|mp4)(?:\?[^\s""'<>\\]*)?")) Add(m.Value);
        foreach (Match m in Regex.Matches(decoded, @"https?://[^\s""'<>\\]*googlevideo\.com/videoplayback[^\s""'<>\\]*")) Add(m.Value);
        return found;
    }

    public static async Task<string?> EmbedStreamFromPage(string epUrl, bool verify)
    {
        var html = await FetchHtml(epUrl, null, "O site");
        var candidates = new List<(string url, string referer)>();
        foreach (var frame in IframeSrcs(html, epUrl).Take(8))
        {
            string reply;
            try { reply = await FetchHtml(frame, epUrl, "O player", "application/json", 12_000); } catch { continue; }
            var trimmed = reply.TrimStart();
            var fromPlayer = trimmed.StartsWith("{") || trimmed.StartsWith("[") ? MediaUrlsFromJson(reply) : MediaUrlsFromHtml(reply);
            // Página do Blogger (artigo blogspot): o vídeo vem do token video.g.
            var vg = Regex.Match(reply, @"https://www\.blogger\.com/video\.g\?token=[^""'\s]+", RegexOptions.IgnoreCase);
            if (vg.Success) { try { fromPlayer.Insert(0, await BloggerStream(vg.Value, epUrl)); } catch { } }
            foreach (var c in fromPlayer.OrderByDescending(GoogleVideoRank).Take(4)) candidates.Add((c, frame)); // melhor itag primeiro
        }
        foreach (var c in MediaUrlsFromHtml(html).OrderByDescending(GoogleVideoRank).Take(4)) candidates.Add((c, epUrl));
        foreach (var (url, referer) in candidates.DistinctBy(c => c.url))
            if (!verify || await SiteAgents.StreamOk(url, referer)) return url;
        return null;
    }

    internal static async Task<object> EmbedEpisodes(string pageUrl)
    {
        var u = new Uri(pageUrl);
        var html = await FetchHtml(pageUrl, null, "O site");
        var origin = u.GetLeftPart(UriPartial.Authority);
        var byId = new Dictionary<string, Episode>();
        void Add(string h) { foreach (var e in ParseDooPlayEpisodes(h, origin)) if (!byId.ContainsKey(e.Id)) byId[e.Id] = e; }
        Add(html);
        // Listas paginadas (Gogoanime &c.): /page/N da mesma categoria, até 25 páginas.
        var basePath = Regex.Replace(u.AbsolutePath, @"/page/\d+/?$", "/");
        var pages = Regex.Matches(html, @"href=[""']([^""']+)[""']").Select(m =>
        {
            try
            {
                var p = new Uri(new Uri(origin), WebUtility.HtmlDecode(m.Groups[1].Value));
                return p.GetLeftPart(UriPartial.Authority) == origin && p.AbsolutePath.StartsWith(basePath + "page/")
                    ? (int?)int.Parse(Regex.Match(p.AbsolutePath, @"/page/(\d+)").Groups[1].Value) : null;
            }
            catch { return null; }
        }).Where(n => n > 1).Distinct().OrderBy(n => n).Take(25).ToList();
        foreach (var p in pages) { try { Add(await FetchHtml($"{origin}{basePath}page/{p}/", null, "O site")); } catch { } }
        var episodes = byId.Values.OrderBy(e => e.Number).ToList();
        if (episodes.Count == 0) throw new Exception("Não achei episódios nessa página.");
        var t = Regex.Match(html, @"<title>\s*Assistir\s+(.+?)\s+Online\s+em", RegexOptions.IgnoreCase);
        var title = t.Success ? t.Groups[1].Value.Trim() : PageTitle(html, "Anime");
        var sn = Regex.Match(html, @"<meta property=""og:site_name"" content=""([^""]*)""").Groups[1].Value.Trim();
        if (sn.Length > 0) title = Regex.Replace(title, @"\s*[-–|]\s*" + Regex.Escape(sn) + @"\s*$", "", RegexOptions.IgnoreCase).Trim();
        title = Regex.Replace(title, @"\s+Archives$", "", RegexOptions.IgnoreCase).Trim(); // "Re:Monster Archives" (Gogoanime)
        return new { title = title.Length > 0 ? title : "Anime", episodes };
    }

    // ---------- Links diretos (sites aprovados pelo agente) ----------
    public static bool IsDirectVideo(string url)
    {
        var u = new Uri(url);
        return Regex.IsMatch(u.Host, @"^(www\.)?od\.lk$") || Regex.IsMatch(u.AbsolutePath, @"\.(mp4|m4v|mkv|webm|mov|avi|ts|m3u8|mpd)$", RegexOptions.IgnoreCase);
    }

    public static List<Episode> ParseDirectLinks(string html, string origin)
    {
        var found = new List<Episode>();
        var seen = new HashSet<string>();
        foreach (Match m in Regex.Matches(html, @"<a\b[^>]*href=[""']([^""']+)[""'][^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase))
        {
            string href;
            try { href = new Uri(new Uri(origin), m.Groups[1].Value).AbsoluteUri; } catch { continue; }
            if (!IsDirectVideo(href) || !seen.Add(href)) continue;
            var text = Regex.Replace(m.Groups[2].Value, @"<[^>]*>", " ").Trim();
            double? number = null;
            var nm = Regex.Match(href, @"(?<![a-z])(?:episodio|episode|ep)[-_. ]?(\d+)", RegexOptions.IgnoreCase);
            if (nm.Success) number = double.Parse(nm.Groups[1].Value);
            else { var nt = Regex.Match(text, @"\d+"); if (nt.Success) number = double.Parse(nt.Value); }
            var title = Regex.Replace(text, @"^epis[oó]dio\s+\d+\s*[-–:]?\s*", "", RegexOptions.IgnoreCase).Trim();
            found.Add(new Episode { Id = href, Season = 1, Number = number ?? found.Count + 1, Title = title.Length > 0 ? title : null });
        }
        return found;
    }

    static async Task<object> DirectEpisodes(string name, string pageUrl)
    {
        var html = await FetchHtml(pageUrl, null, name);
        var episodes = ParseDirectLinks(html, new Uri(pageUrl).GetLeftPart(UriPartial.Authority));
        if (episodes.Count == 0) throw new Exception($"Não achei links de vídeo nessa página no {name}.");
        return new { title = PageTitle(html, name), episodes };
    }

    // ---------- resolveLink ----------
    public static async Task<Resolved> ResolveLink(string link, string? episode, string? audio)
    {
        var animeId = AnimefireAnimeId(link);
        var wp = WpSite(link);
        var ifp = IfProject(link);
        if (animeId != null)
        {
            if (episode == null) return new Resolved { Choose = await AnimefireEpisodes(animeId) };
            if (!Regex.IsMatch(episode, @"^[A-Za-z0-9_-]{1,64}$")) throw new HttpErr(400, "Episódio inválido.");
            return new Resolved { StreamUrl = await AnimefireStream(episode, audio), Referer = "https://animefire.one/", Format = "hls" };
        }
        if (wp != null && wp.Value.type == "anime")
        {
            if (episode == null) return new Resolved { Choose = await WpEpisodes(wp.Value.name, wp.Value.origin, link) };
            var epUrl = ParseLink(episode);
            if (epUrl == null || WpSite(epUrl)?.type != "episode") throw new HttpErr(400, "Episódio inválido.");
            return new Resolved { StreamUrl = await WpStream(wp.Value.name, epUrl), Delivery = "DELIVERY_SERVE", Referer = epUrl };
        }
        if (wp != null && wp.Value.type == "episode")
            return new Resolved { StreamUrl = await WpStream(wp.Value.name, link), Delivery = "DELIVERY_SERVE", Referer = link };
        if (ifp != null)
        {
            if (episode == null) return new Resolved { Choose = await IfEpisodes(link) };
            var odUrl = ParseLink(episode);
            if (odUrl == null || !Regex.IsMatch(new Uri(odUrl).Host, @"^(www\.)?od\.lk$")) throw new HttpErr(400, "Episódio inválido.");
            return new Resolved { StreamUrl = odUrl, Referer = "https://infinitefansub.com/" };
        }
        var tap = TopanimesKind(link);
        if (tap == "anime")
        {
            if (episode == null) return new Resolved { Choose = await TopanimesEpisodes(link) };
            var tapEp = ParseLink(episode);
            if (tapEp == null || TopanimesKind(tapEp) != "episode") throw new HttpErr(400, "Episódio inválido.");
            return await TopanimesStream(tapEp);
        }
        if (tap == "episode")
            return await TopanimesStream(link);
        var ad = AnimesdigitalKind(link);
        if (ad == "anime")
        {
            if (episode == null) return new Resolved { Choose = await AnimesdigitalEpisodes(link) };
            var adEp = ParseLink(episode);
            if (adEp == null || AnimesdigitalKind(adEp) != "episode") throw new HttpErr(400, "Episódio inválido.");
            return new Resolved { StreamUrl = await AnimesdigitalStream(adEp), Delivery = "DELIVERY_SERVE", Referer = adEp };
        }
        if (ad == "episode")
            return new Resolved { StreamUrl = await AnimesdigitalStream(link), Delivery = "DELIVERY_SERVE", Referer = link };
        var learned = Sites?.ForHost(new Uri(link).Host);
        if (learned is { Kind: "players" })
        {
            var epLink = episode != null ? ParseLink(episode) : null;
            if (episode != null && (epLink == null || SiteStore.NormalHost(new Uri(epLink).Host) != learned.Host)) throw new HttpErr(400, "Episódio inválido.");
            if (epLink == null && !IsEpisodeLikeUrl(link)) return new Resolved { Choose = await EmbedEpisodes(link) };
            var page = epLink ?? link;
            var stream = await EmbedStreamFromPage(page, verify: true) ?? throw new Exception("Não achei um vídeo tocável neste episódio.");
            // googlevideo prende o link ao IP de quem buscou: o Castor precisa do relay.
            return new Resolved { StreamUrl = stream, Referer = page, Format = Regex.IsMatch(stream, @"\.m3u8(\?|$)", RegexOptions.IgnoreCase) ? "hls" : null, Delivery = Regex.IsMatch(stream, @"googlevideo\.com/", RegexOptions.IgnoreCase) ? "DELIVERY_SERVE" : null };
        }
        if (learned is { Kind: "direct" })
        {
            if (episode == null) return new Resolved { Choose = await DirectEpisodes(learned.Name, link) };
            var dUrl = ParseLink(episode);
            if (dUrl == null || !IsDirectVideo(dUrl)) throw new HttpErr(400, "Episódio inválido.");
            return new Resolved { StreamUrl = dUrl, Referer = link };
        }
        var host = new Uri(link).Host;
        if (Regex.IsMatch(host, @"^(www\.)?animefire\.one$")) throw new HttpErr(400, "No AnimeFire, cole o link de um anime (a página com a lista de episódios).");
        if (WpSites.Any(s => s.host.IsMatch(host))) throw new HttpErr(400, "Cole o link de um anime ou de um episódio desse site.");
        if (Regex.IsMatch(host, @"^(www\.)?infinitefansub\.com$")) throw new HttpErr(400, "No Infinite Fansub, cole o link de um projeto (a página com os episódios).");
        if (Regex.IsMatch(host, @"^(www\.)?topanimes\.org$")) throw new HttpErr(400, "No TopAnimes, cole o link de um anime (a página com a lista de episódios) ou de um episódio.");
        if (Regex.IsMatch(host, @"^(www\.)?animesdigital\.org$")) throw new HttpErr(400, "No AnimesDigital, cole o link de um anime (a página com a lista de episódios) ou de um episódio.");
        var sf = SourceFor(link);
        var streamUrl = sf.GetType().GetProperty("stream") != null ? link : null;
        if (streamUrl == null && Sites != null)
        {
            // Site desconhecido: os agentes avaliam na hora. Aprovando o acesso aos
            // episódios, o site entra na lista e o link resolve como os nativos.
            try
            {
                var probe = await SiteAgents.Probe(link, Sites);
                if (probe.Ok && Sites.ForHost(host) != null) return await ResolveLink(link, episode, audio);
            }
            catch { }
        }
        return new Resolved { StreamUrl = streamUrl };
    }

    public static string CacheKeyFor(string link, string? episode, bool fast, string? audio, int quality = 1080, string? engine = null, string? cacheTag = null)
    {
        var leg = audio == "legendado" ? "|legendado" : "";
        var tag = string.IsNullOrEmpty(cacheTag) ? "" : $"|{cacheTag}";
        var input = $"{link}|{episode ?? ""}|{(fast ? 1 : 0)}{leg}{(quality == 1080 ? "" : $"|{quality}")}{tag}"; // 1080p é o padrão e também mantém a chave antiga
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant()[..32] + (engine == "esrgan" ? "-r" : "");
    }
}