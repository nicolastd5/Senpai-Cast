using System.Diagnostics;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MIDIATV;

// Janela nativa com a interface do MIDIATV (a mesma página do remote do celular).
// Fechar a janela só esconde na bandeja; o servidor continua rodando.
sealed class MidiForm : Form
{
    readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(2) };

    public MidiForm()
    {
        Text = "MIDIATV";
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
            var userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MIDIATV", "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, userData);
            await _web.EnsureCoreWebView2Async(env);
            var s = _web.CoreWebView2.Settings;
            s.AreDefaultContextMenusEnabled = false;
            s.AreDevToolsEnabled = false;
            s.IsStatusBarEnabled = false;
            await WaitServerAsync();
            _web.CoreWebView2.Navigate("http://localhost:8090");
        }
        catch (Exception e)
        {
            MessageBox.Show("Não consegui abrir a janela: " + e.Message + "\nVou abrir no navegador.", "MIDIATV", MessageBoxButtons.OK, MessageBoxIcon.Warning);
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
}