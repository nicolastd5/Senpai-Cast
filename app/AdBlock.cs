using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace SenpaiCast;

// Regra de rede com opções (tipo de recurso, terceiros, domínio da página).
sealed class AdRule
{
    public bool Allow;
    public bool ThirdPartyOnly;
    public bool FirstPartyOnly;
    public int Types; // 0 = qualquer tipo
    public HashSet<string>? PageOnly;
    public HashSet<string>? PageSkip;
}

// Filtro de anúncios do navegador embutido. Lê listas de hosts ("0.0.0.0 dominio"),
// regras EasyList/AdGuard de domínio (||dominio^, exceções @@||dominio^ e opções
// simples: $third-party, tipos de recurso, domain=) e regras cosméticas
// (##seletor e dominio,dominio##seletor). Regras que não dá para avaliar com
// segurança (regex, padrões de caminho, opções desconhecidas) são ignoradas:
// melhor deixar passar um anúncio do que quebrar o site.
sealed class AdFilter
{
    const int TDoc = 1, TScript = 2, TImage = 4, TStyle = 8, TXhr = 16, TMedia = 32, TFont = 64, TSub = 128, TObject = 256, TSocket = 512, TPing = 1024, TOther = 2048, TPopup = 4096;
    const int TAll = TDoc | TScript | TImage | TStyle | TXhr | TMedia | TFont | TSub | TObject | TSocket | TPing | TOther | TPopup;

