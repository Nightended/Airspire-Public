using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

// Observe the pinned loader from the main thread. When a run takes priority,
// yield unissued Common requests; the game still drains its in-flight requests
// and completes the session normally. RunSet and CommonAssets remain in the
// original foreground run session's required asset union.
internal sealed class PreloadTrace
{
    private sealed class Session
    {
        internal readonly int Id;
        internal readonly string Name;
        internal readonly long FirstSeen;
        internal long ActiveSince = -1, LastReport = -1;
        internal bool Queued, Finished;
        internal Session(int id, string name, long firstSeen)
        {
            Id = id;
            Name = name;
            FirstSeen = firstSeen;
        }
    }

    private readonly FieldInfo _instance, _sessions, _current, _name, _pending, _loading, _finalizing,
        _vfx, _vfxLoading, _loaded;
    private readonly PropertyInfo _completed;
    private readonly Action<string> _log;
    private readonly Func<long> _clock, _footprint, _available;
    private readonly Func<bool> _takeResume;
    private readonly Dictionary<object,Session> _observed = new(ReferenceEqualityComparer.Instance);
    // Reuse scratch containers on the main thread. Clear references even when
    // the observer is disabled after a failed reflection read.
    private readonly HashSet<object> waiting = new(ReferenceEqualityComparer.Instance);
    private readonly List<object> ordered = new();
    private object? _active;
    private long _nextSample;
    private int _nextId, _lastWaiting = -1;
    private bool _deferStartupCommon;

    private static FieldInfo Field(Type owner, string name, bool isStatic = false) =>
        owner.GetField(name, BindingFlags.NonPublic | (isStatic ? BindingFlags.Static : BindingFlags.Instance))
        ?? throw new MissingFieldException(owner.Name,name);

    private PreloadTrace(Type loader, Type session, Action<string> log, Func<long> footprint,
        Func<long> available, Func<long> clock, Func<bool> takeResume)
    {
        _instance=Field(loader,"_instance",true);
        _sessions=Field(loader,"_sessions");
        _current=Field(loader,"_currentSession");
        _name=Field(session,"_name");
        _pending=Field(session,"_toLoad");
        _loading=Field(session,"_loading");
        _finalizing=Field(session,"_finalizing");
        _vfx=Field(session,"_vfxScenes");
        _vfxLoading=Field(session,"_vfxLoading");
        _loaded=Field(session,"_totalLoaded");
        _completed=session.GetProperty("IsCompleted") ?? throw new MissingMemberException(session.Name,"IsCompleted");
        if (_current.FieldType!=session || _name.FieldType!=typeof(string) ||
            _vfxLoading.FieldType!=typeof(bool) || _loaded.FieldType!=typeof(int) ||
            _completed.PropertyType!=typeof(bool) || _pending.FieldType!=typeof(Queue<string>) ||
            _vfx.FieldType!=typeof(Queue<string>))
            throw new InvalidOperationException("Unexpected preload session layout");
        _log=log;
        _footprint=footprint;
        _available=available;
        _clock=clock;
        _takeResume=takeResume;
    }

    internal static PreloadTrace Bind(Assembly game, Action<string> log, Func<long> footprint,
        Func<long> available, Func<long>? clock = null, Func<bool>? takeResume = null) =>
        new(game.GetType("MegaCrit.Sts2.Core.Nodes.NAssetLoader",true)!,
            game.GetType("MegaCrit.Sts2.Core.Assets.AssetLoadingSession",true)!,
            log,footprint,available,clock ?? (()=>Environment.TickCount64),takeResume ?? (()=>false));

    private static int Count(FieldInfo field, object owner) =>
        field.GetValue(owner) is ICollection collection ? collection.Count :
            throw new InvalidOperationException("Unexpected queue " + field.Name);

    private Session Observe(object value, long now)
    {
        if (_observed.TryGetValue(value,out Session? known)) return known;
        string name = (string?)_name.GetValue(value) ?? "?";
        name=name.Replace('\n',' ').Replace('\r',' ').Replace('"','_');
        if (name.Length>100) name=name.Substring(0,100);
        var session = new Session(++_nextId,name,now);
        _observed.Add(value,session);
        return session;
    }

    private bool Completed(object value) => (bool)_completed.GetValue(value)!;

    internal void DeferStartupCommon() => _deferStartupCommon=true;

    private bool IsCommonSession(object value) => (string?)_name.GetValue(value)=="Common" && !Completed(value);

    private bool IsRunSession(object value) =>
        ((string?)_name.GetValue(value))?.StartsWith("characters=",StringComparison.Ordinal)==true && !Completed(value);

