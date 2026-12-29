using System.Diagnostics;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace SenpaiCast;

// Janela nativa com a interface do Senpai Cast (a mesma página do remote do celular)
// e com o painel "Navegar": um segundo WebView2 com bloqueador de anúncios (listas
// de hosts/EasyList baixadas em cache) para achar o anime no próprio site e mandar
// o link para o app. Fechar a janela só esconde na bandeja; o servidor continua.
sealed class MidiForm : Form
{
    readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    readonly WebView2 _browse = new() { Dock = DockStyle.Fill, Visible = false };
    readonly Panel _bar = new() { Dock = DockStyle.Top, Height = 46, BackColor = Color.FromArgb(24, 30, 39), Visible = false };
    readonly Button _back, _fwd, _reload, _go, _use, _close;
    readonly CheckBox _adblock;
    readonly Label _note;
    readonly TextBox _addr;
    readonly ToolTip _tips = new();
    readonly System.Windows.Forms.Timer _noteTimer = new() { Interval = 4000 };
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(2) };
    static readonly string AdBlockFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SenpaiCast", "adblock.txt");

    readonly ContextMenuStrip _menu;
    Task<CoreWebView2Environment>? _envTask;
    Task<bool>? _browseInit;
    bool _browseReady;
    string _pageUrl = "";

    public MidiForm(ContextMenuStrip menu, string title)
    {
        _menu = menu;
        Text = title;
        ClientSize = new Size(1200, 800);
        MinimumSize = new Size(940, 620);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(16, 21, 28);
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        _back = BarButton();
        _fwd = BarButton();
        _reload = BarButton();
        _go = BarButton();
        _use = BarButton();
        _close = BarButton();
        _adblock = new CheckBox
        {
            AutoSize = false, Checked = AdBlockOn(), BackColor = Color.Transparent,
            ForeColor = Color.FromArgb(232, 237, 244), Font = new Font("Segoe UI", 9.5f),
        };
        _addr = new TextBox
        {
            BorderStyle = BorderStyle.FixedSingle, BackColor = Color.FromArgb(16, 21, 28),
            ForeColor = Color.FromArgb(232, 237, 244), Font = new Font("Segoe UI", 10.5f),
        };
        _note = new Label { AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.FromArgb(240, 179, 90), Font = new Font("Segoe UI", 9f) };
        SetTexts();
        _bar.Controls.AddRange(new Control[] { _addr, _back, _fwd, _reload, _go, _adblock, _use, _close, _note });
        _bar.Resize += (_, _) => LayoutBar();
        _back.Click += (_, _) => Go(-1);
        _fwd.Click += (_, _) => Go(1);
        _reload.Click += (_, _) => _browse.CoreWebView2?.Reload();
        _go.Click += (_, _) => NavigateFromAddress();
        _addr.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; NavigateFromAddress(); } };
        _use.Click += (_, _) => UseCurrentLink();
        _close.Click += (_, _) => CloseBrowse();
        _adblock.CheckedChanged += (_, _) => OnAdBlockToggle();
        _noteTimer.Tick += (_, _) => { _noteTimer.Stop(); _note.Text = ""; LayoutBar(); };

        // Ordem de docking: o último da coleção ancora primeiro; a barra (Top) fica acima dos Fill.
        Controls.Add(_web);
        Controls.Add(_browse);
        Controls.Add(_bar);
        Load += async (_, _) => await InitAsync();
        FormClosing += (_, e) =>
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
        };
    }

    public void SetTexts()
    {
        void Set(Button b, string text, string tip) { b.Text = text; _tips.SetToolTip(b, tip); }
        Set(_back, "←", L.T("Voltar", "Back"));
        Set(_fwd, "→", L.T("Avançar", "Forward"));
        Set(_reload, "⟳", L.T("Recarregar", "Reload"));
        Set(_go, L.T("Ir", "Go"), L.T("Abrir o endereço", "Open the address"));
        Set(_use, L.T("Usar este link", "Use this link"), L.T("Mandar o endereço atual para o Senpai Cast", "Send the current address to Senpai Cast"));
        Set(_close, L.T("Fechar", "Close"), L.T("Voltar para o Senpai Cast", "Back to Senpai Cast"));
        _adblock.Text = L.T("Bloquear anúncios", "Block ads");
    }

    static Button BarButton()
    {
        var b = new Button
        {
            FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(38, 48, 62),
            ForeColor = Color.FromArgb(232, 237, 244), Font = new Font("Segoe UI", 9.5f), TabStop = false,
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(56, 70, 90);
        return b;
    }

    // Um único ambiente para as duas WebViews (mesmo user data folder não pode ser criado em paralelo).
    Task<CoreWebView2Environment> EnvAsync() => _envTask ??= CoreWebView2Environment.CreateAsync(
        null, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SenpaiCast", "WebView2"));

    async Task InitAsync()
    {
        try
        {
            await _web.EnsureCoreWebView2Async(await EnvAsync());
            var s = _web.CoreWebView2.Settings;
            s.AreDefaultContextMenusEnabled = false;
            s.AreDevToolsEnabled = false;
            s.IsStatusBarEnabled = false;
            _web.CoreWebView2.WebMessageReceived += OnWebMessage;
            await WaitServerAsync();
            _web.CoreWebView2.Navigate("http://localhost:8090");
        }
        catch (Exception e)
        {
            MessageBox.Show(L.T("Não consegui abrir a janela: ", "Could not open the window: ") + e.Message + L.T("\nVou abrir no navegador.", "\nOpening it in the browser instead."), "Senpai Cast", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            OpenBrowser();
            Hide();
        }
    }

    static async Task WaitServerAsync()
    {
        for (int i = 0; i < 60; i++)
        {
            try { using var r = await Http.GetAsync("http://localhost:8090"); if ((int)r.StatusCode < 500) return; } catch { }
            await Task.Delay(500);
        }
    }

    public static void OpenBrowser()
    {
        try { Process.Start(new ProcessStartInfo { FileName = "http://localhost:8090", UseShellExecute = true }); } catch { }
    }

    // ---- Painel "Navegar" (navegador embutido com adblock) ----
    void LayoutBar()
    {
        if (_bar.ClientSize.Width <= 0) return;
        int x = _bar.ClientSize.Width - 8, h = 30, y = (_bar.Height - h) / 2;
        void Right(Control c, int w, int padTop = 0)
        {
            x -= w;
            c.SetBounds(x, y + padTop, w, h - padTop);
            x -= 6;
        }
        Right(_close, 68);
        Right(_use, 116);
        Right(_adblock, 132, 4);
        Right(_reload, 34);
        Right(_fwd, 34);
        Right(_back, 34);
        Right(_go, 34);
        var noteW = _note.Text.Length > 0 ? Math.Min(260, TextRenderer.MeasureText(_note.Text, _note.Font).Width + 10) : 0;
        if (noteW > 0) Right(_note, noteW);
        _addr.SetBounds(8, y + 1, Math.Max(60, x - 8), h - 2);
    }

    void ShowNote(string text)
    {
        _note.Text = text;
        LayoutBar();
        _noteTimer.Stop();
        _noteTimer.Start();
    }

    async Task ShowBrowseAsync()
    {
        if (!await EnsureBrowseAsync()) return;
        if (_adblock.Checked) _ = AdBlock.EnsureLoadedAsync();
        _web.Visible = false;
        _bar.Visible = true;
        _browse.Visible = true;
        LayoutBar();
        var cw = _browse.CoreWebView2;
        if (string.IsNullOrEmpty(cw.Source) || cw.Source == "about:blank" || cw.Source.StartsWith("http://localhost:8090/browse")) cw.Navigate("http://localhost:8090/browse" + (L.English ? "?lang=en" : ""));
        UpdateBrowseChrome();
        _browse.Focus();
    }

    void CloseBrowse()
    {
        _browse.Visible = false;
        _bar.Visible = false;
        _web.Visible = true;
        _web.Focus();
    }

    public void OpenBrowse() => _ = ShowBrowseAsync();

    async Task<bool> EnsureBrowseAsync()
    {
        if (_browseReady && _browse.CoreWebView2 != null) return true;
        if (_browseInit != null) return await _browseInit;
        var t = InitBrowseAsync();
        _browseInit = t;
        try { return await t; }
        finally { if (!_browseReady) _browseInit = null; } // falhou: tenta de novo no próximo clique
    }

    async Task<bool> InitBrowseAsync()
    {
        try
        {
            await _browse.EnsureCoreWebView2Async(await EnvAsync());
            var cw = _browse.CoreWebView2 ?? throw new InvalidOperationException(L.T("WebView2 indisponível.", "WebView2 is not available."));
            var s = cw.Settings;
            s.AreDefaultContextMenusEnabled = false;
            s.AreDevToolsEnabled = false;
            s.IsStatusBarEnabled = false;
            s.IsWebMessageEnabled = false; // a página de fora não fala com o app
            s.AreHostObjectsAllowed = false;
            s.IsPasswordAutosaveEnabled = false;
            s.IsGeneralAutofillEnabled = false;
            s.IsSwipeNavigationEnabled = false;
            cw.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            cw.WebResourceRequested += OnBrowseRequest;
            cw.NewWindowRequested += OnBrowseNewWindow;
            cw.NavigationStarting += OnBrowseNavigationStarting;
            cw.NavigationCompleted += OnBrowseNavigationCompleted;
            cw.SourceChanged += (_, _) => UpdateBrowseChrome();
            cw.HistoryChanged += (_, _) => UpdateBrowseChrome();
            cw.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            cw.DownloadStarting += (_, e) => e.Cancel = true;
            _browseReady = true;
            return true;
        }
        catch (Exception e)
        {
            MessageBox.Show(L.T("Não consegui abrir o navegador: ", "Could not open the browser: ") + e.Message, "Senpai Cast", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
    }

    static string ContextType(CoreWebView2WebResourceContext ctx) => ctx switch
    {
        CoreWebView2WebResourceContext.Document => "document",
        CoreWebView2WebResourceContext.Stylesheet => "stylesheet",
        CoreWebView2WebResourceContext.Image => "image",
        CoreWebView2WebResourceContext.Media => "media",
        CoreWebView2WebResourceContext.Font => "font",
        CoreWebView2WebResourceContext.Script => "script",
        CoreWebView2WebResourceContext.XmlHttpRequest => "xmlhttprequest",
        CoreWebView2WebResourceContext.Fetch => "xmlhttprequest",
        CoreWebView2WebResourceContext.Websocket => "websocket",
        CoreWebView2WebResourceContext.Ping => "ping",
        _ => "other",
    };

    // Bloqueio de requisições pela lista (roda na thread da janela: só hash lookups).
    void OnBrowseRequest(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (!_adblock.Checked) return;
        try
        {
            var filter = AdBlock.Current;
            if (!filter.IsBlocked(e.Request.Uri, _pageUrl, ContextType(e.ResourceContext))) return;
            e.Response = _browse.CoreWebView2!.Environment.CreateWebResourceResponse(new MemoryStream(), 403, "Blocked", "Content-Type: text/plain");
        }
        catch { }
    }

    // Sem abas: popup nunca abre em janela nova. Clique do usuário em target=_blank
    // (link de verdade, não anúncio) abre na mesma aba; scripts de popup morrem.
    void OnBrowseNewWindow(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        try
        {
            var uri = e.Uri ?? "";
            if (!e.IsUserInitiated || string.IsNullOrEmpty(uri)) return;
            if (!uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return;
            if (_adblock.Checked && AdBlock.Current.IsBlocked(uri, _pageUrl, "popup")) return;
            _browse.CoreWebView2.Navigate(uri);
        }
        catch { }
    }

    void OnBrowseNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        var uri = e.Uri ?? "";
        if (uri == "about:blank") return;
        if (!uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            e.Cancel = true;
            return;
        }
        if (_adblock.Checked)
        {
            try
            {
                if (AdBlock.Current.IsBlocked(uri, _pageUrl, "document"))
                {
                    e.Cancel = true;
                    ShowNote(L.T("Bloqueado: ", "Blocked: ") + new Uri(uri).Host);
                    return;
                }
            }
            catch { }
        }
        _pageUrl = uri; // já vale como página atual para os pedidos da carga
    }

    async void OnBrowseNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        try { _pageUrl = _browse.CoreWebView2.Source ?? ""; } catch { }
        UpdateBrowseChrome();
        if (!_adblock.Checked || !e.IsSuccess) return;
        try
        {
            var script = AdBlock.CleanScript;
            if (Uri.TryCreate(_pageUrl, UriKind.Absolute, out var u))
            {
                var css = AdBlock.Current.CssFor(u.Host);
                if (!string.IsNullOrEmpty(css))
                    script = $"(()=>{{let s=document.getElementById('senpai-adblock');if(!s){{s=document.createElement('style');s.id='senpai-adblock';(document.head||document.documentElement).appendChild(s);}}s.textContent={JsonSerializer.Serialize(css)};}})();\n" + script;
            }
            await _browse.CoreWebView2.ExecuteScriptAsync(script);
        }
        catch { }
    }

    void UpdateBrowseChrome()
    {
        if (_browse.CoreWebView2 == null) return;
        try
        {
            if (!_addr.Focused) _addr.Text = _browse.CoreWebView2.Source ?? "";
            _back.Enabled = _browse.CoreWebView2.CanGoBack;
            _fwd.Enabled = _browse.CoreWebView2.CanGoForward;
        }
        catch { }
    }

    void Go(int delta)
    {
        try
        {
            var cw = _browse.CoreWebView2;
            if (cw == null) return;
            if (delta < 0 && cw.CanGoBack) cw.GoBack();
            else if (delta > 0 && cw.CanGoForward) cw.GoForward();
        }
        catch { }
    }

    void NavigateFromAddress()
    {
        if (_browse.CoreWebView2 == null) return;
        var text = _addr.Text.Trim();
        if (text.Length == 0) return;
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https")) return;
        _browse.CoreWebView2.Navigate(u.AbsoluteUri);
    }

    async void UseCurrentLink()
    {
        var url = _browse.CoreWebView2?.Source ?? "";
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return;
        if (url.StartsWith("http://localhost:8090", StringComparison.OrdinalIgnoreCase)) { ShowNote(L.T("Abra a página de um anime ou episódio primeiro", "Open an anime or episode page first")); return; }
        CloseBrowse();
        try { await _web.CoreWebView2.ExecuteScriptAsync($"window.senpaiUseLink && window.senpaiUseLink({JsonSerializer.Serialize(url)})"); } catch { }
    }

    static bool AdBlockOn()
    {
        try { return !File.Exists(AdBlockFile) || File.ReadAllText(AdBlockFile).Trim() != "off"; } catch { return true; }
    }

    void OnAdBlockToggle()
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(AdBlockFile)!); File.WriteAllText(AdBlockFile, _adblock.Checked ? "on" : "off"); } catch { }
        if (_adblock.Checked) _ = AdBlock.EnsureLoadedAsync();
        // Recarrega a página atual: a troca vale na hora.
        try { if (_browse.Visible && _browse.CoreWebView2 != null) _browse.CoreWebView2.Reload(); } catch { }
    }

    // Ponte pra UI web abrir o player nativo e o menu do app (só existe dentro do WebView2).
    void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            var action = root.TryGetProperty("action", out var a) ? a.GetString() : null;
            // A página roda em outro processo: o menu não percebe sozinho o clique fora nem recebe o teclado.
            if (action == "lang") L.Set(root.GetProperty("value").GetString() == "en");
            if (action == "closemenu") _menu.Close();
            if (action == "menu")
            {
                _menu.Show(_web, new Point(root.GetProperty("x").GetInt32(), root.GetProperty("y").GetInt32()), ToolStripDropDownDirection.BelowLeft);
                _menu.Focus();
            }
            if (action == "browse") _ = ShowBrowseAsync();
            if (action == "player" && root.TryGetProperty("files", out var files))
            {
                var list = new List<(string, string)>();
                foreach (var f in files.EnumerateArray())
                {
                    var path = f.GetProperty("path").GetString();
                    var label = f.TryGetProperty("label", out var l) ? l.GetString() ?? "" : "";
                    // O link é do próprio servidor: um episódio que ainda está sendo melhorado.
                    if (path != null && (path.StartsWith("http://127.0.0.1:") || File.Exists(path))) list.Add((path, label));
                }
                if (list.Count > 0) OpenPlayer(list.ToArray());
            }
        }
        catch { }
    }

    public static void OpenPlayer((string path, string label)[] files)
    {
        var form = new PlayerForm(files);
        form.Show();
    }
}
