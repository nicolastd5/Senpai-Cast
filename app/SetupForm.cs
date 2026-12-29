namespace SenpaiCast;

// Tela de dependências: mostra o que falta e instala tudo (portátil) com um clique.
// Aparece na primeira execução (se faltar algo) e pelo menu "Dependências…" da bandeja.
sealed class SetupForm : Form
{
    readonly Setup _setup;
    readonly Action _onReady;
    readonly Func<bool> _readyCheck;
    readonly ListView _list = new() { View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.None, Dock = DockStyle.Fill, BackColor = Color.FromArgb(16, 23, 31), ForeColor = Color.FromArgb(238, 242, 246), BorderStyle = BorderStyle.None };
    readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, BackColor = Color.FromArgb(16, 23, 31), ForeColor = Color.FromArgb(147, 161, 176), BorderStyle = BorderStyle.FixedSingle, Font = new Font("Consolas", 9.5f) };
    readonly Button _install = new() { Text = L.T("⬇ Instalar automaticamente", "⬇ Install automatically"), AutoSize = true };
    readonly Button _recheck = new() { Text = L.T("Verificar novamente", "Check again"), AutoSize = true };
    readonly Button _start = new() { Text = L.T("▶ Iniciar Senpai Cast", "▶ Start Senpai Cast"), AutoSize = true };

    public SetupForm(Setup setup, Action onReady, Func<bool>? readyCheck = null)
    {
        _setup = setup; _onReady = onReady; _readyCheck = readyCheck ?? (() => setup.Ready);
        Text = L.T("Senpai Cast — Dependências", "Senpai Cast — Dependencies");
        ClientSize = new Size(640, 560);
        MinimumSize = new Size(560, 460);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(15, 20, 27);
        ForeColor = Color.FromArgb(238, 242, 246);
        Font = new Font("Segoe UI", 10f);
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        _list.Columns.Add(L.T("Dependência", "Dependency"), 220);
        _list.Columns.Add("Status", 360);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Padding = new Padding(0, 12, 0, 0) };
        StyleButton(_install, true);
        StyleButton(_recheck, false);
        StyleButton(_start, true);
        buttons.Controls.AddRange(new Control[] { _install, _recheck, _start });

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(18) };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 150));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 64));
        var title = new Label { Text = L.T("O Senpai Cast precisa de alguns componentes. Tudo é instalado dentro da pasta do projeto (portátil), sem mexer no sistema.", "Senpai Cast needs a few components. Everything is installed inside the program folder (portable), without touching the system."), Dock = DockStyle.Fill, ForeColor = Color.FromArgb(147, 161, 176), AutoEllipsis = true };
        layout.Controls.Add(title, 0, 0);
        layout.Controls.Add(_list, 0, 1);
        layout.Controls.Add(_log, 0, 2);
        layout.Controls.Add(buttons, 0, 3);
        Controls.Add(layout);

        _install.Click += async (_, _) => await Install();
        _recheck.Click += (_, _) => RefreshList();
        _start.Click += (_, _) => { _onReady(); Close(); };
        RefreshList();
        _log.AppendText(L.T("Pronto para verificar. Clique em “Instalar automaticamente” para baixar o que falta.\r\n", "Ready to check. Click “Install automatically” to download what is missing.\r\n"));
    }

    void StyleButton(Button b, bool primary)
    {
        b.Padding = new Padding(14, 8, 14, 8);
        b.Margin = new Padding(0, 0, 10, 0);
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = primary ? 0 : 1;
        b.FlatAppearance.BorderColor = Color.FromArgb(42, 53, 67);
        b.BackColor = primary ? Color.FromArgb(255, 185, 56) : Color.FromArgb(32, 42, 55);
        b.ForeColor = primary ? Color.FromArgb(28, 19, 0) : Color.FromArgb(238, 242, 246);
        b.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
        b.Cursor = Cursors.Hand;
        b.EnabledChanged += (_, _) =>
        {
            b.BackColor = b.Enabled ? (primary ? Color.FromArgb(255, 185, 56) : Color.FromArgb(32, 42, 55)) : Color.FromArgb(28, 35, 44);
            b.ForeColor = b.Enabled ? (primary ? Color.FromArgb(28, 19, 0) : Color.FromArgb(238, 242, 246)) : Color.FromArgb(96, 106, 118);
            b.Cursor = b.Enabled ? Cursors.Hand : Cursors.Default;
        };
    }

    void AddRow(string name, bool ok, string detail)
    {
        var item = new ListViewItem(name);
        item.SubItems.Add((ok ? "✔ " : "✘ ") + detail);
        item.ForeColor = ok ? Color.FromArgb(95, 214, 139) : Color.FromArgb(255, 154, 138);
        _list.Items.Add(item);
    }

    void RefreshList()
    {
        _list.Items.Clear();
        AddRow("Node.js", _setup.HasNode, _setup.HasNode ? L.T("instalado", "installed") : L.T("necessário — roda o servidor", "required — runs the server"));
        AddRow("ffmpeg + Vulkan/libplacebo", _setup.HasFfmpeg, _setup.HasFfmpeg ? L.T("instalado", "installed") : L.T("necessário — melhoria Anime4K", "required — Anime4K upscaling"));
        AddRow("Castor", _setup.HasCastor, _setup.HasCastor ? L.T("instalado", "installed") : L.T("necessário — envia para a TV", "required — sends to the TV"));
        AddRow(L.T("git (opcional)", "git (optional)"), _setup.HasGit, _setup.HasGit ? L.T("instalado", "installed") : L.T("ausente — só afeta a auto-restauração", "missing — only affects self-repair"));
        _start.Enabled = _readyCheck();
        _install.Enabled = !_readyCheck();
    }

    async Task Install()
    {
        _install.Enabled = false; _recheck.Enabled = false; _start.Enabled = false;
        var prog = new Progress<string>(s => _log.AppendText(s + Environment.NewLine));
        try
        {
            await _setup.InstallAsync(prog);
            _log.AppendText(L.T("\r\nTudo pronto! Clique em “Iniciar Senpai Cast”.\r\n", "\r\nAll set! Click “Start Senpai Cast”.\r\n"));
        }
        catch (Exception e)
        {
            _log.AppendText(L.T("\r\nERRO: ", "\r\nERROR: ") + e.Message + "\r\n");
        }
        RefreshList();
        _recheck.Enabled = true;
    }
}