using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SenpaiCast.Server;

sealed class SiteEntry
{
    public string Host { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "wp"; // wp | direct | players
    public string Origin { get; set; } = "";
    public string Sample { get; set; } = "";
    public int Episodes { get; set; }
    public List<string> Langs { get; set; } = new();
    public bool Ok { get; set; }
    public long AddedAt { get; set; }
    public long LastCheck { get; set; }
}

// Sites que os agentes avaliaram e aprovaram, persistidos em sites.json. Os
// nativos (AnimeFire &c.) não passam por aqui: já têm resolvedor próprio.
sealed class SiteStore
{
    public static readonly (string host, string name, string kind, string[] langs)[] Builtin =
    {
        ("animefire.one", "AnimeFire", "api", new[] { "pt-BR" }),
        ("animesonlinecc.to", "AnimesOnline", "wp", new[] { "pt-BR" }),
        ("animesonline.cloud", "AnimesOnline.cloud", "wp", new[] { "pt-BR" }),
        ("infinitefansub.com", "Infinite Fansub", "direct", new[] { "pt-BR" }),
        ("topanimes.org", "TopAnimes", "tap", new[] { "pt-BR" }),
        ("animesdigital.org", "AnimesDigital", "ad", new[] { "pt-BR" }),
    };

    // Sites que já avaliamos ao vivo e aprovamos: entram na loja na primeira
    // abertura e podem ser testados/removidos como os que os agentes cadastram.
    static readonly SiteEntry[] Seed =
    {
        new() { Host = "gogoanime.by", Name = "Gogoanime", Kind = "players", Origin = "https://gogoanime.by", Sample = "https://gogoanime.by/category/remonster/", Episodes = 10, Langs = new() { "en" } },
        new() { Host = "animesdrive.cloud", Name = "AnimesDrive", Kind = "players", Origin = "https://animesdrive.cloud", Sample = "https://animesdrive.cloud/anime/black-clover", Episodes = 171, Langs = new() { "pt-BR" } },
        new() { Host = "animeq.cloud", Name = "AnimeQ", Kind = "players", Origin = "https://animeq.cloud", Sample = "https://animeq.cloud/anime/one-piece", Episodes = 1193, Langs = new() { "pt-BR" } },
        new() { Host = "anitaku.io", Name = "Anitaku", Kind = "players", Origin = "https://anitaku.io", Sample = "https://anitaku.io/series/black-clover-season-2/", Episodes = 14, Langs = new() { "en" } },
        new() { Host = "luciferdonghua.in", Name = "Lucifer Donghua", Kind = "players", Origin = "https://luciferdonghua.in", Sample = "https://luciferdonghua.in/anime/lingwu-continent-2024/", Episodes = 239, Langs = new() { "en" } },
        new() { Host = "misterdonghua.com", Name = "Mister Donghua", Kind = "players", Origin = "https://misterdonghua.com", Sample = "https://misterdonghua.com/anime/one-slash-to-the-heavens-gu-an-2026/", Episodes = 23, Langs = new() { "en" } },
        new() { Host = "animexin.dev", Name = "AnimeXin", Kind = "players", Origin = "https://animexin.dev", Sample = "https://animexin.dev/anime/supreme-god-emperor/", Episodes = 658, Langs = new() { "en" } },
        new() { Host = "donghuastream.org", Name = "DonghuaStream", Kind = "players", Origin = "https://donghuastream.org", Sample = "https://donghuastream.org/anime/slay-the-gods-season-2/", Episodes = 15, Langs = new() { "pt-BR", "en" } },
        new() { Host = "donghuanation.com", Name = "DonghuaNation", Kind = "players", Origin = "https://donghuanation.com", Sample = "https://donghuanation.com/anime/absolute-resonance", Episodes = 3, Langs = new() { "en" } },
        new() { Host = "animekhor.org", Name = "AnimeKhor", Kind = "players", Origin = "https://animekhor.org", Sample = "https://animekhor.org/anime/great-journey-of-teenagers-season-4/", Episodes = 24, Langs = new() { "en" } },
        new() { Host = "chikianimation.com", Name = "ChikiAnimation", Kind = "players", Origin = "https://chikianimation.com", Sample = "https://chikianimation.com/anime/protagonist-system-i-become-a-big-shot-in-ancient-times/", Episodes = 55, Langs = new() { "en" } },
        new() { Host = "anime4i.com", Name = "Anime4i", Kind = "players", Origin = "https://anime4i.com", Sample = "https://anime4i.com/anime/absolute-resonance", Episodes = 4, Langs = new() { "en" } },
        new() { Host = "lmanime.com", Name = "LMANIME", Kind = "players", Origin = "https://lmanime.com", Sample = "https://lmanime.com/soul-land-douluo-dalu-season-2-temporary/", Episodes = 136, Langs = new() { "en" } },
        new() { Host = "meusanimes.blog", Name = "Meus Animes", Kind = "players", Origin = "https://meusanimes.blog", Sample = "https://meusanimes.blog/a/owari-no-seraph/", Episodes = 24, Langs = new() { "pt-BR" } },
    };

    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.Never, WriteIndented = true };
    readonly string? _file;
    readonly object _gate = new();
    public List<SiteEntry> Items { get; private set; } = new();
    public List<string> Removed { get; private set; } = new();

