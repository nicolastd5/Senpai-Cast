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

sealed class Prep
{
    public QueueItem Item { get; set; } = null!;
    public string? Id { get; set; }
    public Task<DoneResult>? Done { get; set; }
    public DoneResult? Session { get; set; }
    public string? Error { get; set; }
    public Task<PrepareResult>? Starting { get; set; }
}

// Porte da Queue: prepara o próximo em background enquanto um toca, avança no fim
// natural, pulo manual, auto-play opcional e pending (espera o Iniciar).
sealed class Queue
{
    readonly Castor _castor;
    readonly Enhancer _enh;
    readonly List<QueueItem> _items = new();
    Prep? _preparing;
    bool _advancing;
    public bool AutoPlay { get; set; } = true;
    public (QueueItem info, DoneResult session)? Pending { get; private set; }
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

    public async Task PlayNow(QueueItem info)
    {
        Clear();
        var session = await _enh.Start(info.StreamUrl, info.Referer, info.Format, info.Fast, info.CacheKey);
        if (AutoPlay) await Cast(info, session);
        else Pending = (info, session);
    }

    public async Task<bool> StartPending()
    {
        if (Pending == null) return false;
        var (info, session) = Pending.Value;
        await Cast(info, session);
        Pump();
        return true;
    }

    public void Add(QueueItem info)
    {
        _items.Add(info);
        Pump();
        var c = _castor.Cast;
        if (c == null || c.Phase == "ended" || c.Phase == "failed") _ = Advance();
    }

    void Pump()
    {
        if (_preparing != null || _items.Count == 0) return;
        var prep = new Prep { Item = _items[0] };
        _preparing = prep;
        prep.Starting = _enh.Prepare(prep.Item.StreamUrl, prep.Item.Referer, prep.Item.Format, queued: true, prep.Item.Fast, prep.Item.CacheKey);
        _ = RunPrep(prep);
    }

    async Task RunPrep(Prep prep)
    {
        try
        {
            var pr = await prep.Starting!;
            prep.Id = pr.Id; prep.Done = pr.Done;
            var s = await pr.Done;
            if (_preparing == prep) prep.Session = s;
        }
        catch (Exception e) { if (_preparing == prep) prep.Error = e.Message; }
    }

    public async Task Skip()
    {
        if (_items.Count == 0) throw new Exception("Não há próximo episódio na fila.");
        var c = _castor.Cast;
        if (c != null && c.Phase != "ended" && c.Phase != "failed") { try { await _castor.Control("stop"); } catch { } }
        await Advance(true);
    }

    async Task Advance(bool propagateError = false)
    {
        if (_advancing || _items.Count == 0) return;
        _advancing = true;
        try
        {
            var item = _items[0]; _items.RemoveAt(0);
            var prep = _preparing?.Item == item ? _preparing : null;
            _preparing = null;
            DoneResult? session = prep?.Session;
            if (session == null && prep != null)
            {
                try
                {
                    string id; Task<DoneResult> done;
                    if (prep.Done != null) { id = prep.Id!; done = prep.Done; }
                    else { var pr = await prep.Starting!; id = pr.Id; done = pr.Done; }
                    if (_enh.Sessions.TryGetValue(id, out var s)) s.Queued = false;
                    session = await done;
                }
                catch { }
            }
            session ??= await _enh.Start(item.StreamUrl, item.Referer, item.Format, item.Fast, item.CacheKey);
            if (AutoPlay) await Cast(item, session);
            else Pending = (item, session);
            Pump();
        }
        catch { if (propagateError) throw; }
        finally { _advancing = false; }
    }

    public void Remove(int i)
    {
        if (i < 0 || i >= _items.Count) return;
        var item = _items[i]; _items.RemoveAt(i);
        if (_preparing?.Item == item)
        {
            if (_preparing.Id != null) _enh.Stop(_preparing.Id);
            _preparing = null;
            Pump();
        }
    }

    public void Clear()
    {
        _items.Clear();
        if (_preparing?.Id != null) _enh.Stop(_preparing.Id);
        _preparing = null;
        if (Pending != null) _enh.Stop(Pending.Value.session.Id);
        Pending = null;
    }

    public object Status() => _items.Select(it =>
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
    }).ToList();
}