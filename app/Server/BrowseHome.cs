using System.Net;
using System.Text;
using System.Text.Json;

namespace SenpaiCast.Server;

// Página inicial do navegador embutido: lista os sites suportados em cartões.
// É servida em /browse e não precisa de senha (não expõe nada além dos hosts).
static class BrowseHome
{
    public static string Html(object sites, bool en = false)
    {
        var cards = new StringBuilder();
        var arr = JsonSerializer.SerializeToElement(sites);
        if (arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in arr.EnumerateArray())
            {
                var host = s.TryGetProperty("host", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() ?? "" : "";
                if (host.Length == 0) continue;
                var name = s.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? host : host;
                var langs = s.TryGetProperty("langs", out var l) && l.ValueKind == JsonValueKind.Array
                    ? string.Join(" + ", l.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrEmpty(x)))
                    : "";
                var sub = host + (langs.Length > 0 ? " · " + langs : "");
                cards.Append($"<a href=\"https://{WebUtility.HtmlEncode(host)}/\"><strong>{WebUtility.HtmlEncode(name)}</strong><span>{WebUtility.HtmlEncode(sub)}</span></a>\n");
            }
        }
        var page = en ? Template.Replace("lang=\"pt-BR\"", "lang=\"en\"").Replace("Navegar nos sites", "Browse the sites") : Template;
        return page.Replace("<!--hint-->", en ? HintEn : Hint).Replace("<!--cards-->", cards.ToString());
    }

    const string Hint = "Abra um site, ache o anime e, na página do episódio, clique em <strong>Usar este link</strong> na barra de cima. O Senpai Cast reconhece o link e continua dali. Para um site novo, digite o endereço na barra de cima.";
    const string HintEn = "Open a site, find the anime and, on the episode page, click <strong>Use this link</strong> in the bar above. Senpai Cast recognizes the link and takes it from there. For a new site, type the address in the bar above.";
    const string Template = """
<!doctype html>
<html lang="pt-BR"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>Sites — Senpai Cast</title>
<style>
:root{color-scheme:dark}
*{box-sizing:border-box}
body{margin:0;padding:28px clamp(16px,4vw,48px);background:#10151c;color:#e8edf4;font:15px/1.5 "Segoe UI",system-ui,sans-serif}
h1{margin:0 0 6px;font-size:22px}
p.hint{margin:0 0 22px;color:#93a1b5;max-width:72ch}
.grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(230px,1fr));gap:12px}
a{display:flex;flex-direction:column;gap:2px;padding:14px 16px;border:1px solid #2a3442;border-radius:12px;background:#161d27;color:inherit;text-decoration:none}
a:hover,a:focus-visible{border-color:#4c8dff;background:#1b2533;outline:none}
a strong{font-size:15px}
a span{font-size:12px;color:#93a1b5}
</style></head>
<body>
<h1>Navegar nos sites</h1>
<p class="hint"><!--hint--></p>
<div class="grid">
<!--cards--></div>
</body></html>
""";
}