    static readonly Regex HostLike = new(@"^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]*[a-z0-9])?)+$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    static readonly string[] BadSelectors = { ":has-text(", ":upward(", ":xpath(", ":style(", ":remove(", ":matches-", ":watch-", ":others(", "[-ext-", "+js(", ":nth-ancestor(", ":contains(", ":if(", ":if-not(" };

    readonly HashSet<string> _block = new(StringComparer.OrdinalIgnoreCase); // ||dominio^ sem opções
    readonly HashSet<string> _allow = new(StringComparer.OrdinalIgnoreCase); // @@||dominio^ sem opções
    readonly Dictionary<string, List<AdRule>> _rules = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _allowPages = new(StringComparer.OrdinalIgnoreCase); // @@||dominio^$document
    readonly HashSet<string> _noCosmetic = new(StringComparer.OrdinalIgnoreCase); // @@||dominio^$elemhide/generichide
    readonly Dictionary<string, List<string>> _cosmetic = new(StringComparer.OrdinalIgnoreCase);
    readonly List<string> _cosmeticGeneric = new();
    readonly HashSet<string> _genericSeen = new(StringComparer.Ordinal);

    public int Domains => _block.Count;
    public int Rules { get; private set; }
    public int CosmeticRules { get; private set; }

    public void AddText(string text)
    {
        using var reader = new StringReader(text);
        for (string? line; (line = reader.ReadLine()) != null;) AddLine(line);
    }

    public void AddLine(string raw)
    {
        var s = raw.Trim();
        if (s.Length == 0 || s[0] == '!' || s[0] == '[') return;
        if (s.Contains("#@#", StringComparison.Ordinal) || s.Contains("#?#", StringComparison.Ordinal) || s.Contains("#$#", StringComparison.Ordinal) || s.Contains("#%#", StringComparison.Ordinal)) return;
        var ci = s.IndexOf("##", StringComparison.Ordinal);
        if (ci >= 0) { AddCosmetic(s[..ci], s[(ci + 2)..]); return; }
        if (s[0] == '#') return;
        if (s.StartsWith("@@", StringComparison.Ordinal)) { AddNetwork(s[2..], true); return; }
        var sp = s.IndexOfAny(new[] { ' ', '\t' });
        if (sp > 0 && IsHostsIp(s[..sp])) { AddHost(s[(sp + 1)..].Trim(), true); return; }
        if (s.StartsWith("||", StringComparison.Ordinal)) { AddNetwork(s, false); return; }
    }

    static bool IsHostsIp(string s) => s is "0.0.0.0" or "127.0.0.1" or "::" or "::1";

    void AddHost(string host, bool block)
    {
        var sp = host.IndexOfAny(new[] { ' ', '\t', '#' });
        if (sp >= 0) host = host[..sp];
        host = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (!HostLike.IsMatch(host) || !hasLetter(host)) return; // IPs, localhost e curingas ficam de fora
        if (block) _block.Add(host); else _allow.Add(host);
    }

    static bool hasLetter(string s)
    {
        foreach (var c in s) if (c is >= 'a' and <= 'z') return true;
        return false;
    }

    void AddNetwork(string s, bool allow)
    {
        if (!s.StartsWith("||", StringComparison.Ordinal)) return;
        var body = s[2..];
        var opt = "";
        var dollar = body.IndexOf('$');
        if (dollar >= 0) { opt = body[(dollar + 1)..]; body = body[..dollar]; }
        if (body.EndsWith("^", StringComparison.Ordinal)) body = body[..^1];
        if (!HostLike.IsMatch(body)) return; // caminhos, wildcards e regex ficam de fora
        var host = body.ToLowerInvariant();
        if (opt.Length == 0)
        {
            if (allow) _allow.Add(host); else _block.Add(host);
            return;
        }
        var rule = new AdRule { Allow = allow };
        int posMask = 0, negMask = 0;
        HashSet<string>? pageOnly = null, pageSkip = null;
        var elemhide = false;
        foreach (var rawOpt in opt.Split(','))
        {
            var o = rawOpt.Trim().ToLowerInvariant();
            if (o.Length == 0) return;
            switch (o)
            {
                case "third-party": case "3p": rule.ThirdPartyOnly = true; break;
                case "~third-party": case "~3p": rule.FirstPartyOnly = true; break;
                case "important": case "all": break; // não restringem o que casar
                case "elemhide": case "ehide": case "generichide": case "ghide":
                    if (!allow) return; // só existe como exceção
                    elemhide = true; break;
                case "document": case "doc": posMask |= TDoc; break;
                case "script": posMask |= TScript; break;
                case "image": posMask |= TImage; break;
                case "stylesheet": case "css": posMask |= TStyle; break;
                case "xmlhttprequest": case "xhr": posMask |= TXhr; break;
                case "media": posMask |= TMedia; break;
                case "font": posMask |= TFont; break;
                case "subdocument": case "frame": posMask |= TSub; break;
                case "object": posMask |= TObject; break;
                case "websocket": posMask |= TSocket; break;
                case "ping": posMask |= TPing; break;
                case "other": posMask |= TOther; break;
                case "popup": posMask |= TPopup; break;
                case "~document": case "~doc": negMask |= TDoc; break;
                case "~script": negMask |= TScript; break;
                case "~image": negMask |= TImage; break;
                case "~stylesheet": case "~css": negMask |= TStyle; break;
                case "~xmlhttprequest": case "~xhr": negMask |= TXhr; break;
                case "~media": negMask |= TMedia; break;
                case "~font": negMask |= TFont; break;
                case "~subdocument": case "~frame": negMask |= TSub; break;
                case "~object": negMask |= TObject; break;
                case "~websocket": negMask |= TSocket; break;
                case "~ping": negMask |= TPing; break;
                case "~other": negMask |= TOther; break;
                case "~popup": negMask |= TPopup; break;
                default:
                    if (o.StartsWith("domain=", StringComparison.Ordinal))
                    {
                        foreach (var part in o[7..].Split('|'))
                        {
                            var d = part.Trim();
                            if (d.Length == 0) return;
                            var neg = d[0] == '~';
                            if (neg) d = d[1..];
                            if (!HostLike.IsMatch(d)) return;
                            d = d.ToLowerInvariant();
                            if (neg) (pageSkip ??= new(StringComparer.OrdinalIgnoreCase)).Add(d);
                            else (pageOnly ??= new(StringComparer.OrdinalIgnoreCase)).Add(d);
                        }
                    }
                    else return; // opção que não sabemos avaliar: ignora a regra inteira
                    break;
            }
        }
        if (elemhide)
        {
            _noCosmetic.Add(host);
            if (posMask == 0 && negMask == 0 && !rule.ThirdPartyOnly && !rule.FirstPartyOnly && pageOnly == null && pageSkip == null) return;
        }
        rule.Types = posMask != 0 ? posMask & ~negMask : (negMask != 0 ? TAll & ~negMask : 0);
        rule.PageOnly = pageOnly;
        rule.PageSkip = pageSkip;
        if (allow && rule.Types == TDoc && !rule.ThirdPartyOnly && !rule.FirstPartyOnly && pageOnly == null && pageSkip == null)
        {
            _allowPages.Add(host); // exceção de documento: não filtra nada nessa página
            return;
        }
        if (rule.Types == 0 && !rule.ThirdPartyOnly && !rule.FirstPartyOnly && pageOnly == null && pageSkip == null)
        {
            if (allow) _allow.Add(host); else _block.Add(host);
            return;
        }
        if (!_rules.TryGetValue(host, out var list)) _rules[host] = list = new();
        list.Add(rule);
        Rules++;
    }

    void AddCosmetic(string left, string right)
    {
        var sel = right.Trim();
        if (!ValidSelector(sel)) return;
        left = left.Trim();
        if (left.Length == 0)
        {
            if (_genericSeen.Add(sel)) { _cosmeticGeneric.Add(sel); CosmeticRules++; }
            return;
        }
        var doms = new List<string>();
        foreach (var part in left.Split(','))
        {
            var d = part.Trim().ToLowerInvariant();
            if (!HostLike.IsMatch(d)) return; // ~dominio, curinga ou entidade: ignora a linha
            doms.Add(d);
        }
        if (doms.Count > 50) return; // listas gigantes de sites: fora
        foreach (var d in doms)
        {
            if (!_cosmetic.TryGetValue(d, out var list)) _cosmetic[d] = list = new();
            if (!list.Contains(sel)) { list.Add(sel); CosmeticRules++; }
        }
    }

    static bool ValidSelector(string sel)
    {
        if (sel.Length == 0 || sel.Length > 300) return false;
        if (sel[0] == '#' && (sel.Length < 2 || !(char.IsLetterOrDigit(sel[1]) || sel[1] == '_' || sel[1] == '-'))) return false;
        foreach (var ch in sel)
            if (ch < 0x20 || ch == '{' || ch == '}' || ch == '<' || ch == '\\' || ch == ';') return false;
        if (sel.Contains("##", StringComparison.Ordinal) || sel.Contains("# ", StringComparison.Ordinal)) return false;
        foreach (var bad in BadSelectors)
            if (sel.Contains(bad, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    static bool InHosts(HashSet<string> set, string host)
    {
        if (set.Count == 0 || host.Length == 0) return false;
        for (var h = host; ;)
        {
            if (set.Contains(h)) return true;
            var dot = h.IndexOf('.');
            if (dot < 0) return false;
            h = h[(dot + 1)..];
        }
    }

    static bool InAnyRule(List<AdRule> rules, bool allow, int typeFlag, bool thirdParty, string pageHost)
    {
        foreach (var r in rules)
        {
            if (r.Allow != allow) continue;
            if (r.Types != 0 && (r.Types & typeFlag) == 0) continue;
            if (r.ThirdPartyOnly && !thirdParty) continue;
            if (r.FirstPartyOnly && thirdParty) continue;
            if (r.PageOnly != null && !InHosts(r.PageOnly, pageHost)) continue;
            if (r.PageSkip != null && InHosts(r.PageSkip, pageHost)) continue;
            return true;
        }
        return false;
    }

    static bool MatchesRules(Dictionary<string, List<AdRule>> rules, bool allow, string host, int typeFlag, bool thirdParty, string pageHost)
    {
        if (rules.Count == 0) return false;
        for (var h = host; ;)
        {
            if (rules.TryGetValue(h, out var list) && InAnyRule(list, allow, typeFlag, thirdParty, pageHost)) return true;
            var dot = h.IndexOf('.');
            if (dot < 0) return false;
            h = h[(dot + 1)..];
        }
    }

    static string HostOf(string? url) => Uri.TryCreate(url ?? "", UriKind.Absolute, out var u) ? u.Host.ToLowerInvariant() : "";

    static string StripWww(string host) => host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;

    static bool FirstParty(string host, string pageHost)
    {
        if (pageHost.Length == 0) return true;
        var a = StripWww(host);
        var b = StripWww(pageHost);
        return a == b || a.EndsWith("." + b, StringComparison.Ordinal) || b.EndsWith("." + a, StringComparison.Ordinal);
    }

    static int TypeFlag(string type) => type switch
    {
        "document" => TDoc,
        "script" => TScript,
        "image" => TImage,
        "stylesheet" or "css" => TStyle,
        "xmlhttprequest" or "xhr" => TXhr,
        "media" => TMedia,
        "font" => TFont,
        "subdocument" or "frame" => TSub,
        "object" => TObject,
        "websocket" => TSocket,
        "ping" => TPing,
        "popup" => TPopup,
        _ => TOther,
    };

    // A página inteira está liberada (exceção $document)?
    public bool IsPageAllowed(string host) => InHosts(_allowPages, host.ToLowerInvariant());

    public bool IsBlocked(string url, string pageUrl, string type = "other")
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https")) return false;
        var host = u.Host.ToLowerInvariant();
        if (host.Length == 0) return false;
        var pageHost = HostOf(pageUrl);
        if (pageHost.Length > 0 && InHosts(_allowPages, pageHost)) return false;
        var third = !FirstParty(host, pageHost);
        var flag = TypeFlag(type);
        if (InHosts(_allow, host) || MatchesRules(_rules, true, host, flag, third, pageHost)) return false;
        return InHosts(_block, host) || MatchesRules(_rules, false, host, flag, third, pageHost);
    }

    // CSS para esconder os elementos que as regras cosméticas mandam.
    public string? CssFor(string pageHost)
    {
        var host = pageHost.ToLowerInvariant();
        if (InHosts(_allowPages, host) || InHosts(_noCosmetic, host)) return null;
        var sb = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(IEnumerable<string> list)
        {
            foreach (var sel in list)
                if (seen.Add(sel)) sb.Append(sel).Append("{display:none!important}\n");
        }
        Add(_cosmeticGeneric);
        for (var h = host; ;)
        {
            if (_cosmetic.TryGetValue(h, out var list)) Add(list);
            var dot = h.IndexOf('.');
            if (dot < 0) break;
            h = h[(dot + 1)..];
        }
        return sb.Length == 0 ? null : sb.ToString();
    }
}

// Listas de anúncios usadas pelo navegador embutido: baixadas das fontes oficiais,
// guardadas em %LOCALAPPDATA%\SenpaiCast\adblock e atualizadas a cada 7 dias.
// Enquanto baixam (ou sem internet), vale o cache antigo ou a lista mínima embutida.
static class AdBlock
{
    public static readonly (string name, string url)[] Sources =
    {
        ("AdGuard DNS", "https://adguardteam.github.io/AdGuardSDNSFilter/Filters/filter.txt"),
        ("StevenBlack", "https://raw.githubusercontent.com/StevenBlack/hosts/master/hosts"),
        ("Peter Lowe", "https://pgl.yoyo.org/adservers/serverlist.php?hostformat=hosts&showintro=0&mimetype=plaintext"),
        ("EasyList", "https://easylist.to/easylist/easylist.txt"),
        ("EasyPrivacy", "https://easylist.to/easylist/easyprivacy.txt"),
    };

    static readonly string[] FallbackRules =
    {
        "||doubleclick.net^", "||googlesyndication.com^", "||googleadservices.com^", "||adservice.google.com^",
        "||adnxs.com^", "||quantserve.com^", "||scorecardresearch.com^", "||popads.net^", "||popcash.net^",
        "||propellerads.com^", "||onclickads.net^", "||hilltopads.net^", "||exoclick.com^", "||adsterra.com^",
        "||profitableratecpm.com^", "||highperformanceformat.com^", "||smooth-survey.com^", "||driverhugoverblown.com^",
        "||taboola.com^", "||outbrain.com^", "||criteo.com^", "||mgid.com^", "||zedo.com^", "||adcash.com^",
    };

    // Script injetado nas páginas (com o adblock ligado): esconde overlays de anúncio
    // que cobrem a tela e destrava a rolagem presa por modal, sem tocar em vídeo/iframe.
    public const string CleanScript = """
(() => {
  if (window.__senpaiClean) return;
  window.__senpaiClean = 1;
  const clean = () => {
    try {
      for (const n of document.querySelectorAll('div,section,aside,ins,a')) {
        const cs = getComputedStyle(n);
        if (cs.position !== 'fixed' && cs.position !== 'absolute') continue;
        if (+cs.zIndex < 500 || cs.display === 'none') continue;
        const r = n.getBoundingClientRect();
        if (r.width * r.height < innerWidth * innerHeight * 0.6) continue;
        if (cs.backgroundColor === 'rgba(0, 0, 0, 0)' && !(cs.backgroundImage || '').startsWith('url')) continue;
        if (n.querySelector('video,iframe')) continue;
        n.style.setProperty('display', 'none', 'important');
      }
      if (getComputedStyle(document.body).overflow === 'hidden' && !document.querySelector('video')) {
        document.documentElement.style.setProperty('overflow', 'auto', 'important');
        document.body.style.setProperty('overflow', 'auto', 'important');
      }
    } catch {}
  };
  addEventListener('DOMContentLoaded', clean, { once: true });
  setTimeout(clean, 800);
  setTimeout(clean, 2500);
  addEventListener('beforeunload', (e) => e.stopImmediatePropagation(), true);
  try { window.onbeforeunload = null; } catch {}
})();
""";

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(40) };
    static readonly object Gate = new();
    static Task? _task;
    static AdFilter? _current;

    public static string CacheDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SenpaiCast", "adblock");

    public static AdFilter Current { get { lock (Gate) return _current ??= Fallback(); } }
    public static bool Loaded { get; private set; }

    public static AdFilter Fallback()
    {
        var f = new AdFilter();
        foreach (var line in FallbackRules) f.AddLine(line);
        return f;
    }

    public static Task EnsureLoadedAsync()
    {
        lock (Gate) return _task ??= Task.Run(RunAsync);
    }

    static async Task RunAsync()
    {
        try { await LoadAsync().ConfigureAwait(false); }
        finally { if (!Loaded) lock (Gate) _task = null; } // falhou (sem internet?): tenta de novo na próxima
    }

    static void Set(AdFilter f) { lock (Gate) { _current = f; Loaded = true; } }

    static async Task LoadAsync()
    {
        Directory.CreateDirectory(CacheDir);
        var files = Sources.Select((s, i) => (s, path: Path.Combine(CacheDir, $"{i}.txt"))).ToList();
        // O que já está em cache vale na hora; o que falta ou passou de 7 dias é baixado.
        var ready = files.Where(f => File.Exists(f.path)).ToList();
        if (ready.Count > 0) Set(Build(ready.Select(f => File.ReadAllText(f.path))));
        var stale = files.Where(f => !File.Exists(f.path) || DateTime.UtcNow - File.GetLastWriteTimeUtc(f.path) > TimeSpan.FromDays(7)).ToList();
        if (stale.Count == 0) return;
        foreach (var (s, path) in stale)
        {
            try
            {
                using var res = await Http.GetAsync(s.url).ConfigureAwait(false);
                if (!res.IsSuccessStatusCode) continue;
                var text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (text.Length < 1000) continue;
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, text);
                File.Move(tmp, path, overwrite: true);
            }
            catch { }
        }
        var all = files.Where(f => File.Exists(f.path)).Select(f => File.ReadAllText(f.path)).ToList();
        if (all.Count > 0) Set(Build(all));
    }

    static AdFilter Build(IEnumerable<string> texts)
    {
        var f = new AdFilter();
        foreach (var t in texts) f.AddText(t);
        return f;
    }
}
