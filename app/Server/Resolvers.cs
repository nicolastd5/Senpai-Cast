using System.Collections.Concurrent;
using System.Diagnostics;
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

// O que um player de site aprovado pelos agentes entrega: a URL do vídeo, a
// página que a CDN exige no Referer (a do player, não a do episódio), se sem
// Referer não abre (a TV precisa do relay do Castor) e as legendas do player.
sealed class EmbeddedStream
{
    public string Url { get; set; } = "";
    public string Referer { get; set; } = "";
    public bool NeedsReferer { get; set; }
    public List<Caption>? Captions { get; set; }
    public string? Subtitle { get; set; }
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
    // DooPlay. Antes os players vinham prontos no HTML do episódio (source-player-N);
    // desde dez/2026 o site os esconde atrás de um "protetor": botões .tap-open
    // (servidores) + nonce no script; admin-ajax (action=tap_secure_issue) emite um
    // link que leva a metilinksemvoce.site → bridge.php → topanimeshd.php?token=...
    // (página com timer de ~30s); o unlock devolve topanimes.org/player.php?id=...,
    // que tem o iframe do player de verdade. O 1º servidor (Zuplay) é HTML com
    // jwplayer: MP4 progressivo do episódio INTEIRO em 1080p; a CDN dele (Akamai)
    // só abre com Referer + Sec-Fetch-Dest: video, então o stream vai com esses
    // headers pro Castor (que serve a TV). O 2º (Vidstreaming) devolve JSON com as
    // faixas HLS (SD=720p, LD=540p, FD=360p) e as legendas WebVTT em vários idiomas
    // quando chamado com Accept: application/json e o Referer da página do player.
    // É o plano B quando o MP4 não abre. Os demais (aviso/?url=) levam a players
    // externos bloqueados. O layout antigo (iframes direto no HTML) segue aceito.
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

    // Dados do "protetor" no HTML do episódio: id do episódio, nonce do
    // tap_secure_issue, números dos servidores (.tap-open data-num) e o
    // admin-ajax que emite o link (o fetch aparece no mesmo script).
    public static (string episode, string nonce, List<string> nums, string ajaxUrl)? ProtectorAccess(string html, string pageUrl)
    {
        var block = Regex.Match(html, @"\{[^{}]{0,400}\baction\s*:\s*[""']tap_secure_issue[""'][^{}]{0,400}\}");
        if (!block.Success) return null;
        var ep = Regex.Match(block.Value, @"\bepisode\s*:\s*[""'](\d+)[""']");
        var nonce = Regex.Match(block.Value, @"\bnonce\s*:\s*[""']([^""']+)[""']");
        if (!ep.Success || !nonce.Success) return null;
        var nums = new List<string>();
        foreach (Match b in Regex.Matches(html, @"<button\b[^>]*>", RegexOptions.IgnoreCase))
        {
            if (!Regex.IsMatch(b.Value, @"\btap-open\b")) continue;
            var n = Regex.Match(b.Value, @"\bdata-num=[""'](\d+)[""']", RegexOptions.IgnoreCase);
            if (n.Success && !nums.Contains(n.Groups[1].Value)) nums.Add(n.Groups[1].Value);
        }
        if (nums.Count == 0) nums.Add("1");
        var ajaxUrl = new Uri(new Uri(pageUrl), "/wp-admin/admin-ajax.php").AbsoluteUri;
        var start = block.Index + block.Length;
        var after = html.Substring(start, Math.Min(1200, html.Length - start));
        var fm = Regex.Match(after, @"fetch\(\s*[""']([^""']+)[""']");
        if (fm.Success)
        {
            var raw = fm.Groups[1].Value.Replace("\\/", "/");
            if (Uri.TryCreate(new Uri(pageUrl), raw, out var pu) && (pu.Scheme == "http" || pu.Scheme == "https") && Regex.IsMatch(pu.AbsolutePath, @"\.php$|admin-ajax", RegexOptions.IgnoreCase))
                ajaxUrl = pu.AbsoluteUri;
        }
        return (ep.Groups[1].Value, nonce.Groups[1].Value, nums, ajaxUrl);
    }

