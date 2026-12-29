using System.Diagnostics;
using System.Net.Sockets;

namespace SenpaiCast;

// Sobe e supervisiona o que o "Iniciar Senpai Cast.cmd" faz, mas sem console:
// Castor (media :8410 + api :8091) e o servidor Node (:8090) com auto-restart
// e auto-restauração do server.mjs via git. Processos ocultos, saída drenada.
sealed class Services : IDisposable
{
    public string Root { get; }
    Process? _node;
    readonly Dictionary<string, Process> _castor = [];
    volatile bool _nodeStopping, _castorStopping;
    readonly string _logFile;
    public event Action<string>? Log;

    public Services(string root)
    {
        Root = root;
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SenpaiCast");
        Directory.CreateDirectory(dir);
        _logFile = Path.Combine(dir, "app.log");
    }

    public void Note(string msg)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}";
        Log?.Invoke(line);
        try { lock (_castor) File.AppendAllText(_logFile, line + Environment.NewLine); } catch { }
    }

    static bool PortOpen(int port)
    {
        try
        {
            using var c = new TcpClient();
            var ar = c.BeginConnect("127.0.0.1", port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(400)) return false;
            c.EndConnect(ar);
            return true;
        }
        catch { return false; }
    }

    ProcessStartInfo Psi(string file, string args) => new()
    {
        FileName = file,
        Arguments = args,
        WorkingDirectory = Root,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        StandardOutputEncoding = System.Text.Encoding.UTF8, // sem isto, os acentos chegam trocados no app.log
        StandardErrorEncoding = System.Text.Encoding.UTF8,
    };

    public void StartCastor()
    {
        var exe = Path.Combine(Root, "node_modules", "@castor-dev", "cli-win32-x64", "castor.exe");
        if (!File.Exists(exe)) { Note("Castor não encontrado em " + exe); return; }
        try { if (!CastorFix.Apply(exe)) Note("Castor de outra versão: a TV pode piscar quando ele troca a qualidade."); }
        catch (Exception e) { Note("Não consegui ajustar o Castor: " + e.Message); } // em uso ou sem permissão: segue como está
        _castorStopping = false;
        RunCastor(exe, "media-server", 8410);
        RunCastor(exe, "api-server", 8091);
    }

    void RunCastor(string exe, string what, int port)
    {
        try
        {
            if (PortOpen(port)) { Note($"Castor {what} já no ar (:{port})."); return; }
            var psi = Psi(exe, what);
            // Não pede senha: só este PC pode falar com ela. O config.yaml de quem já tem o app não muda na atualização.
            psi.EnvironmentVariables["CASTOR_SERVERS__API__LISTEN"] = "127.0.0.1:8091";
            lock (_castor)
            {
                if (_castorStopping) return;
                var p = _castor[what] = Process.Start(psi)!;
                Drain(p);
                p.Exited += (_, _) =>
                {
                    if (_castorStopping) return;
                    Note($"Castor {what} parou. Reiniciando em 2s…");
                    Task.Delay(2000).ContinueWith(_ => RunCastor(exe, what, port));
                };
                p.EnableRaisingEvents = true;
            }
            Note($"Castor {what} iniciado.");
        }
        catch (Exception e) { Note("Falha ao subir o Castor: " + e.Message); }
    }

    static void Drain(Process p)
    {
        p.OutputDataReceived += (_, _) => { };
        p.ErrorDataReceived += (_, _) => { };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
    }

    public void StartNode()
    {
        _nodeStopping = false;
        if (_node != null && !_node.HasExited) return;
        // Se já há um servidor na 8090 (ex.: o .cmd ainda aberto), usa ele em vez
        // de subir outro e entrar em loop de "porta em uso".
        if (_node == null && PortOpen(8090)) { Note("Servidor já no ar (:8090); usando a instância existente."); return; }
        var server = Path.Combine(Root, "server.mjs");
        if (!File.Exists(server))
        {
            Note("server.mjs sumiu; restaurando do git…");
            try
            {
                using var g = Process.Start(new ProcessStartInfo { FileName = "git", Arguments = "restore -- server.mjs", WorkingDirectory = Root, UseShellExecute = false, CreateNoWindow = true });
                g?.WaitForExit(5000);
            }
            catch (Exception e) { Note("git restore falhou: " + e.Message); }
        }
        try
        {
            var nodeExe = Path.Combine(Root, "tools", "node", "node.exe");
            var psi = Psi(File.Exists(nodeExe) ? nodeExe : "node", "server.mjs");
            // tools/ na frente do PATH: o servidor acha o ffmpeg/ffprobe portáteis.
            psi.EnvironmentVariables["PATH"] = Path.Combine(Root, "tools", "ffmpeg") + ";" + Path.Combine(Root, "tools", "node") + ";" + Environment.GetEnvironmentVariable("PATH");
            var p = Process.Start(psi);
            if (p == null) { Note("Não consegui iniciar o node."); return; }
            _node = p;
            p.OutputDataReceived += (_, e) => { if (e.Data != null) Note("node: " + e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) Note("node: " + e.Data); };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            p.Exited += (_, _) =>
            {
                if (_nodeStopping) return;
                Note("Servidor parou. Reiniciando em 2s…");
                Task.Delay(2000).ContinueWith(_ => { if (!_nodeStopping) StartNode(); }); // saíram ou trocaram de modo nesses 2 s
            };
            p.EnableRaisingEvents = true;
            Note("Servidor Senpai Cast iniciado (:8090).");
        }
        catch (Exception e) { Note("Falha ao iniciar o servidor: " + e.Message); }
    }

    public void StopNode()
    {
        _nodeStopping = true;
        try { if (_node != null && !_node.HasExited) _node.Kill(entireProcessTree: true); } catch { }
        _node = null;
    }

    public void StopCastor()
    {
        _castorStopping = true;
        lock (_castor)
        {
            foreach (var p in _castor.Values) try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            _castor.Clear();
        }
    }

    public void Stop()
    {
        StopNode();
        StopCastor();
        Note("Encerrado pelo usuário.");
    }

    public void Dispose() => Stop();
}