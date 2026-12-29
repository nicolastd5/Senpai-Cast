namespace SenpaiCast.Server;

sealed class QueueItem
{
    public string Link { get; set; } = "";
    public string? Episode { get; set; }
    public string StreamUrl { get; set; } = "";
    public string? Referer { get; set; }
    public string? Format { get; set; }
    public string? Title { get; set; }
    public double? Number { get; set; }
    public bool Fast { get; set; }
    public string? Audio { get; set; }
    public string? Subtitle { get; set; } // legenda externa (WebVTT) pra queimar no transcode
    public string? CacheKey { get; set; }
    public string? Mode { get; set; } // original e saída, depois que o vídeo é lido
    public int Quality { get; set; } = 1080;
    public string Engine { get; set; } = "anime4k"; // "none": sem melhoria, só com a legenda gravada
    public bool Live { get; set; } // começa antes de terminar
}

// Um preparo do qual dá para desistir em qualquer etapa (baixando, lendo ou gravando).
sealed class Job(QueueItem item, bool queued)
{
    public QueueItem Item { get; } = item;
    public volatile bool Queued = queued;
    public volatile bool Cancelled;
    public volatile string? Id;
    public DoneResult? Session { get; set; }
    public bool Watching { get; set; }
    public TaskCompletionSource<DoneResult> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string? Error { get; set; }
    public TaskCompletionSource<DoneResult> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

// Porte da Queue: prepara o próximo em background enquanto um toca, avança no fim
// natural, pulo manual, auto-play opcional e pending (espera o Iniciar).
sealed class Queue
{
    readonly Castor _castor;
    readonly Enhancer _enh;
    readonly List<QueueItem> _items = new();
    readonly object _gate = new(); // telas, relógio e ffmpeg chegam por threads diferentes
    Job? _preparing; // o próximo da fila, em segundo plano
    Job? _job; // o que vai para a TV assim que ficar pronto
    readonly HashSet<Job> _finishing = []; // já passando, com o resto ainda sendo melhorado
    string? _watching; // sessão aberta no player do PC
    bool _advancing;
    public bool AutoPlay { get; set; } = true;
    public (QueueItem info, DoneResult session)? Pending { get; private set; }
    public string? Error { get; private set; }
    public bool Busy => _job != null;
    public Action<QueueItem>? OnCast { get; set; }

    public Queue(Castor castor, Enhancer enh) { _castor = castor; _enh = enh; castor.OnEnded = early => _ = Advance(hold: early); }

    async Task Cast(QueueItem info, DoneResult session)
    {
        var oldId = _castor.Cast?.EnhanceId;
        await _castor.Start(info.Link, session.Url, "DELIVERY_SERVE", session.Id, session.Mode, session.Duration);
        if (oldId != null && oldId != session.Id) _enh.Stop(oldId);
        Pending = null;
        info.Mode = session.Mode;
        OnCast?.Invoke(info);
    }

    Job Prepare(QueueItem item, bool queued = false, Action<string>? progress = null)
    {
        var job = new Job(item, queued);
        _ = Work(job, progress);
        return job;
    }

    async Task Work(Job job, Action<string>? progress = null)
    {
        try
        {
            var it = job.Item;
            var pr = await _enh.Prepare(it.StreamUrl, it.Referer, it.Format, job.Queued, it.Fast, it.CacheKey, () => job.Cancelled, it.Quality, it.Engine, it.Subtitle, progress);
            job.Id = pr.Id;
            if (job.Cancelled) _enh.Stop(pr.Id);
            ShowProgress(job);
            _ = pr.Started.ContinueWith(t => { if (t.IsCompletedSuccessfully) job.Started.TrySetResult(t.Result); else _ = t.Exception; });
            job.Session = await pr.Done;
            job.Done.TrySetResult(job.Session);
        }
        catch (Exception e) { job.Error = e.Message; job.Done.TrySetException(e); }
    }

    void Cancel(Job job)
    {
        job.Cancelled = true;
        if (job.Id != null) _enh.Stop(job.Id);
        job.Done.TrySetCanceled();
    }