    public SiteStore(string? file = null)
    {
        _file = file;
        try
        {
            if (file != null && File.Exists(file))
            {
                var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.TryGetProperty("sites", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    Items = arr.Deserialize<List<SiteEntry>>(Json) ?? new();
                if (doc.RootElement.TryGetProperty("removed", out var rem) && rem.ValueKind == JsonValueKind.Array)
                    Removed = rem.Deserialize<List<string>>(Json) ?? new();
            }
        }
        catch { }
        foreach (var seed in Seed)
        {
            if (ForHost(seed.Host) != null || Removed.Contains(seed.Host)) continue;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Items.Add(new SiteEntry { Host = seed.Host, Name = seed.Name, Kind = seed.Kind, Origin = seed.Origin, Sample = seed.Sample, Episodes = seed.Episodes, Langs = new List<string>(seed.Langs), Ok = true, AddedAt = now, LastCheck = now });
        }
        Save();
    }

    public static string NormalHost(string host) => Regex.Replace(host.ToLowerInvariant(), @"^www\.", "");

    void Save()
    {
        if (_file == null) return;
        try { File.WriteAllText(_file, JsonSerializer.Serialize(new { sites = Items, removed = Removed }, Json)); } catch { }
    }

    public SiteEntry? ForHost(string host) { lock (_gate) return Items.FirstOrDefault(s => s.Host == NormalHost(host)); }

    public SiteEntry Upsert(string host, string name, string kind, string origin, string sample, int episodes, List<string>? langs = null)
    {
        lock (_gate)
        {
            host = NormalHost(host);
            var s = Items.FirstOrDefault(x => x.Host == host);
            if (s == null) { s = new SiteEntry { Host = host, AddedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }; Items.Add(s); }
            s.Name = name; s.Kind = kind; s.Origin = origin; s.Sample = sample; s.Episodes = episodes; s.Langs = langs ?? new();
            s.Ok = true; s.LastCheck = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Save();
            return s;
        }
    }

    public void Mark(string host, bool ok)
    {
        lock (_gate)
        {
            var s = Items.FirstOrDefault(x => x.Host == NormalHost(host));
            if (s == null) return;
            s.Ok = ok; s.LastCheck = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Save();
        }
    }

    public void Remove(string host)
    {
        lock (_gate)
        {
            host = NormalHost(host);
            Items = Items.Where(x => x.Host != host).ToList();
            if (!Removed.Contains(host)) Removed.Add(host); // não ressuscita do catálogo
            Save();
        }
    }

    public object PublicList()
    {
        lock (_gate)
        {
            var list = Builtin.Select(b => (object)new { host = b.host, name = b.name, kind = b.kind, langs = b.langs, builtin = true, ok = true, episodes = (int?)null, lastCheck = (long?)null }).ToList();
            list.AddRange(Items.OrderByDescending(s => s.AddedAt).Select(s => (object)new { host = s.Host, name = s.Name, kind = s.Kind, langs = s.Langs, builtin = false, ok = s.Ok, episodes = (int?)s.Episodes, lastCheck = (long?)s.LastCheck }));
            return list;
        }
    }
}

sealed class AgentVerdict
{
    public string Agent { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Ok { get; set; }
    public string Detail { get; set; } = "";
}

sealed class ProbeResult
{
    public bool Ok { get; set; }
    public SiteEntry? Site { get; set; }
    public List<AgentVerdict> Report { get; set; } = new();
}

// Agentes que avaliam um site: cada um tenta um caminho conhecido até o vídeo
// (lista WordPress + Blogger, links diretos de arquivo, ou o próprio link).
// Confirmou o acesso aos episódios? O site entra sozinho na lista de suportados.
static class SiteAgents
{
    static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    static readonly Regex BloggerFrame = new(@"<iframe[^>]*src=[""']([^""']*blogger\.com/video\.g[^""']*)[""']", RegexOptions.IgnoreCase);