    private void YieldCommon(object value, string reason)
    {
        if (!IsCommonSession(value)) return;
        var pending=(Queue<string>)_pending.GetValue(value)!;
        var vfx=(Queue<string>)_vfx.GetValue(value)!;
        if (pending.Count==0 && vfx.Count==0) return;
        int ordinaryCount=pending.Count, vfxCount=vfx.Count;
        int inFlight=Count(_loading,value), finalizing=Count(_finalizing,value);
        bool vfxActive=(bool)_vfxLoading.GetValue(value)!;
        // These are queues of paths before a threaded request has been issued.
        // Keep the loading/finalizing queues and current VFX path intact; the
        // normal session Process/WaitForCompletion handles their completion.
        pending.Clear();
        vfx.Clear();
        _log($"PRELOAD PRIORITY Common yielded reason={reason} ordinary={ordinaryCount} vfx={vfxCount} " +
            $"inFlight={inFlight} finalizing={finalizing} vfxActive={vfxActive}");
    }

    private void Prioritize(List<object> waiting, object? active, bool resume)
    {
        int foreground=waiting.FindIndex(IsRunSession);
        if (_deferStartupCommon)
        {
            if (resume || foreground>=0) _deferStartupCommon=false;
            else
            {
                object? common=active!=null && IsCommonSession(active) ? active : waiting.Find(IsCommonSession);
                if (common!=null)
                {
                    _deferStartupCommon=false;
                    YieldCommon(common,"startup saved run");
                }
            }
        }
        if (!resume && foreground<0) return;
        string reason=resume ? "continue" : "foreground queued";
        if (active!=null) YieldCommon(active,reason);
        int count=resume ? waiting.Count : foreground;
        for (int i=0;i<count;i++)
            if (!ReferenceEquals(waiting[i],active)) YieldCommon(waiting[i],reason);
    }

    private void Report(string phase, object value, Session session, long now, int waiting)
    {
        long activeMs=session.ActiveSince<0 ? -1 : now-session.ActiveSince;
        long observedWait=session.Queued ? (session.ActiveSince<0 ? now:session.ActiveSince)-session.FirstSeen : -1;
        _log($"PRELOAD QUEUE {phase} id={session.Id} name=\"{session.Name}\" waiting={waiting} " +
            $"pending={Count(_pending,value)} inFlight={Count(_loading,value)} finalizing={Count(_finalizing,value)} " +
            $"vfxPending={Count(_vfx,value)} vfxActive={_vfxLoading.GetValue(value)} loaded={_loaded.GetValue(value)} " +
            $"activeObservedMs={activeMs} waitObservedMs={observedWait} completed={Completed(value)} " +
            $"footprintBytes={_footprint()} availableBytes={_available()}");
        session.LastReport=now;
    }

    internal void Sample()
    {
        long now=_clock();
        if (now<_nextSample) return;
        _nextSample=now+100;
        object? loader=_instance.GetValue(null);
        if (loader==null) return;
        object? active=_current.GetValue(loader);
        var sessions=(IEnumerable)_sessions.GetValue(loader)!;
        bool resume=_takeResume();
        if (active==null && _active==null && _observed.Count==0 && sessions is ICollection { Count: 0 })
        {
            if (resume) _deferStartupCommon=false;
            _lastWaiting=0;
            return;
        }
        try { SampleQueue(now,sessions,active,resume); }
        finally { waiting.Clear(); ordered.Clear(); }
    }

    private void SampleQueue(long now, IEnumerable sessions, object? active, bool resume)
    {
        foreach (object value in sessions)
            if (waiting.Add(value)) ordered.Add(value);
        Prioritize(ordered,active,resume);
        bool waitingChanged=waiting.Count!=_lastWaiting;
        foreach (object value in ordered)
        {
            if (_observed.ContainsKey(value)) continue;
            Session session=Observe(value,now);
            session.Queued=true;
            Report("queued",value,session,now,waiting.Count);
        }

        if (!ReferenceEquals(active,_active))
        {
            if (_active!=null && _observed.TryGetValue(_active,out Session? prior))
            {
                if (!prior.Finished)
                    Report(Completed(_active)?"finished":"left-active",_active,prior,now,waiting.Count);
                _observed.Remove(_active);
            }
            _active=active;
            if (active!=null)
            {
                Session started=Observe(active,now);
                started.ActiveSince=now;
                Report("active",active,started,now,waiting.Count);
            }
            else _log($"PRELOAD QUEUE idle waiting={waiting.Count}");
        }

        if (active!=null)
        {
            Session current=Observe(active,now);
            if (!current.Finished)
            {
                if (Completed(active))
                {
                    Report("finished",active,current,now,waiting.Count);
                    current.Finished=true;
                }
                else if (now-current.LastReport>=1000 || (waitingChanged && current.LastReport!=now))
                    Report("progress",active,current,now,waiting.Count);
            }
        }

        // A very short session can finish between samples. Say what we observed
        // instead of assigning it an artificial start time.
        List<object>? departed = null;
        foreach (var item in _observed)
        {
            if (ReferenceEquals(item.Key,active) || waiting.Contains(item.Key)) continue;
            Report(Completed(item.Key)?"finished-between-samples":"left-queue",item.Key,item.Value,now,waiting.Count);
            (departed ??= new()).Add(item.Key);
        }
        if (departed!=null)
            foreach (object value in departed) _observed.Remove(value);
        _lastWaiting=waiting.Count;
    }
}