    static async Task<(HttpStatusCode status, string? location, string body)> TapHttp(HttpClient http, string url, string? referer, string accept = "text/html", HttpMethod? method = null, string? form = null, string? origin = null, int timeoutMs = 20_000)
    {
        using var req = new HttpRequestMessage(method ?? HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
        req.Headers.TryAddWithoutValidation("Accept", accept);
        if (referer != null) req.Headers.TryAddWithoutValidation("Referer", referer);
        if (form != null)
        {
            req.Content = new StringContent(form, Encoding.UTF8, "application/x-www-form-urlencoded");
            if (origin != null) req.Headers.TryAddWithoutValidation("Origin", origin);
        }
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs));
        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        var location = res.Headers.Location?.ToString();
        var body = await res.Content.ReadAsStringAsync(cts.Token);
        return (res.StatusCode, location, body);
    }

    // Passa pelo "protetor" de um servidor: emite o link (admin-ajax), segue a
    // página "Preparando player..." (destination/bridge.php), espera o timer do
    // topanimeshd.php (425 + wait) e devolve a URL do player.php.
    static async Task<string?> ProtectorProtect(string epUrl, string episode, string nonce, string ajaxUrl, string num, Action<string>? progress = null)
    {
        try
        {
            // Cookies por fluxo (o PHPSESSID do timer fica no domínio do protetor).
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var origin = new Uri(epUrl).GetLeftPart(UriPartial.Authority);
            var form = $"action=tap_secure_issue&episode={Uri.EscapeDataString(episode)}&num={Uri.EscapeDataString(num)}&nonce={Uri.EscapeDataString(nonce)}";
            var issued = await TapHttp(http, ajaxUrl, epUrl, "application/json", HttpMethod.Post, form, origin);
            if ((int)issued.status < 200 || (int)issued.status >= 300) return null;
            string? prot = null;
            try
            {
                using var doc = JsonDocument.Parse(issued.body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True &&
                    doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                    data.TryGetProperty("url", out var uu) && uu.ValueKind == JsonValueKind.String)
                    prot = uu.GetString();
            }
            catch (JsonException) { }
            if (prot == null || !Regex.IsMatch(prot, @"^https?://", RegexOptions.IgnoreCase)) return null;

            var page = await TapHttp(http, prot, epUrl);
            var dest = Regex.Match(page.body, @"var\s+destination\s*=\s*[""']([^""']+)[""']");
            if (!dest.Success) return null;
            var bridge = new Uri(new Uri(prot), WebUtility.HtmlDecode(dest.Groups[1].Value)).AbsoluteUri;

            var hop = await TapHttp(http, bridge, prot);
            string? finalUrl = null;
            if ((int)hop.status is >= 300 and < 400 && hop.location != null)
                finalUrl = new Uri(new Uri(bridge), hop.location).AbsoluteUri;
            else
            {
                var meta = Regex.Match(hop.body, @"http-equiv=[""']refresh[""'][^>]*content=[""'][^""']*url=([^""';]+)", RegexOptions.IgnoreCase);
                if (meta.Success) finalUrl = new Uri(new Uri(bridge), WebUtility.HtmlDecode(meta.Groups[1].Value)).AbsoluteUri;
            }
            if (finalUrl == null || !Regex.IsMatch(finalUrl, @"^https?://", RegexOptions.IgnoreCase)) return null;

            await TapHttp(http, finalUrl, bridge);

            var unlockUrl = finalUrl + (finalUrl.Contains('?') ? "&" : "?") + "unlock=1";
            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (DateTime.UtcNow < deadline)
            {
                var r = await TapHttp(http, unlockUrl, finalUrl, "application/json");
                if ((int)r.status is >= 200 and < 300)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(r.body);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                            doc.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True &&
                            doc.RootElement.TryGetProperty("proplayer", out var pp) && pp.ValueKind == JsonValueKind.String)
                        {
                            var pl = pp.GetString();
                            if (pl != null && Regex.IsMatch(pl, @"^https?://", RegexOptions.IgnoreCase)) return pl;
                        }
                    }
                    catch (JsonException) { }
                    return null;
                }
                if ((int)r.status == 425)
                {
                    var rawWait = 3.0;
                    try
                    {
                        using var doc = JsonDocument.Parse(r.body);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                            doc.RootElement.TryGetProperty("wait", out var w) && w.ValueKind == JsonValueKind.Number)
                            rawWait = w.GetDouble();
                    }
                    catch (JsonException) { }
                    if (rawWait <= 0) return null;
                    progress?.Invoke($"Aguardando o protetor liberar o player… {Math.Max(1, (int)Math.Round(rawWait))}s");
                    await Task.Delay(Math.Clamp((int)Math.Ceiling(rawWait), 1, 5) * 1000);
                    continue;
                }
                return null;
            }
            return null;
        }
        catch { return null; }
    }

    // player.php?id=... tem o iframe do player de verdade; busca a resposta do
    // player (JSON com mídias/legendas ou HTML com jwplayer).
    static async Task<(string playerUrl, string referer, string reply)?> ProtectorPlayerReply(string proplayer)
    {
        try
        {
            var page = await FetchHtml(proplayer, null, "O player");
            var playerUrl = IframeSrcs(page, proplayer).FirstOrDefault();
            if (playerUrl == null) return null;
            var reply = await FetchHtml(playerUrl, proplayer, "O player", "application/json");
            return (playerUrl, proplayer, reply);
        }
        catch { return null; }
    }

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
        if (Regex.IsMatch(l, @"^(pt|por)\b")) return "pt";
        if (Regex.IsMatch(l, @"^(en|eng)\b")) return "en";
        if (Regex.IsMatch(l, @"^(es|spa)\b")) return "es";
        if (Regex.IsMatch(l, @"^(fr|fre|fra)\b")) return "fr";
        if (Regex.IsMatch(l, @"^(id|ind)\b")) return "id";
        if (Regex.IsMatch(l, @"^(fil|tl)\b")) return "fil";
        if (Regex.IsMatch(l, @"^(zh|chi|zho)\b")) return "zh";
        if (Regex.IsMatch(l, @"^(ar|ara)\b")) return "ar";
        if (Regex.IsMatch(l, @"^(ru|rus)\b")) return "ru";
        if (Regex.IsMatch(l, @"^(tr|tur)\b")) return "tr";
        if (Regex.IsMatch(l, @"^(vi|vie)\b")) return "vi";
        if (Regex.IsMatch(l, @"^(th|tha)\b")) return "th";
        if (Regex.IsMatch(l, @"^(ms|may)\b")) return "ms";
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
    // A Akamai (cdn1-img.png.booonceivu.shop) também exige Sec-Fetch-Dest: video + Sec-Fetch-Mode — sem eles, 403.
    static async Task<bool> TopanimesReachable(string url, string playerPage)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
            req.Headers.TryAddWithoutValidation("Referer", playerPage);
            req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "video");
            req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "no-cors");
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

    internal static async Task<Resolved> TopanimesStream(string epUrl, Action<string>? progress = null)
    {
        progress?.Invoke("Abrindo a página do episódio no TopAnimes…");
        var html = await FetchHtml(epUrl, null, "O TopAnimes");
        Resolved? hls = null;
        (string? url, string? page) mp4 = default;
        var captions = new List<Caption>();
        var capSeen = new HashSet<string>();

        var players = new List<(string playerUrl, string referer, string reply)>();
        var access = ProtectorAccess(html, epUrl);
        if (access != null)
        {
            var a = access.Value;
            progress?.Invoke("Passando pelo protetor do TopAnimes…");
            // O timer do protetor é ~30s por servidor: emite e espera todos em paralelo.
            var unlocked = await Task.WhenAll(a.nums.Select(num => ProtectorProtect(epUrl, a.episode, a.nonce, a.ajaxUrl, num, progress)));
            progress?.Invoke("Abrindo o player do TopAnimes…");
            var replies = await Task.WhenAll(unlocked.Where(p => p != null).Select(p => ProtectorPlayerReply(p!)));
            foreach (var r in replies) if (r != null) players.Add(r.Value);
        }
        else
        {
            foreach (var frame in TopanimesPlayerFrames(html))
            {
                if (!Uri.TryCreate(new Uri(epUrl), frame, out var pu)) continue;
                var url = pu.AbsoluteUri;
                if (Regex.IsMatch(pu.Host, @"^(www\.)?topanimes\.org$", RegexOptions.IgnoreCase)) continue; // aviso: leva a players externos bloqueados
                try
                {
                    var reply = await FetchHtml(url, epUrl, "O player", "application/json");
                    players.Add((url, url, reply));
                }
                catch { }
            }
        }

        foreach (var (url, referer, reply) in players)
        {
            var treated = false;
            try
            {
                using var doc = JsonDocument.Parse(reply);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("midias", out var midias) && midias.ValueKind == JsonValueKind.Array)
                {
                    treated = true;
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
                    if (hls == null && best.Count > 0) hls = new Resolved { StreamUrl = best[0].url, Referer = url, Format = "hls" };
                }
            }
            catch (JsonException) { }
            if (treated) continue;
            if (mp4.url != null) continue;
            foreach (var v in TopanimesPlayerVideos(reply))
            {
                progress?.Invoke($"Conferindo o vídeo{(v.label != null ? $" em {v.label}" : "")}…");
                if (await TopanimesReachable(v.url, referer)) { mp4 = (v.url, referer); break; }
            }
        }
        var pt = captions.FirstOrDefault(c => c.Language == "pt");
        // O MP4 1080p do 1º servidor já vem com legenda PT-BR embutida (hardsub):
        // queimar a VTT do 2º servidor por cima duplicaria a legenda. Ela vale só
        // pro HLS do 2º servidor, que é o vídeo cru. tap4 invalida o cache antigo.
        if (mp4.url != null)
            return new Resolved
            {
                StreamUrl = mp4.url, Referer = mp4.page, Delivery = "DELIVERY_SERVE",
                Headers = new() { ["Referer"] = mp4.page!, ["User-Agent"] = BrowserUa, ["Sec-Fetch-Dest"] = "video", ["Sec-Fetch-Mode"] = "no-cors" },
                CacheTag = "tap4",
            };
        if (hls != null)
        {
            progress?.Invoke("O MP4 não abriu; usando o HLS (plano B)…");
            hls.Headers = new() { ["Referer"] = hls.Referer!, ["User-Agent"] = BrowserUa, ["Sec-Fetch-Dest"] = "video", ["Sec-Fetch-Mode"] = "no-cors" };
            hls.Captions = captions.Count > 0 ? captions : null;
            hls.Subtitle = pt?.Url;
            hls.CacheTag = "tap4";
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
            found.Add(new Episode { Id = href, Season = 1, Number = n.Success ? double.Parse(n.Groups[1].Value.Replace(',', '.'), System.Globalization.CultureInfo.InvariantCulture) : found.Count + 1, Title = null });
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
        // Temporadas (tema meusanimes/DooPlay): cada bloco tem <span class="se-t...">N</span>.
        var seasons = Regex.Matches(html, @"<span[^>]*class=[""'][^""']*\bse-t\b[^""']*[""'][^>]*>\s*(\d+)\s*</span>", RegexOptions.IgnoreCase)
            .Select(m => (pos: m.Index, n: int.Parse(m.Groups[1].Value))).ToList();
        int SeasonAt(int pos) { var s = 1; foreach (var x in seasons) { if (x.pos <= pos) s = x.n; else break; } return s; }
        var found = new List<(int season, double? num, string url, string? title)>();
        var seen = new HashSet<string>();
        void Add(int pos, string hrefRaw, string? text)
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
            found.Add((SeasonAt(pos), num, href, title is { Length: > 0 } ? title : null));
        }
        // Layout DooPlay com episodiotitle (inclui <li class=...> com atributos).
        foreach (Match m in Regex.Matches(html, @"<div[^>]*class=[""'][^""']*episodiotitle[^""']*[""'][^>]*>\s*<a[^>]*href=[""']([^""']+)[""'][^>]*>([^<]*)<", RegexOptions.IgnoreCase))
            Add(m.Index, m.Groups[1].Value, m.Groups[2].Value);
        if (found.Count == 0)
            foreach (Match m in Regex.Matches(html, @"<a[^>]*href=[""']([^""']+)[""'][^>]*>([^<]*)<", RegexOptions.IgnoreCase))
                Add(m.Index, m.Groups[1].Value, m.Groups[2].Value);
        found = found.OrderBy(e => e.season).ThenBy(e => e.num ?? double.MaxValue).ToList();
        return found.Select((e, i) => new Episode { Id = e.url, Season = e.season, Number = e.num ?? i + 1, Title = e.title }).ToList();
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
        foreach (Match m in Regex.Matches(html, @"<iframe\b[^>]*>", RegexOptions.IgnoreCase))
        {
            var tag = m.Value;
            foreach (Match a in Regex.Matches(tag, @"\b(?:src|data-src|data-litespeed-src)=[""']([^""']+)[""']", RegexOptions.IgnoreCase)) Push(a.Groups[1].Value);
            // Temas com iframe preguiçoso em base64 (animestream): data-csg="<base64 do iframe>".
            var csg = Regex.Match(tag, @"\bdata-csg=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
            if (csg.Success)
            {
                try
                {
                    var pad = csg.Groups[1].Value.Replace('-', '+').Replace('_', '/');
                    pad = pad.PadRight(pad.Length + (4 - pad.Length % 4) % 4, '=');
                    var dec = Encoding.UTF8.GetString(Convert.FromBase64String(pad));
                    var inner = Regex.Match(dec, @"<iframe[^>]*\b(?:src|data-src)=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
                    if (inner.Success) Push(inner.Groups[1].Value);
                }
                catch { }
            }
        }
        // Temas WordPress (Gogoanime &c.): os players ficam em data-src, não em iframe.
        foreach (Match m in Regex.Matches(html, @"<[^>]*\bplayer-type-link\b[^>]*>", RegexOptions.IgnoreCase))
        {
            var src = Regex.Match(m.Value, @"data-src=[""']([^""']+)[""']", RegexOptions.IgnoreCase);
            if (src.Success) Push(src.Groups[1].Value);
        }
        return list;
    }

    // Dailymotion: sites (donghua em geral) põem o player num iframe geo.dailymotion.com
    // (?video=ID), num <script data-video="ID"> ou num iframe com data-player-config-url.
    public static List<string> DailymotionIds(string html)
    {
        var ids = new List<string>();
        var seen = new HashSet<string>();
        void Add(string? id)
        {
            var v = (id ?? "").Trim();
            if (Regex.IsMatch(v, @"^[A-Za-z0-9]{4,}\z") && seen.Add(v)) ids.Add(v);
        }
        void Scan(string text)
        {
            var decoded = WebUtility.HtmlDecode(text);
            foreach (Match m in Regex.Matches(decoded, @"(?:geo\.)?dailymotion\.com/player/[\w.-]+\.html\?[^""'\s<>]*?\bvideo=([A-Za-z0-9]+)", RegexOptions.IgnoreCase)) Add(m.Groups[1].Value);
            foreach (Match m in Regex.Matches(decoded, @"dailymotion\.com/embed/video/([A-Za-z0-9]+)", RegexOptions.IgnoreCase)) Add(m.Groups[1].Value);
            foreach (Match m in Regex.Matches(decoded, @"<script\b[^>]*dailymotion[^>]*>", RegexOptions.IgnoreCase))
            {
                var v = Regex.Match(m.Value, @"\bdata-video=[""']([A-Za-z0-9]+)[""']", RegexOptions.IgnoreCase);
                if (v.Success) Add(v.Groups[1].Value);
            }
            foreach (Match m in Regex.Matches(decoded, @"\bdata-csg=[""']([^""']+)[""']", RegexOptions.IgnoreCase))
            {
                try
                {
                    var pad = m.Groups[1].Value.Replace('-', '+').Replace('_', '/');
                    pad = pad.PadRight(pad.Length + (4 - pad.Length % 4) % 4, '=');
                    Scan(Encoding.UTF8.GetString(Convert.FromBase64String(pad)));
                }
                catch { }
            }
        }
        Scan(html);
        return ids;
    }

    public static List<string> DailymotionConfigUrls(string html, string pageUrl)
    {
        var urls = new List<string>();
        var seen = new HashSet<string>();
        foreach (Match m in Regex.Matches(html, @"<iframe\b[^>]*\bdata-player-config-url=[""']([^""']+)[""']", RegexOptions.IgnoreCase))
        {
            try
            {
                var u = new Uri(new Uri(pageUrl), WebUtility.HtmlDecode(m.Groups[1].Value));
                if ((u.Scheme == "http" || u.Scheme == "https") && seen.Add(u.AbsoluteUri)) urls.Add(u.AbsoluteUri);
            }
            catch { }
        }
        return urls;
    }

    // ---------- Dailymotion (players geo.dailymotion.com dos sites de donghua) ----------
    // O manifesto master (cdndirector.dailymotion.com) é barrado pra Node/ffmpeg
    // (Cloudflare por TLS), mas abre no curl; as variantes/faixas em dmcdn.net
    // abrem normalmente. Então buscamos o master pelo curl e servimos em
    // /api/dm/<id>.m3u8 no próprio PC (o Castor e o ffmpeg leem do localhost).
    static readonly ConcurrentDictionary<string, (string text, DateTime at)> DmPlaylists = new();
    static readonly ConcurrentDictionary<string, (string url, DateTime at)> DmSubs = new();
    public static string ProxyBase { get; set; } = "http://127.0.0.1:8090";

    static async Task<string> CurlText(string url, string? referer)
    {
        var psi = new ProcessStartInfo("curl") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("-sS"); psi.ArgumentList.Add("--max-time"); psi.ArgumentList.Add("20");
        psi.ArgumentList.Add("-A"); psi.ArgumentList.Add(BrowserUa);
        if (referer != null) { psi.ArgumentList.Add("-e"); psi.ArgumentList.Add(referer); }
        psi.ArgumentList.Add(url);
        using var p = Process.Start(psi) ?? throw new Exception("curl não iniciou.");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try { await p.WaitForExitAsync(cts.Token); }
        catch { try { p.Kill(true); } catch { } throw new Exception("curl demorou demais."); }
        var text = await stdout;
        if (p.ExitCode != 0)
        {
            var e = (await stderr).Trim();
            throw new Exception(e.Length > 0 ? e : $"curl saiu com {p.ExitCode}.");
        }
        return text;
    }

    static async Task<string?> DailymotionMeta(string id)
    {
        if (!Regex.IsMatch(id, @"^[A-Za-z0-9]+\z")) return null;
        try { return await FetchHtml($"https://www.dailymotion.com/player/metadata/video/{id}", null, "O Dailymotion", "application/json", 15_000); }
        catch { return null; }
    }

    static string? DailymotionMaster(string metaText)
    {
        try
        {
            using var doc = JsonDocument.Parse(metaText);
            if (!doc.RootElement.TryGetProperty("qualities", out var q) || !q.TryGetProperty("auto", out var auto)) return null;
            var master = auto.ValueKind == JsonValueKind.Array && auto.GetArrayLength() > 0
                ? (auto[0].TryGetProperty("url", out var u) ? u.GetString() : null)
                : auto.ValueKind == JsonValueKind.Object && auto.TryGetProperty("url", out var u2) ? u2.GetString() : null;
            return master != null && Regex.IsMatch(master, @"^https?://", RegexOptions.IgnoreCase) ? master : null;
        }
        catch { return null; }
    }

    public static async Task<string?> DailymotionPlaylist(string id)
    {
        if (!Regex.IsMatch(id, @"^[A-Za-z0-9]+\z")) return null;
        if (DmPlaylists.TryGetValue(id, out var hit) && DateTime.UtcNow - hit.at < TimeSpan.FromMinutes(5)) return hit.text;
        try
        {
            var metaText = await DailymotionMeta(id);
            var master = metaText == null ? null : DailymotionMaster(metaText);
            if (master == null) return null;
            var text = await CurlText(master, "https://www.dailymotion.com/");
            if (!text.StartsWith("#EXTM3U")) return null;
            DmPlaylists[id] = (text, DateTime.UtcNow);
            return text;
        }
        catch { return null; }
    }

    // As legendas do Dailymotion vêm em SRT; o Castor espera WebVTT.
    public static string SrtToVtt(string srt)
    {
        var body = srt.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
        body = Regex.Replace(body, @"(\d{2}:\d{2}:\d{2}),(\d{3})", "$1.$2").Trim();
        return "WEBVTT\n\n" + body + "\n";
    }

    public static async Task<string?> DailymotionSubtitle(string token)
    {
        if (!DmSubs.TryGetValue(token, out var item) || DateTime.UtcNow - item.at > TimeSpan.FromMinutes(30)) return null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var req = new HttpRequestMessage(HttpMethod.Get, item.url);
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUa);
            using var res = await Http.SendAsync(req, cts.Token);
            if (!res.IsSuccessStatusCode) return null;
            // O Dailymotion manda "charset=utf8" (sem hífen), que o .NET não reconhece.
            var bytes = await res.Content.ReadAsByteArrayAsync(cts.Token);
            var text = Encoding.UTF8.GetString(bytes);
            return text.StartsWith("WEBVTT") ? text : SrtToVtt(text);
        }
        catch { return null; }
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

    // Fontes rotuladas de um player (HTML): jwplayer com file+label (o rótulo
    // "1080p" vem aqui), var V="..." (a fonte que o TopAnimes usava), fileUrl=,
    // <video src> e URLs .mp4/.m3u8/googlevideo soltas.
    public static List<(string url, string? label)> PlayerSourcesFromHtml(string html)
    {
        var decoded = WebUtility.HtmlDecode(html).Replace("\\/", "/").Replace("\\u0026", "&").Replace("\\u003d", "=");
        var found = new List<(string url, string? label)>();
        var seen = new HashSet<string>();
        void Add(string raw, string? label)
        {
            var u = Regex.Replace(raw, @"\\+$", "").Trim();
            if (!IsMediaUrl(u) || !seen.Add(u)) return;
            found.Add((u, string.IsNullOrWhiteSpace(label) ? null : label.Trim()));
        }
        foreach (Match m in Regex.Matches(decoded, @"\{[^{}]{0,4000}?\bfile\b[""']?\s*:\s*(?:""([^""]+)""|'([^']+)')[^{}]{0,400}?\}", RegexOptions.IgnoreCase))
        {
            var lb = Regex.Match(m.Value, @"\blabel\b[""']?\s*:\s*(?:""([^""]*)""|'([^']*)')", RegexOptions.IgnoreCase);
            Add(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value, lb.Success ? (lb.Groups[1].Success ? lb.Groups[1].Value : lb.Groups[2].Value) : null);
        }
        foreach (Match m in Regex.Matches(decoded, @"\bvar\s+V\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase)) Add(m.Groups[1].Value, null);
        foreach (Match m in Regex.Matches(decoded, @"[""']file[""']\s*:\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)) Add(m.Groups[1].Value, null);
        foreach (Match m in Regex.Matches(decoded, @"[""']?fileUrl[""']?\s*[:=]\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)) Add(m.Groups[1].Value, null);
        foreach (Match m in Regex.Matches(decoded, @"<(?:source|video)[^>]+src=[""']([^""']+)[""']", RegexOptions.IgnoreCase)) Add(m.Groups[1].Value, null);
        foreach (Match m in Regex.Matches(decoded, @"https?://[^\s""'<>\\]+?\.(?:m3u8|mp4)(?:\?[^\s""'<>\\]*)?")) Add(m.Value, null);
        foreach (Match m in Regex.Matches(decoded, @"https?://[^\s""'<>\\]*googlevideo\.com/videoplayback[^\s""'<>\\]*")) Add(m.Value, null);
        return found;
    }

    // Fontes do JSON do player com o rótulo do objeto (label/qualidade/quality)
    // — ex.: {"qualidade":"SD","url":"..."} ou {"file":"...","label":"1080p"}.
    public static List<(string url, string? label)> PlayerSourcesFromJson(string json)
    {
        var found = new List<(string url, string? label)>();
        var seen = new HashSet<string>();
        void Add(string raw, string? label)
        {
            var u = Regex.Replace(raw, @"\\+$", "").Trim();
            if (!IsMediaUrl(u) || !seen.Add(u)) return;
            found.Add((u, string.IsNullOrWhiteSpace(label) ? null : label.Trim()));
        }
        void Walk(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Object)
            {
                string? label = null;
                foreach (var p in e.EnumerateObject())
                {
                    var key = p.Name.ToLowerInvariant();
                    if (key is not ("label" or "qualidade" or "quality" or "resolution" or "resolucao")) continue;
                    label = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.ValueKind == JsonValueKind.Number ? p.Value.GetRawText() : null;
                }
                foreach (var p in e.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.String)
                    {
                        if (p.Value.GetString() is { } s && IsMediaUrl(s)) Add(s, label);
                    }
                    else Walk(p.Value);
                }
            }
            else if (e.ValueKind == JsonValueKind.Array) foreach (var x in e.EnumerateArray()) Walk(x);
        }
        try { using var doc = JsonDocument.Parse(json); Walk(doc.RootElement); } catch { }
        return found;
    }

    public static List<string> MediaUrlsFromJson(string json) => PlayerSourcesFromJson(json).Select(s => s.url).ToList();

    public static List<string> MediaUrlsFromHtml(string html) => PlayerSourcesFromHtml(html).Select(s => s.url).ToList();

    // Legendas WebVTT que os players trazem no JSON (legendas[]/subtitles[]/
    // captions[]/tracks[]) com o código de idioma que o Castor aceita.
    public static List<Caption> PlayerCaptionsFromJson(string json)
    {
        var caps = new List<Caption>();
        var seen = new HashSet<string>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            void Walk(JsonElement e)
            {
                if (e.ValueKind == JsonValueKind.Array) { foreach (var x in e.EnumerateArray()) Walk(x); return; }
                if (e.ValueKind != JsonValueKind.Object) return;
                foreach (var p in e.EnumerateObject())
                {
                    var key = p.Name.ToLowerInvariant();
                    if (p.Value.ValueKind == JsonValueKind.Array && key is "legendas" or "subtitles" or "captions" or "tracks" or "subs")
                    {
                        foreach (var item in p.Value.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.Object) continue;
                            string? url = null, label = null;
                            foreach (var q in item.EnumerateObject())
                            {
                                if (q.Value.ValueKind != JsonValueKind.String) continue;
                                var k = q.Name.ToLowerInvariant();
                                if (k is "url" or "file" or "src" or "link") url ??= q.Value.GetString();
                                else if (k is "label" or "name" or "lang" or "language") label ??= q.Value.GetString();
                            }
                            if (url == null || !Regex.IsMatch(url, @"^https?://", RegexOptions.IgnoreCase) || !seen.Add(url)) continue;
                            var lang = TopanimesLang(label ?? "");
                            if (lang == null) continue;
                            caps.Add(new Caption { Url = url, Language = lang, Name = label ?? lang });
                        }
                    }
                    Walk(p.Value);
                }
            }
            Walk(doc.RootElement);
        }
        catch (JsonException) { }
        return caps;
    }

    // Qualidade pela altura no rótulo (1080p/720p/4K) ou pelo itag do googlevideo.
    // Rótulos de HLS às vezes mentem (SD=720p no TopAnimes): só números contam
    // e o stream ainda é conferido com Range antes de valer.
    public static int QualityRank(string? label, string url)
    {
        var rank = GoogleVideoRank(url);
        if (string.IsNullOrEmpty(label)) return rank;
        var l = label.ToLowerInvariant();
        if (l.Contains("4k") || l.Contains("2160")) rank = Math.Max(rank, 2160);
        var m = Regex.Match(l, @"(\d{3,4})p?\b");
        if (m.Success && int.TryParse(m.Groups[1].Value, out var h) && h is >= 240 and <= 4320) rank = Math.Max(rank, h);
        return rank;
    }

    // Player dos sites "meus*" (serv01.meusdoramas.club/#/video/<tmdb>/<temporada>/<ep>/):
    // é um SPA React que chama posts/get-video.php e devolve o token do Blogger (ou uma
    // lista de arquivos rotulados). Chamamos a API direto, sem renderizar o JS.
    public static (string origin, string tmdb, string season, string episode)? MeusPlayerVideo(string frame)
    {
        if (!Uri.TryCreate(frame, UriKind.Absolute, out var u)) return null;
        var m = Regex.Match(u.Fragment, @"^#/video/(\d+)/(\d+)/(\d+)/?$");
        return m.Success ? (u.GetLeftPart(UriPartial.Authority), m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value) : null;
    }

    // Stream de um player de site aprovado. Lição do TopAnimes: o mesmo player
    // devolve HLS 720p no JSON (Accept: application/json) e um jwplayer com MP4
    // 1080p no HTML — então consultamos os dois, ficamos com a melhor qualidade
    // rotulada (MP4 na frente em empate) e conferimos com Range + Referer da
    // página do player (a CDN pode exigi-lo; sem ele a TV precisa do relay).
    public static async Task<EmbeddedStream?> EmbedStream(string epUrl, bool verify, Action<string>? progress = null)
    {
        progress?.Invoke("Abrindo a página do episódio…");
        var page = await FetchHtml(epUrl, null, "O site");
        var candidates = new List<(string url, string referer, int rank, bool hls, int order)>();
        var captions = new List<Caption>();
        var dmIds = new List<string>();
        var seenDm = new HashSet<string>();
        void AddDmHtml(string text) { foreach (var id in DailymotionIds(text)) if (seenDm.Add(id)) dmIds.Add(id); }
        AddDmHtml(page);
        foreach (var cfgUrl in DailymotionConfigUrls(page, epUrl))
        {
            try
            {
                var cfg = await FetchHtml(cfgUrl, epUrl, "O player", "application/json", 12_000);
                using var cdoc = JsonDocument.Parse(cfg);
                var root = cdoc.RootElement;
                var provider = root.TryGetProperty("provider", out var pv) && pv.ValueKind == JsonValueKind.String ? pv.GetString() ?? "" : "";
                var lib = root.TryGetProperty("library_url", out var lu) && lu.ValueKind == JsonValueKind.String ? lu.GetString() ?? "" : "";
                var vid = root.TryGetProperty("video_id", out var vv) && vv.ValueKind == JsonValueKind.String ? vv.GetString() : null;
                if (vid != null && Regex.IsMatch(provider + " " + lib, "dailymotion", RegexOptions.IgnoreCase) && seenDm.Add(vid)) dmIds.Add(vid);
            }
            catch { }
        }
        var order = 0;
        void Add(IEnumerable<(string url, string? label)> sources, string referer)
        {
            foreach (var s in sources)
            {
                if (candidates.Any(c => c.url == s.url)) continue;
                var hls = Regex.IsMatch(s.url, @"\.m3u8(\?|$)", RegexOptions.IgnoreCase);
                candidates.Add((s.url, referer, QualityRank(s.label, s.url), hls, order++));
            }
        }
        static bool LooksLikeJson(string s) => s.TrimStart() is { Length: > 0 } t && (t[0] == '{' || t[0] == '[');
        async Task ConsumeHtml(string frame, string htmlReply, string referer, string httpReferer)
        {
            AddDmHtml(htmlReply);
            if (LooksLikeJson(htmlReply))
            {
                Add(PlayerSourcesFromJson(htmlReply), referer);
                captions.AddRange(PlayerCaptionsFromJson(htmlReply));
                return;
            }
            Add(PlayerSourcesFromHtml(htmlReply), referer);
            // Página do Blogger (artigo blogspot): o vídeo vem do token video.g.
            var vg = Regex.Match(htmlReply, @"https://www\.blogger\.com/video\.g\?token=[^""'\s]+", RegexOptions.IgnoreCase);
            if (vg.Success) { try { Add(new[] { (await BloggerStream(vg.Value, httpReferer), (string?)null) }, referer); } catch { } }
        }
        async Task ConsumeReply(string frame, string reply, string referer, string httpReferer)
        {
            AddDmHtml(reply);
            if (!LooksLikeJson(reply)) { await ConsumeHtml(frame, reply, referer, httpReferer); return; }
            var sources = PlayerSourcesFromJson(reply);
            Add(sources, referer);
            captions.AddRange(PlayerCaptionsFromJson(reply));
            // O JSON traz só faixas HLS? A página HTML do player pode ter o MP4 1080p.
            if (!sources.Any(s => Regex.IsMatch(s.url, @"\.mp4(\?|$)", RegexOptions.IgnoreCase)))
            {
                try
                {
                    var htmlReply = await FetchHtml(frame, httpReferer, "O player", "text/html", 12_000);
                    await ConsumeHtml(frame, htmlReply, referer, httpReferer);
                }
                catch { }
            }
        }
        // Layout com "protetor": os players não estão no HTML do episódio; o link do
        // protetor (admin-ajax → bridge → timer → player.php) revela os iframes.
        var access = ProtectorAccess(page, epUrl);
        if (access != null)
        {
            var a = access.Value;
            progress?.Invoke("Passando pelo protetor do site…");
            var unlocked = await Task.WhenAll(a.nums.Select(num => ProtectorProtect(epUrl, a.episode, a.nonce, a.ajaxUrl, num, progress)));
            progress?.Invoke("Abrindo os players do site…");
            var replies = await Task.WhenAll(unlocked.Where(p => p != null).Select(p => ProtectorPlayerReply(p!)));
            foreach (var pl in replies)
            {
                if (pl == null) continue;
                await ConsumeReply(pl.Value.playerUrl, pl.Value.reply, pl.Value.referer, pl.Value.referer);
            }
        }
        var frames = IframeSrcs(page, epUrl);
        if (frames.Count > 0 && dmIds.Count == 0) progress?.Invoke("Abrindo os players do site…");
        foreach (var frame in frames.Take(8))
        {
            if (DailymotionIds(frame).Count > 0) { AddDmHtml(frame); continue; }
            var meus = MeusPlayerVideo(frame);
            if (meus != null)
            {
                var got = false;
                try
                {
                    var api = $"{meus.Value.origin}/posts/get-video.php?episode_number={meus.Value.episode}&season_number={meus.Value.season}&tmdb={meus.Value.tmdb}";
                    var apiReply = await FetchHtml(api, frame, "O player", "application/json", 12_000);
                    using var doc = JsonDocument.Parse(apiReply);
                    if (doc.RootElement.TryGetProperty("videoUrl", out var vu))
                    {
                        if (vu.ValueKind == JsonValueKind.String)
                        {
                            var s = vu.GetString() ?? "";
                            if (Regex.IsMatch(s, @"blogger\.com/video\.g", RegexOptions.IgnoreCase)) { Add(new[] { (await BloggerStream(s, epUrl), (string?)null) }, frame); got = true; }
                            else if (IsMediaUrl(s)) { Add(new[] { (s, (string?)null) }, frame); got = true; }
                        }
                        else if (vu.ValueKind == JsonValueKind.Array)
                        {
                            Add(PlayerSourcesFromJson(vu.GetRawText()), frame);
                            got = true;
                        }
                    }
                }
                catch { }
                if (got) continue;
            }
            string? reply = null;
            try { reply = await FetchHtml(frame, epUrl, "O player", "application/json", 12_000); } catch { }
            if (reply != null) await ConsumeReply(frame, reply, frame, epUrl);
        }
        var dmPreverified = new HashSet<string>();
        var dmCaps = new Dictionary<string, List<Caption>>();
        async Task<(string url, List<Caption> caps)?> DailymotionCandidate(string id)
        {
            var metaText = await DailymotionMeta(id);
            if (metaText == null) return null;
            var master = DailymotionMaster(metaText);
            if (master == null) return null;
            if (verify && await DailymotionPlaylist(id) == null) return null;
            var caps = new List<Caption>();
            try
            {
                using var doc = JsonDocument.Parse(metaText);
                if (doc.RootElement.TryGetProperty("subtitles", out var subs) && subs.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in data.EnumerateObject())
                    {
                        var code = p.Name;
                        string? src = null, label = null;
                        if (p.Value.ValueKind == JsonValueKind.Object)
                        {
                            if (p.Value.TryGetProperty("label", out var lb) && lb.ValueKind == JsonValueKind.String) label = lb.GetString();
                            if (p.Value.TryGetProperty("urls", out var urls) && urls.ValueKind == JsonValueKind.Array && urls.GetArrayLength() > 0 && urls[0].ValueKind == JsonValueKind.String) src = urls[0].GetString();
                        }
                        if (src == null || !Regex.IsMatch(src, @"^https?://", RegexOptions.IgnoreCase)) continue;
                        var language = Regex.IsMatch(code, @"^[a-z]{2,3}\z", RegexOptions.IgnoreCase) ? code.ToLowerInvariant() : TopanimesLang(label ?? code);
                        if (language == null) continue;
                        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
                        DmSubs[token] = (src, DateTime.UtcNow);
                        caps.Add(new Caption { Url = $"{ProxyBase}/api/dm/subtitle/{token}", Language = language, Name = string.IsNullOrEmpty(label) ? code : label! });
                    }
                }
            }
            catch { }
            return ($"{ProxyBase}/api/dm/playlist/{id}", caps);
        }
        foreach (var id in dmIds)
        {
            var dm = await DailymotionCandidate(id);
            if (dm == null || candidates.Any(c => c.url == dm.Value.url)) continue;
            candidates.Add((dm.Value.url, "https://www.dailymotion.com/", 0, true, order++));
            dmPreverified.Add(dm.Value.url);
            dmCaps[dm.Value.url] = dm.Value.caps;
        }
        Add(PlayerSourcesFromHtml(page), epUrl);
        foreach (var c in candidates.OrderByDescending(c => c.rank).ThenBy(c => c.hls).ThenBy(c => c.order))
        {
            var isDm = dmPreverified.Contains(c.url);
            if (verify && !isDm && !await SiteAgents.StreamOk(c.url, c.referer)) continue;
            var rawCaps = isDm && dmCaps.TryGetValue(c.url, out var dmC) ? dmC : captions;
            var caps = rawCaps.GroupBy(cp => cp.Url).Select(g => g.First()).ToList();
            var pt = caps.FirstOrDefault(cp => cp.Language == "pt");
            return new EmbeddedStream
            {
                Url = c.url, Referer = c.referer,
                NeedsReferer = verify && !isDm && !await SiteAgents.StreamOk(c.url, null),
                Captions = caps.Count > 0 ? caps : null, Subtitle = pt?.Url,
            };
        }
        return null;
    }

    public static async Task<string?> EmbedStreamFromPage(string epUrl, bool verify, Action<string>? progress = null) => (await EmbedStream(epUrl, verify, progress))?.Url;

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
        var episodes = byId.Values.OrderBy(e => e.Season).ThenBy(e => e.Number).ToList();
        if (episodes.Count == 0) throw new Exception("Não achei episódios nessa página.");
        var t = Regex.Match(html, @"<title>\s*Assistir\s+(.+?)(?:\s+Todos os Epis[oó]dios)?\s+Online\b", RegexOptions.IgnoreCase);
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

    // Link de episódio → página do anime (a que lista os episódios), quando dá
    // para descobrir: TopAnimes e WordPress pelo próprio endereço, AnimesDigital
    // pelo link no HTML. Assim o histórico/lastLink guarda a série, não o episódio.
    public static async Task<string?> AnimeLinkFor(string url)
    {
        try
        {
            var u = new Uri(url);
            var origin = u.GetLeftPart(UriPartial.Authority);
            var path = u.AbsolutePath;
            if (TopanimesKind(url) == "episode")
            {
                var m = Regex.Match(path, @"^/episodio/(.+)-episodio-\d+/?$", RegexOptions.IgnoreCase);
                if (m.Success) return $"{origin}/animes/{m.Groups[1].Value}/";
                return await AnimeLinkFromPage(url, new Regex(@"^/animes/[A-Za-z0-9_-]+/?$"));
            }
            var wp = WpSite(url);
            if (wp?.type == "episode")
            {
                var m = Regex.Match(path, @"^/episodio/(.+?)-(?:episodio|episode)-\d+/?$", RegexOptions.IgnoreCase);
                if (m.Success) return $"{origin}/anime/{m.Groups[1].Value}/";
                return await AnimeLinkFromPage(url, new Regex(@"^/anime/[a-z0-9-]+/?$", RegexOptions.IgnoreCase));
            }
            if (AnimesdigitalKind(url) == "episode")
                return await AnimeLinkFromPage(url, new Regex(@"^/anime/a/[A-Za-z0-9]+/?$", RegexOptions.IgnoreCase));
            return null;
        }
        catch { return null; }
    }

    static async Task<string?> AnimeLinkFromPage(string url, Regex pathPattern)
    {
        try
        {
            var html = await FetchString(url, null, 15_000);
            var baseUri = new Uri(url);
            var baseHost = SiteStore.NormalHost(baseUri.Host);
            foreach (Match m in Regex.Matches(html, @"href=[""']([^""']+)[""']", RegexOptions.IgnoreCase))
            {
                string abs;
                try { abs = new Uri(baseUri, WebUtility.HtmlDecode(m.Groups[1].Value)).AbsoluteUri; } catch { continue; }
                var au = new Uri(abs);
                if (SiteStore.NormalHost(au.Host) != baseHost || !pathPattern.IsMatch(au.AbsolutePath)) continue;
                return abs;
            }
        }
        catch { }
        return null;
    }

    // ---------- resolveLink ----------
    public static async Task<Resolved> ResolveLink(string link, string? episode, string? audio, Action<string>? progress = null)
    {
        void Step(string text) => progress?.Invoke(text);
        var animeId = AnimefireAnimeId(link);
        var wp = WpSite(link);
        var ifp = IfProject(link);
        if (animeId != null)
        {
            if (episode == null) { Step("Buscando os episódios no AnimeFire…"); return new Resolved { Choose = await AnimefireEpisodes(animeId) }; }
            if (!Regex.IsMatch(episode, @"^[A-Za-z0-9_-]{1,64}$")) throw new HttpErr(400, "Episódio inválido.");
            Step("Buscando o vídeo no AnimeFire…");
            return new Resolved { StreamUrl = await AnimefireStream(episode, audio), Referer = "https://animefire.one/", Format = "hls" };
        }
        if (wp != null && wp.Value.type == "anime")
        {
            Step($"Buscando os episódios no {wp.Value.name}…");
            if (episode == null) return new Resolved { Choose = await WpEpisodes(wp.Value.name, wp.Value.origin, link) };
            var epUrl = ParseLink(episode);
            if (epUrl == null || WpSite(epUrl)?.type != "episode") throw new HttpErr(400, "Episódio inválido.");
            Step($"Buscando o vídeo no {wp.Value.name}…");
            return new Resolved { StreamUrl = await WpStream(wp.Value.name, epUrl), Delivery = "DELIVERY_SERVE", Referer = epUrl };
        }
        if (wp != null && wp.Value.type == "episode")
        {
            Step($"Buscando o vídeo no {wp.Value.name}…");
            return new Resolved { StreamUrl = await WpStream(wp.Value.name, link), Delivery = "DELIVERY_SERVE", Referer = link };
        }
        if (ifp != null)
        {
            Step("Buscando no Infinite Fansub…");
            if (episode == null) return new Resolved { Choose = await IfEpisodes(link) };
            var odUrl = ParseLink(episode);
            if (odUrl == null || !Regex.IsMatch(new Uri(odUrl).Host, @"^(www\.)?od\.lk$")) throw new HttpErr(400, "Episódio inválido.");
            return new Resolved { StreamUrl = odUrl, Referer = "https://infinitefansub.com/" };
        }
        var tap = TopanimesKind(link);
        if (tap == "anime")
        {
            Step("Buscando os episódios no TopAnimes…");
            if (episode == null) return new Resolved { Choose = await TopanimesEpisodes(link) };
            var tapEp = ParseLink(episode);
            if (tapEp == null || TopanimesKind(tapEp) != "episode") throw new HttpErr(400, "Episódio inválido.");
            return await TopanimesStream(tapEp, progress);
        }
        if (tap == "episode")
            return await TopanimesStream(link, progress);
        var ad = AnimesdigitalKind(link);
        if (ad == "anime")
        {
            Step("Buscando os episódios no AnimesDigital…");
            if (episode == null) return new Resolved { Choose = await AnimesdigitalEpisodes(link) };
            var adEp = ParseLink(episode);
            if (adEp == null || AnimesdigitalKind(adEp) != "episode") throw new HttpErr(400, "Episódio inválido.");
            Step("Buscando o vídeo no AnimesDigital…");
            return new Resolved { StreamUrl = await AnimesdigitalStream(adEp), Delivery = "DELIVERY_SERVE", Referer = adEp };
        }
        if (ad == "episode")
        {
            Step("Buscando o vídeo no AnimesDigital…");
            return new Resolved { StreamUrl = await AnimesdigitalStream(link), Delivery = "DELIVERY_SERVE", Referer = link };
        }
        var learned = Sites?.ForHost(new Uri(link).Host);
        if (learned is { Kind: "players" })
        {
            var epLink = episode != null ? ParseLink(episode) : null;
            if (episode != null && (epLink == null || SiteStore.NormalHost(new Uri(epLink).Host) != learned.Host)) throw new HttpErr(400, "Episódio inválido.");
            if (epLink == null && !IsEpisodeLikeUrl(link)) { Step("Buscando os episódios…"); return new Resolved { Choose = await EmbedEpisodes(link) }; }
            var page = epLink ?? link;
            var found = await EmbedStream(page, verify: true, progress) ?? throw new Exception("Não achei um vídeo tocável neste episódio.");
            // CDN que exige o Referer da página do player ou googlevideo preso ao
            // IP: o Castor serve a TV com os headers, e as legendas vão junto.
            var serve = found.NeedsReferer || Regex.IsMatch(found.Url, @"googlevideo\.com/", RegexOptions.IgnoreCase);
            return new Resolved
            {
                StreamUrl = found.Url, Referer = found.Referer,
                Format = Regex.IsMatch(found.Url, @"\.m3u8(\?|$)", RegexOptions.IgnoreCase) ? "hls" : null,
                Delivery = serve ? "DELIVERY_SERVE" : null,
                Headers = new() { ["Referer"] = found.Referer, ["User-Agent"] = BrowserUa, ["Sec-Fetch-Dest"] = "video", ["Sec-Fetch-Mode"] = "no-cors" },
                Captions = found.Captions, Subtitle = found.Subtitle, CacheTag = "pl2",
            };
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
            Step("Avaliando o site novo com os agentes…");
            try
            {
                var probe = await SiteAgents.Probe(link, Sites, progress);
                // No WordPress, só /anime/ e /episodio/ têm resolvedor; outra página voltaria aqui para sempre.
                if (probe.Ok && Sites.ForHost(host) is { } site && (site.Kind != "wp" || WpSite(link) != null)) return await ResolveLink(link, episode, audio, progress);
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