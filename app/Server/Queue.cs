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
    public string? CacheKey { get; set; }
}

// Um preparo do qual dá para desistir em qualquer etapa (baixando, lendo ou gravando).
sealed class Job(QueueItem item, bool queued)
{
    public QueueItem Item { get; } = item;
    public volatile bool Queued = queued;
    public volatile bool Cancelled;
    public volatile string? Id;
    public DoneResult? Session { get; set; }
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
    bool _advancing;
    public bool AutoPlay { get; set; } = true;
    public (QueueItem info, DoneResult session)? Pending { get; private set; }
    public string? Error { get; private set; }
    public bool Busy => _job != null;
    public Action<QueueItem>? OnCast { get; set; }

    public Queue(Castor castor, Enhancer enh) { _castor = castor; _enh = enh; castor.OnEnded = () => _ = Advance(); }

    async Task Cast(QueueItem info, DoneResult session)
    {
        var oldId = _castor.Cast?.EnhanceId;
        await _castor.Start(info.Link, session.Url, "DELIVERY_SERVE", session.Id, session.Mode, session.Duration);
        if (oldId != null && oldId != session.Id) _enh.Stop(oldId);
        Pending = null;
        OnCast?.Invoke(info);
    }

    Job Prepare(QueueItem item, bool queued = false)
    {
        var job = new Job(item, queued);
        _ = Work(job);
        return job;
    }

    async Task Work(Job job)
    {
        try
        {
            var it = job.Item;
            var pr = await _enh.Prepare(it.StreamUrl, it.Referer, it.Format, job.Queued, it.Fast, it.CacheKey, () => job.Cancelled);
            job.Id = pr.Id;
            if (job.Cancelled) _enh.Stop(pr.Id);
            ShowProgress(job);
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

    async Task Play(Job job)
    {
        lock (_gate) _job = job;
        job.Queued = false;
        ShowProgress(job);
        try
        {
            var session = await job.Done.Task;
            if (AutoPlay) await Cast(job.Item, session);
            else Pending = (job.Item, session);
            // Desistiu enquanto a TV abria o vídeo.
            if (job.Cancelled && _castor.Cast?.EnhanceId == session.Id) await _castor.Control("stop");
        }
        finally { lock (_gate) if (_job == job) _job = null; }
    }

    public async Task PlayNow(QueueItem info)
    {
        CancelAll();
        var job = Prepare(info);
        try { await Play(job); }
        catch when (job.Cancelled) { }
        finally { Kick(); }
    }

    // Melhora e devolve o arquivo para o player do app, sem mexer na TV nem na fila.
    public async Task<string?> Watch(QueueItem info)
    {
        Job job;
        lock (_gate)
        {
            if (_job != null)
            {
                if (_job == _preparing) _preparing = null;
                Cancel(_job);
            }
            // Se o próximo da fila é o mesmo episódio, aproveita o preparo dele.
            _job = job = _preparing is { Error: null } next && next.Item.CacheKey == info.CacheKey ? next : Prepare(info);
            Error = null;
        }
        job.Queued = false;
        ShowProgress(job);
        try
        {
            var session = await job.Done.Task;
            var file = Path.Combine(_enh.Sessions[session.Id].Dir, "index.m3u8");
            if (job != _preparing) _enh.Stop(session.Id); // o arquivo fica no cache
            OnCast?.Invoke(info);
            return file;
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
            if (_preparing == null && _job == null && _items.Count > 0) _preparing = Prepare(_items[0], queued: true);
    }

    public async Task Skip()
    {
        if (_items.Count == 0) throw new Exception("Não há próximo episódio na fila.");
        var c = _castor.Cast;
        if (c != null && c.Phase != "ended" && c.Phase != "failed") { try { await _castor.Control("stop"); } catch { } }
        await Advance(true);
    }

    // Episódio que não dá para preparar é pulado, com aviso. Se quem falhou foi a TV,
    // ele fica pronto esperando o Iniciar, em vez de a fila inteira se perder.
    async Task Advance(bool propagateError = false)
    {
        lock (_gate)
        {
            if (_advancing || _job != null || Pending != null || _items.Count == 0) return;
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
                    try { await Play(job); }
                    catch when (early != null && !job.Cancelled && job.Session == null)
                    {
                        job = Prepare(job.Item); // o preparo antecipado falhou: tenta mais uma vez
                        await Play(job);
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
            return job != null;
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
            error = prep?.Error,
        };
    }).ToList(); }
}