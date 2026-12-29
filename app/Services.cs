using System.Diagnostics;
using System.Net.Sockets;

namespace SenpaiCast;

// Sobe e supervisiona o que o "Iniciar Senpai Cast.cmd" faz, mas sem console:
// Castor (media :8410 + api :8091) e o servidor Node (:8090) com auto-restart
// e auto-restauração do server.mjs via git. Processos ocultos, saída drenada.
sealed class Services : IDisposable
{
    public string Root { get; }
    Process? _node, _media, _api;
    bool _nodeStopping;
    readonly string _logFile;
    public event Action<string>? Log;

    public Services(string root)
    {
        Root = root;
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SenpaiCast");
        Directory.CreateDirectory(dir);
        _logFile = Path.Combine(dir, "app.log");
    }

    void Note(string msg)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}";
        Log?.Invoke(line);
        try { File.AppendAllText(_logFile, line + Environment.NewLine); } catch { }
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
    };

    public void StartCastor()
    {
        var exe = Path.Combine(Root, "node_modules", "@castor-dev", "cli-win32-x64", "castor.exe");
        if (!File.Exists(exe)) { Note("Castor não encontrado em " + exe); return; }
        try { if (!CastorFix.Apply(exe)) Note("Castor de outra versão: a TV pode piscar quando ele troca a qualidade."); }
        catch (Exception e) { Note("Não consegui ajustar o Castor: " + e.Message); } // em uso ou sem permissão: segue como está
        try
        {
            if (!PortOpen(8410)) { _media = Process.Start(Psi(exe, "media-server")); if (_media != null) Drain(_media); Note("Castor media-server iniciado."); }
            else Note("Castor media já no ar (:8410).");
            if (!PortOpen(8091)) { _api = Process.Start(Psi(exe, "api-server")); if (_api != null) Drain(_api); Note("Castor api-server iniciado."); }
            else Note("Castor api já no ar (:8091).");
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
            p.EnableRaisingEvents = true;
            p.OutputDataReceived += (_, e) => { if (e.Data != null) Note("node: " + e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) Note("node: " + e.Data); };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            p.Exited += (_, _) =>
            {
                if (_nodeStopping) return;
                Note("Servidor parou. Reiniciando em 2s…");
                Task.Delay(2000).ContinueWith(_ => StartNode());
            };
            Note("Servidor Senpai Cast iniciado (:8090).");
        }
        catch (Exception e) { Note("Falha ao iniciar o servidor: " + e.Message); }
    }

    public void RestartNode()
    {
        try { _node?.Kill(entireProcessTree: true); } catch { }
        if (_node == null || _node.HasExited) StartNode();
    }

    public void StopNode()
    {
        _nodeStopping = true;
        try { if (_node != null && !_node.HasExited) _node.Kill(entireProcessTree: true); } catch { }
        _node = null;
    }

    public void StopCastor()
    {
        foreach (var p in new[] { _media, _api })
            try { if (p != null && !p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        _media = _api = null;
    }

    public void Stop()
    {
        StopNode();
        StopCastor();
        Note("Encerrado pelo usuário.");
    }

    public void Dispose() => Stop();
}