    public static async Task<ProbeResult> Probe(string url, SiteStore sites, Action<string>? progress = null)
    {
        var report = new List<AgentVerdict>();
        var u = new Uri(url);
        var host = SiteStore.NormalHost(u.Host);
        var builtin = SiteStore.Builtin.FirstOrDefault(b => b.host == host);
        if (builtin.host != null)
        {
            report.Add(new() { Agent = "native", Name = builtin.name, Ok = true, Detail = "Já é suportado pelo Senpai Cast." });
            return new() { Ok = true, Report = report };
        }
        if (Resolvers.IsDirectVideo(url))
        {
            var ok = await StreamOk(url, null);
            report.Add(new() { Agent = "file", Name = "Arquivo de vídeo", Ok = ok, Detail = ok ? "É um link de vídeo direto; já funciona sem cadastro." : "O link não abriu (bloqueado ou fora do ar)." });
            return new() { Ok = ok, Report = report };
        }
        string html;
        try { html = await Resolvers.FetchHtml(url, null, "O site"); }
        catch (Exception e)
        {
            report.Add(new() { Agent = "page", Name = "Página", Ok = false, Detail = e.Message });
            sites.Mark(host, false);
            return new() { Ok = false, Report = report };
        }
        var origin = u.GetLeftPart(UriPartial.Authority);

        // Agente WordPress + Blogger: lista de episódios no HTML e vídeo num iframe do Blogger.
        var episodes = Resolvers.ParseEpisodes(html, origin);
        if (episodes.Count > 0 || BloggerFrame.IsMatch(html))
        {
            try
            {
                string epUrl, epHtml;
                if (episodes.Count > 0) { epUrl = episodes[0].Id; epHtml = await Resolvers.FetchHtml(epUrl, url, "O site"); }
                else
                {
                    epUrl = url; epHtml = html;
                    var n = Regex.Match(u.AbsolutePath, @"-episodio-(\d+)", RegexOptions.IgnoreCase);
                    episodes = new() { new Episode { Id = url, Season = 1, Number = n.Success ? double.Parse(n.Groups[1].Value) : 1 } };
                }
                var frame = BloggerFrame.Match(epHtml);
                if (!frame.Success) throw new Exception("Não achei o vídeo do Blogger no episódio.");
                var stream = await Resolvers.BloggerStream(frame.Groups[1].Value, epUrl);
                if (!await StreamOk(stream, epUrl)) throw new Exception("Achei os episódios, mas o vídeo não abriu (bloqueado ou fora do ar).");
                var site = sites.Upsert(host, SiteName(html, host), "wp", origin, url, episodes.Count, DetectLangs(html));
                report.Add(new() { Agent = "wp", Name = "WordPress + Blogger", Ok = true, Detail = $"{episodes.Count} {(episodes.Count == 1 ? "episódio" : "episódios")}; o vídeo do 1º abre direto." });
                return new() { Ok = true, Site = site, Report = report };
            }
            catch (Exception e) { report.Add(new() { Agent = "wp", Name = "WordPress + Blogger", Ok = false, Detail = e.Message }); }
        }
        else report.Add(new() { Agent = "wp", Name = "WordPress + Blogger", Ok = false, Detail = "Não achei lista de episódios nem vídeo do Blogger nesta página." });

        // Agente de links diretos: a página lista arquivos de vídeo (ou od.lk).
        var links = Resolvers.ParseDirectLinks(html, origin);
        if (links.Count > 0)
        {
            try
            {
                if (!await StreamOk(links[0].Id, url)) throw new Exception("Achei links de vídeo, mas o primeiro não abriu (bloqueado ou fora do ar).");
                var site = sites.Upsert(host, SiteName(html, host), "direct", origin, url, links.Count, DetectLangs(html));
                report.Add(new() { Agent = "direct", Name = "Links diretos", Ok = true, Detail = $"{links.Count} {(links.Count == 1 ? "link de vídeo" : "links de vídeo")}; o primeiro abre direto." });
                return new() { Ok = true, Site = site, Report = report };
            }
            catch (Exception e) { report.Add(new() { Agent = "direct", Name = "Links diretos", Ok = false, Detail = e.Message }); }
        }
        else report.Add(new() { Agent = "direct", Name = "Links diretos", Ok = false, Detail = "Não achei links de vídeo nesta página." });

        // Agente de players do site: lista DooPlay e iframes que entregam o vídeo
        // (JSON com mídias ou HTML de jwplayer/Playerjs). Testa cada candidato até
        // um abrir de verdade — players com CDN bloqueada são pulados.
        var listed = Resolvers.ParseDooPlayEpisodes(html, origin);
        var epLike = Resolvers.IsEpisodeLikeUrl(url) || Regex.IsMatch(html, @"id=[""']source-player-\d+[""']", RegexOptions.IgnoreCase) || Resolvers.ProtectorAccess(html, url) != null;
        if (epLike || listed.Count > 0)
        {
            try
            {
                // Episódios antigos às vezes saem do ar: testa o 1º, o último e o do meio.
                var samples = epLike ? new[] { url } : new[] { listed[0].Id, listed[^1].Id, listed[listed.Count / 2].Id }.Distinct().ToArray();
                string? stream = null;
                foreach (var sampleEp in samples) { stream = await Resolvers.EmbedStreamFromPage(sampleEp, verify: true, progress); if (stream != null) break; }
                if (stream == null) throw new Exception(epLike
                    ? "Achei players nesta página, mas nenhum vídeo abriu (bloqueado ou fora do ar)."
                    : "Achei a lista de episódios, mas nenhum vídeo de amostra abriu (bloqueado ou fora do ar).");
                var count = !epLike && listed.Count > 0 ? listed.Count : 1;
                var site = sites.Upsert(host, SiteName(html, host), "players", origin, url, count, DetectLangs(html));
                report.Add(new() { Agent = "players", Name = "Players do site", Ok = true, Detail = $"{count} {(count == 1 ? "episódio" : "episódios")}; o vídeo abre direto (HLS/MP4)." });
                return new() { Ok = true, Site = site, Report = report };
            }
            catch (Exception e) { report.Add(new() { Agent = "players", Name = "Players do site", Ok = false, Detail = e.Message }); }
        }
        else report.Add(new() { Agent = "players", Name = "Players do site", Ok = false, Detail = "Não achei lista de episódios nem players nesta página." });

        sites.Mark(host, false);
        return new() { Ok = false, Report = report };
    }