    // O preparo do próximo vira a barra de progresso principal quando chega a vez dele.
    void ShowProgress(Job job) { if (job.Id != null && _enh.Sessions.TryGetValue(job.Id, out var s)) s.Queued = job.Queued; }

    // Espera o episódio inteiro ou, se pediram, só a folga para começar. O resto termina em segundo plano.
    async Task<DoneResult> WaitFor(Job job, bool watching = false)
    {
        var session = await (job.Item.Live ? await Task.WhenAny(job.Started.Task, job.Done.Task) : job.Done.Task);
        lock (_gate)
        {
            if (job.Session != null || job.Done.Task.IsCompleted || job == _preparing) return session;
            job.Watching = watching;
            _finishing.Add(job);
        }
        _ = Finish(job, session, watching);
        return session;
    }

    async Task Finish(Job job, DoneResult session, bool watching)
    {
        try { await job.Done.Task; }
        catch (Exception e)
        {
            var c = _castor.Cast;
            // Fora isso, pararam ou trocaram de episódio.
            if (!job.Cancelled && (watching || c?.EnhanceId == session.Id && c.Phase != "ended"))
            {
                Error = $"A melhoria parou no meio. {e.Message}";
                if (!watching) c!.Phase = "failed";
            }
            if (!job.Cancelled && Pending?.session.Id == session.Id) Pending = null;
        }
        lock (_gate) _finishing.Remove(job);
        Kick();
    }

    // Desiste do que ainda está sendo melhorado para o player do PC. Devolve se havia algo.
    bool StopWatching()
    {
        lock (_gate)
        {
            var jobs = _finishing.Where(j => j.Watching).ToList();
            foreach (var j in jobs) Cancel(j);
            if (_watching != null) _enh.Stop(_watching);
            _watching = null;
            return jobs.Count > 0;
        }
    }

    async Task Play(Job job, bool hold = false)
    {
        lock (_gate) _job = job;
        job.Queued = false;
        ShowProgress(job);
        try
        {
            var session = await WaitFor(job);
            job.Session ??= session;
            if (AutoPlay && !hold) await Cast(job.Item, session);
            else Pending = (job.Item, session);
            // Desistiu enquanto a TV abria o vídeo.
            if (job.Cancelled && _castor.Cast?.EnhanceId == session.Id) await _castor.Control("stop");
        }
        finally { lock (_gate) if (_job == job) _job = null; }
    }

    public async Task PlayNow(QueueItem info, Action<string>? progress = null)
    {
        CancelAll();
        var job = Prepare(info, false, progress);
        try { await Play(job); }
        catch when (job.Cancelled) { }
        finally { Kick(); }
    }

    // Melhora e devolve o que o player do app abre, sem mexer na TV nem na fila.
    public async Task<string?> Watch(QueueItem info, Action<string>? progress = null)
    {
        Job job;
        lock (_gate)
        {
            if (_job != null)
            {
                if (_job == _preparing) _preparing = null;
                Cancel(_job);
            }
            StopWatching();
            // Se o próximo da fila é o mesmo episódio, aproveita o preparo dele.
            _job = job = _preparing is { Error: null } next && next.Item.CacheKey == info.CacheKey ? next : Prepare(info, false, progress);
            Error = null;
        }
        job.Queued = false;
        ShowProgress(job);
        try
        {
            var done = await WaitFor(job, watching: true);
            var session = _enh.Sessions[done.Id];
            info.Mode = done.Mode;
            OnCast?.Invoke(info);
            // shortcut: a sessão fica aberta até o próximo Assistir no PC; se pesar, o player avisa ao fechar.
            if (session.Phase == "transcoding") { if (job != _preparing) _watching = done.Id; return done.Url; }
            if (job != _preparing) _enh.Stop(done.Id); // o arquivo fica no cache
            return Path.Combine(session.Dir, "index.m3u8");
        }
        catch when (job.Cancelled) { return null; }
        finally
        {
            lock (_gate) if (_job == job) _job = null;
            Kick();
        }
    }

