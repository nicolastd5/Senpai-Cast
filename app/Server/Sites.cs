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
    public string Kind { get; set; } = "wp"; // wp | direct
    public string Origin { get; set; } = "";
    public string Sample { get; set; } = "";
    public int Episodes { get; set; }
    public bool Ok { get; set; }
    public long AddedAt { get; set; }
    public long LastCheck { get; set; }
}

// Sites que os agentes avaliaram e aprovaram, persistidos em sites.json. Os
// nativos (AnimeFire &c.) não passam por aqui: já têm resolvedor próprio.
sealed class SiteStore
{
    public static readonly (string host, string name, string kind)[] Builtin =
    {
        ("animefire.one", "AnimeFire", "api"),
        ("animesonlinecc.to", "AnimesOnline", "wp"),
        ("animesonline.cloud", "AnimesOnline.cloud", "wp"),
        ("infinitefansub.com", "Infinite Fansub", "direct"),
        ("topanimes.org", "TopAnimes", "tap"),
    };

    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.Never, WriteIndented = true };
    readonly string? _file;
    readonly object _gate = new();
    public List<SiteEntry> Items { get; private set; } = new();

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
            }
        }
        catch { }
    }

    public static string NormalHost(string host) => Regex.Replace(host.ToLowerInvariant(), @"^www\.", "");

    void Save()
    {
        if (_file == null) return;
        try { File.WriteAllText(_file, JsonSerializer.Serialize(new { sites = Items }, Json)); } catch { }
    }

    public SiteEntry? ForHost(string host) { lock (_gate) return Items.FirstOrDefault(s => s.Host == NormalHost(host)); }

    public SiteEntry Upsert(string host, string name, string kind, string origin, string sample, int episodes)
    {
        lock (_gate)
        {
            host = NormalHost(host);
            var s = Items.FirstOrDefault(x => x.Host == host);
            if (s == null) { s = new SiteEntry { Host = host, AddedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }; Items.Add(s); }
            s.Name = name; s.Kind = kind; s.Origin = origin; s.Sample = sample; s.Episodes = episodes;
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

    public void Remove(string host) { lock (_gate) { Items = Items.Where(x => x.Host != NormalHost(host)).ToList(); Save(); } }

    public object PublicList()
    {
        lock (_gate)
        {
            var list = Builtin.Select(b => (object)new { host = b.host, name = b.name, kind = b.kind, builtin = true, ok = true, episodes = (int?)null, lastCheck = (long?)null }).ToList();
            list.AddRange(Items.OrderByDescending(s => s.AddedAt).Select(s => (object)new { host = s.Host, name = s.Name, kind = s.Kind, builtin = false, ok = s.Ok, episodes = (int?)s.Episodes, lastCheck = (long?)s.LastCheck }));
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

    public static async Task<ProbeResult> Probe(string url, SiteStore sites)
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
                var site = sites.Upsert(host, SiteName(html, host), "wp", origin, url, episodes.Count);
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
                var site = sites.Upsert(host, SiteName(html, host), "direct", origin, url, links.Count);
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
        var epLike = Resolvers.IsEpisodeLikeUrl(url) || Regex.IsMatch(html, @"id=[""']source-player-\d+[""']", RegexOptions.IgnoreCase);
        if (epLike || listed.Count > 0)
        {
            try
            {
                var sampleEp = epLike ? url : listed[0].Id;
                var stream = await Resolvers.EmbedStreamFromPage(sampleEp, verify: true);
                if (stream == null) throw new Exception(epLike
                    ? "Achei players nesta página, mas nenhum vídeo abriu (bloqueado ou fora do ar)."
                    : "Achei a lista de episódios, mas o vídeo do 1º não abriu (bloqueado ou fora do ar).");
                var count = !epLike && listed.Count > 0 ? listed.Count : 1;
                var site = sites.Upsert(host, SiteName(html, host), "players", origin, url, count);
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
        var name = m.Groups[1].Value.Trim();
        return name.Length > 0 ? name : host;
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