    static string SiteName(string html, string host)
    {
        var m = Regex.Match(html, @"<meta property=""og:site_name"" content=""([^""]*)""");
        var name = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
        return name.Length > 0 ? name : host;
    }

    // Idiomas do site: atributo lang/og:locale e palavras típicas de cada língua.
    public static List<string> DetectLangs(string html)
    {
        var h = html.ToLowerInvariant();
        var attr = Regex.Match(h, @"<html[^>]*\slang=[""']?([a-z][a-z-]*)").Groups[1].Value;
        var locale = Regex.Match(h, @"og:locale[""']\s+content=[""']([a-z_]+)").Groups[1].Value;
        var langs = new List<string>();
        if (attr.StartsWith("pt") || locale.StartsWith("pt") || Regex.IsMatch(h, @"legendado|dublado|portugu[eê]s|\bpt-br\b")) langs.Add("pt-BR");
        if (attr.StartsWith("en") || locale.StartsWith("en") || Regex.IsMatch(h, @"\bsubbed\b|\bdubbed\b|english (?:sub|dub)")) langs.Add("en");
        return langs;
    }

    // Confere que o vídeo abre de verdade: pede só o primeiro pedaço (Range) e
    // lê o suficiente pra saber que veio vídeo (ou uma playlist HLS válida).
    public static async Task<bool> StreamOk(string url, string? referer)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", Resolvers.BrowserUa);
            req.Headers.TryAddWithoutValidation("Range", "bytes=0-262143");
            req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "video"); // CDNs como a Akamai do TopAnimes exigem
            req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "no-cors");
            if (referer != null) req.Headers.TryAddWithoutValidation("Referer", referer);
            using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if ((int)res.StatusCode is not (200 or 206)) return false;
            var playlist = Regex.IsMatch(url, @"\.m3u8($|\?)", RegexOptions.IgnoreCase) || (res.Content.Headers.ContentType?.MediaType ?? "").Contains("mpegurl");
            await using var stream = await res.Content.ReadAsStreamAsync(cts.Token);
            var buf = new byte[8192];
            var n = await stream.ReadAsync(buf, cts.Token);
            if (n <= 0) return false;
            return !playlist || Encoding.UTF8.GetString(buf, 0, n).Contains("#EXTM3U");
        }
        catch { return false; }
    }
}
