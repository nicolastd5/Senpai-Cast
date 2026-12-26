using System.Diagnostics;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace SenpaiCast;

// Janela nativa com a interface do Senpai Cast (a mesma página do remote do celular).
// Fechar a janela só esconde na bandeja; o servidor continua rodando.
sealed class MidiForm : Form
{
    readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(2) };

    public MidiForm()
    {
        Text = "Senpai Cast";
        ClientSize = new Size(1200, 800);
        MinimumSize = new Size(940, 620);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(16, 21, 28);
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        Controls.Add(_web);
        Load += async (_, _) => await InitAsync();
        FormClosing += (_, e) =>
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
        };
    }

    async Task InitAsync()
    {
        try
        {
            var userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SenpaiCast", "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, userData);
            await _web.EnsureCoreWebView2Async(env);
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
            MessageBox.Show("Não consegui abrir a janela: " + e.Message + "\nVou abrir no navegador.", "Senpai Cast", MessageBoxButtons.OK, MessageBoxIcon.Warning);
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

    // Ponte pra UI web abrir o player nativo (só existe dentro do WebView2).
    void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("action", out var act) && act.GetString() == "player" && root.TryGetProperty("files", out var files))
            {
                var list = new List<(string, string)>();
                foreach (var f in files.EnumerateArray())
                {
                    var path = f.GetProperty("path").GetString();
                    var label = f.TryGetProperty("label", out var l) ? l.GetString() ?? "" : "";
                    if (path != null && File.Exists(path)) list.Add((path, label));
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