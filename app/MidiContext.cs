using SenpaiCast.Server;

namespace SenpaiCast;

// Contexto do app: bandeja + janela. Sobe o Castor e o servidor HTTP — por padrão
// o servidor C# embutido (sem Node); o modo Node (server.mjs) fica como alternativa.
sealed class MidiContext : ApplicationContext
{
    readonly Services _services;
    readonly Setup _setup;
    readonly NotifyIcon _tray;
    readonly string _root;
    readonly string _modeFile;
    readonly ToolStripMenuItem _modeItem;
    MidiForm? _form;
    SetupForm? _setupForm;
    MidiServer? _server;
    string _mode;

    public MidiContext()
    {
        _root = FindRoot();
        _services = new Services(_root);
        _setup = new Setup(_root);
        _modeFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SenpaiCast", "server-mode.txt");
        _mode = File.Exists(_modeFile) && File.ReadAllText(_modeFile).Trim() == "node" ? "node" : "embedded";

        _tray = new NotifyIcon { Text = "Senpai Cast — clique para abrir", Visible = true, Icon = TryIcon() };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Mostrar janela", null, (_, _) => ShowWindow());
        menu.Items.Add("Abrir no navegador", null, (_, _) => MidiForm.OpenBrowser());
        menu.Items.Add("Player…", null, (_, _) => OpenPlayerDialog());
        _modeItem = new ToolStripMenuItem();
        _modeItem.Click += (_, _) => SwitchMode();
        menu.Items.Add(_modeItem);
        menu.Items.Add("Dependências…", null, (_, _) => OpenSetup());
        menu.Items.Add("Reiniciar servidor", null, (_, _) => RestartServer());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Sair", null, (_, _) => Exit());
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowWindow();
        UpdateModeItem();

        if (ReadyForMode()) { StartServices(); ShowWindow(); }
        else OpenSetup();
    }

    // No modo embutido o Node é opcional (o servidor é C#); só ffmpeg + Castor bastam.
    bool ReadyForMode() => _mode == "embedded" ? _setup.HasFfmpeg && _setup.HasCastor : _setup.Ready;

    void UpdateModeItem() => _modeItem.Text = _mode == "embedded" ? "Servidor: embutido (C#) — trocar p/ Node" : "Servidor: Node — trocar p/ embutido (C#)";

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
        catch (Exception e) { System.Diagnostics.Debug.WriteLine("Servidor: " + e.Message); }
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

    void OpenPlayerDialog()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Abrir vídeo no player",
            Filter = "Vídeos|*.mp4;*.mkv;*.m4v;*.webm;*.mov;*.avi;*.ts;*.m2ts;*.flv;*.wmv|Todos os arquivos|*.*",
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

    static string FindRoot()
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
        if (_form == null || _form.IsDisposed) _form = new MidiForm();
        _form.Show();
        _form.WindowState = FormWindowState.Normal;
        _form.Activate();
    }

    void Exit()
    {
        StopHttpServer();
        _services.StopCastor();
        _tray.Visible = false;
        _tray.Dispose();
        _form?.Dispose();
        Application.ExitThread();
    }
}