    public async Task<bool> StartPending()
    {
        if (Pending == null) return false;
        var (info, session) = Pending.Value;
        await Cast(info, session);
        Error = null;
        Pump();
        return true;
    }

    public void Add(QueueItem info)
    {
        lock (_gate) { _items.Add(info); Error = null; }
        Kick();
    }

    void Kick()
    {
        Pump();
        var c = _castor.Cast;
        if (c == null || c.Phase == "ended" || c.Phase == "failed") _ = Advance();
    }

    void Pump()
    {
        lock (_gate)
            if (_preparing == null && _job == null && _finishing.Count == 0 && _items.Count > 0) _preparing = Prepare(_items[0], queued: true);
    }

    public async Task Skip()
    {
        lock (_gate) if (_items.Count == 0) throw new Exception("Não há próximo episódio na fila.");
        var c = _castor.Cast;
        if (c != null && c.Phase != "ended" && c.Phase != "failed") { try { await _castor.Control("stop"); } catch { } }
        await Advance(true);
    }

    // Episódio que não dá para preparar é pulado, com aviso. Se quem falhou foi a TV,
    // ele fica pronto esperando o Iniciar, em vez de a fila inteira se perder. Com hold também espera.
    async Task Advance(bool propagateError = false, bool hold = false)
    {
        lock (_gate)
        {
            if (_advancing || _job != null || Pending != null || _items.Count == 0 || _finishing.Any(j => j.Watching)) return;
            _advancing = true;
        }
        Exception? failure = null;
        try
        {
            while (true)
            {
                Job? early; Job job;
                lock (_gate)
                {
                    if (_items.Count == 0 || _job != null) { _advancing = false; break; }
                    var item = _items[0]; _items.RemoveAt(0);
                    early = _preparing?.Item == item ? _preparing : null;
                    _preparing = null;
                    _job = job = early ?? Prepare(item);
                }
                try
                {
                    try { await Play(job, hold); }
                    catch when (early != null && !job.Cancelled && job.Session == null)
                    {
                        job = Prepare(job.Item); // o preparo antecipado falhou: tenta mais uma vez
                        await Play(job, hold);
                    }
                    failure = null;
                    break;
                }
                catch (Exception e)
                {
                    if (job.Cancelled) continue;
                    failure = e;
                    Error = $"Não deu para passar “{job.Item.Title ?? "o episódio"}”. {e.Message}";
                    if (job.Session != null) { Pending = (job.Item, job.Session); break; }
                }
            }
        }
        finally { lock (_gate) _advancing = false; }
        Pump();
        if (failure != null && propagateError) throw failure;
    }

    public void Remove(int i)
    {
        lock (_gate)
        {
            if (i < 0 || i >= _items.Count) return;
            var item = _items[i]; _items.RemoveAt(i);
            if (_preparing?.Item != item) return;
            Cancel(_preparing);
            _preparing = null;
        }
        Pump();
    }

    public void Clear()
    {
        lock (_gate)
        {
            _items.Clear();
            if (_preparing != null) Cancel(_preparing);
            _preparing = null;
            if (Pending != null) _enh.Stop(Pending.Value.session.Id);
            Pending = null;
            Error = null;
        }
    }

    // Além da fila, desiste do que ia para a TV. Devolve se havia algo a desistir.
    public bool CancelAll()
    {
        lock (_gate)
        {
            var job = _job;
            _job = null;
            Clear();
            if (job != null) Cancel(job);
            return StopWatching() || job != null;
        }
    }

    public object Status() { lock (_gate) return _items.Select(it =>
    {
        var prep = _preparing?.Item == it ? _preparing : null;
        var sess = prep?.Id != null && _enh.Sessions.TryGetValue(prep.Id, out var s) ? s : null;
        return new
        {
            title = it.Title,
            number = it.Number,
            preparing = prep != null && prep.Session == null,
            ready = prep?.Session != null,
            progress = prep?.Session != null ? 100 : (sess?.Progress ?? 0),
            mode = prep?.Session?.Mode ?? sess?.Mode,
            error = prep?.Error,
        };
    }).ToList(); }
}