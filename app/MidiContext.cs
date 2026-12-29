using SenpaiCast.Server;

namespace SenpaiCast;

// Contexto do app: bandeja + janela. Sobe o Castor e o servidor HTTP — por padrão
// o servidor C# embutido (sem Node); o modo Node (server.mjs) fica como alternativa.
sealed class MidiContext : ApplicationContext
{
    readonly Services _services;
    readonly Setup _setup;
    readonly NotifyIcon _tray;
    readonly ContextMenuStrip _menu; // o mesmo na bandeja e no botão Menu da janela
    readonly string _title;
    readonly string _root;
    readonly string _modeFile;
    readonly ToolStripMenuItem _modeItem;
    MidiForm? _form;
    SetupForm? _setupForm;
    MidiServer? _server;
    string _mode;
    readonly Updater _updater;
    readonly ToolStripMenuItem _updateItem;
    readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 60_000 };
    // De quanto em quanto tempo procura atualização; 30 min fica bem dentro do limite
    // de consultas por hora da API do GitHub (60 por IP).
    const int UpdateEveryMinutes = 30;
    const int UpdateEveryMs = UpdateEveryMinutes * 60_000;
    Version? _notified;

    public MidiContext(Updater updater)
    {
        _updater = updater;
        _root = FindRoot();
        _services = new Services(_root);
        _setup = new Setup(_root);
        _modeFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SenpaiCast", "server-mode.txt");
        _mode = File.Exists(_modeFile) && File.ReadAllText(_modeFile).Trim() == "node" ? "node" : "embedded";

        _title = "Senpai Cast " + _updater.Current.ToString(3);
        _tray = new NotifyIcon { Visible = true, Icon = TryIcon() };
        _menu = new ContextMenuStrip { Renderer = new ToolStripProfessionalRenderer(new DarkMenu()), ForeColor = Color.White, ShowImageMargin = false };
        _modeItem = new ToolStripMenuItem();
        _modeItem.Click += (_, _) => SwitchMode();
        _updateItem = new ToolStripMenuItem { Enabled = _updater.Enabled };
        _updateItem.Click += (_, _) => { if (_updater.Ready != null) Exit(reopen: true); else _ = CheckUpdate(manual: true); };
        _tray.ContextMenuStrip = _menu;
        _tray.DoubleClick += (_, _) => ShowWindow();
        _tray.BalloonTipClicked += (_, _) => { if (_updater.Ready != null) Exit(reopen: true); };
        FillMenu();
        L.Changed += () => { FillMenu(); _form?.SetTexts(); };
        // Um minuto depois de abrir, para não disputar a rede com o início; depois, a cada 30 min.
        _updateTimer.Tick += (_, _) => { _updateTimer.Interval = UpdateEveryMs; _ = CheckUpdate(manual: false); };
        if (_updater.Enabled) _updateTimer.Start();

        if (ReadyForMode()) { StartServices(); ShowWindow(); }
        else OpenSetup();
    }

    // Refeito quando o idioma muda.
    void FillMenu()
    {
        _tray.Text = _title + L.T(" — clique para abrir", " — click to open");
        var items = _menu.Items;
        items.Clear();
        items.Add(new ToolStripLabel(_title) { ForeColor = Color.Silver });
        items.Add(new ToolStripSeparator());
        items.Add(L.T("Mostrar janela", "Show window"), null, (_, _) => ShowWindow());
        items.Add(L.T("Navegar nos sites", "Browse the sites"), null, (_, _) => { ShowWindow(); _form?.OpenBrowse(); });
        items.Add(L.T("Abrir no navegador", "Open in browser"), null, (_, _) => MidiForm.OpenBrowser());
        items.Add("Player…", null, (_, _) => OpenPlayerDialog());
        items.Add(_modeItem);
        items.Add(L.T("Dependências…", "Dependencies…"), null, (_, _) => OpenSetup());
        items.Add(L.T("Reiniciar servidor", "Restart server"), null, (_, _) => RestartServer());
        items.Add(_updateItem);
        items.Add(new ToolStripSeparator());
        items.Add(L.T("Sair", "Exit"), null, (_, _) => Exit());
        UpdateModeItem();
        SetUpdateText();
    }

    void SetUpdateText() => _updateItem.Text =
        !_updater.Enabled ? L.T("Atualização: use git pull nesta cópia", "Updates: use git pull in this copy")
        : !_updateItem.Enabled ? L.T("Procurando atualização…", "Checking for updates…")
        : _updater.Ready is { } ready ? L.T($"Reiniciar e atualizar para {ready}", $"Restart and update to {ready}")
        : L.T("Procurar atualização", "Check for updates");

    // No modo embutido o Node é opcional (o servidor é C#); só ffmpeg + Castor bastam.
    bool ReadyForMode() => _mode == "embedded" ? _setup.HasFfmpeg && _setup.HasCastor : _setup.Ready;

    void UpdateModeItem() => _modeItem.Text = _mode == "embedded" ? L.T("Servidor: embutido (C#) — trocar p/ Node", "Server: built in (C#) — switch to Node") : L.T("Servidor: Node — trocar p/ embutido (C#)", "Server: Node — switch to built in (C#)");

    void StartServices()
    {
        _services.StartCastor();
        StartHttpServer();
    }

    void StartHttpServer()
    {
        try
        {
            if (_mode == "embedded")
            {
                _server = new MidiServer(_root, 8090);
                _server.StartAsync().GetAwaiter().GetResult();
            }
            else _services.StartNode();
        }
        catch (Exception e)
        {
            _services.Note("O servidor não abriu: " + e.Message);
            _tray.ShowBalloonTip(10_000, "Senpai Cast", L.T("O servidor não abriu: ", "The server did not start: ") + e.Message, ToolTipIcon.Error);
        }
    }

    void StopHttpServer()
    {
        if (_server != null) { try { _server.StopAsync().GetAwaiter().GetResult(); } catch { } _server = null; }
        else _services.StopNode();
    }

    void SwitchMode()
    {
        StopHttpServer();
        _mode = _mode == "embedded" ? "node" : "embedded";
        try { File.WriteAllText(_modeFile, _mode); } catch { }
        UpdateModeItem();
        if (ReadyForMode()) StartHttpServer(); else OpenSetup();
    }

    void RestartServer() { StopHttpServer(); StartHttpServer(); }

    async Task CheckUpdate(bool manual)
    {
        if (!_updateItem.Enabled) return; // já procurando
        _updateItem.Enabled = false;
        SetUpdateText();
        string? message = null;
        try
        {
            if (await _updater.CheckAsync() is { } v)
            {
                if (manual || _notified != v) message = L.T($"A versão {v} está pronta. Clique para reiniciar agora ou continue usando: ela entra quando você sair.", $"Version {v} is ready. Click to restart now, or keep going: it installs when you exit.");
                _notified = v;
            }
            else if (manual) message = L.T($"Você já tem a versão mais nova ({_updater.Current.ToString(3)}).", $"You already have the latest version ({_updater.Current.ToString(3)}).");
        }
        catch (Exception e) { if (manual) message = L.T("Não consegui atualizar: ", "Could not update: ") + e.Message; } // falha na automática tenta de novo no próximo ciclo
        _updateItem.Enabled = true;
        SetUpdateText();
        if (message != null) _tray.ShowBalloonTip(10_000, "Senpai Cast", message, ToolTipIcon.Info);
        // A próxima automática conta a partir desta checagem (feita agora, manual ou não).
        _updateTimer.Stop();
        _updateTimer.Interval = UpdateEveryMs;
        _updateTimer.Start();
    }

    void OpenPlayerDialog()
    {
        using var dlg = new OpenFileDialog
        {
            Title = L.T("Abrir vídeo no player", "Open video in the player"),
            Filter = L.T("Vídeos", "Videos") + "|*.mp4;*.mkv;*.m4v;*.webm;*.mov;*.avi;*.ts;*.m2ts;*.flv;*.wmv|" + L.T("Todos os arquivos", "All files") + "|*.*",
        };
        if (dlg.ShowDialog() == DialogResult.OK)
            MidiForm.OpenPlayer(new[] { (dlg.FileName, Path.GetFileName(dlg.FileName)) });
    }

    void OpenSetup()
    {
        if (_setupForm != null && !_setupForm.IsDisposed) { _setupForm.Activate(); return; }
        _setupForm = new SetupForm(_setup, () => { StartServices(); ShowWindow(); }, ReadyForMode);
        _setupForm.Show();
    }

    public static string FindRoot()
    {
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        for (int i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "server.mjs"))) return dir.FullName;
        return System.AppContext.BaseDirectory;
    }

    static Icon TryIcon()
    {
        try { return Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application; }
        catch { return SystemIcons.Application; }
    }

    void ShowWindow()
    {
        if (_form == null || _form.IsDisposed) _form = new MidiForm(_menu, _title);
        _form.Show();
        _form.WindowState = FormWindowState.Normal;
        _form.Activate();
    }

    void Exit(bool reopen = false)
    {
        // Some da tela antes: o servidor pode levar até 2 s para largar um pedido em andamento.
        _tray.Visible = false;
        _form?.Hide();
        StopHttpServer();
        _services.StopCastor();
        _tray.Dispose();
        _form?.Dispose();
        try { if (_updater.Ready != null) _updater.StartInstall(reopen); } catch { }
        Application.ExitThread();
    }
}

// As cores da página, para o menu não destoar da janela.
sealed class DarkMenu : ProfessionalColorTable
{
    static readonly Color Back = Color.FromArgb(0x26, 0x26, 0x29), Hover = Color.FromArgb(0x3a, 0x3a, 0x3f);
    public override Color ToolStripDropDownBackground => Back;
    public override Color ImageMarginGradientBegin => Back;
    public override Color ImageMarginGradientMiddle => Back;
    public override Color ImageMarginGradientEnd => Back;
    public override Color MenuItemSelected => Hover;
    public override Color MenuItemBorder => Hover;
    public override Color MenuBorder => Hover;
    public override Color SeparatorDark => Hover;
    public override Color SeparatorLight => Hover;
}
