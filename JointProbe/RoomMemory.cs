using System;
using Godot;

public partial class ManagedProbe
{
    private readonly System.Collections.Generic.List<FontFile> _fontPins = new();
    private bool _constrained, _budgetRender, _repairTarget, _lateTarget;
    private int _exitNotice, _roomAct = -1;
    private Action _detachExit;
    private string _gcReason;
    private int _gcMajor, _gcAct, _gcFloor;
    private long _gcHeap, _gcAvailable;
    private long _sampleAlloc, _sampleStart;
    private int _sampleAct = -1;
    private ulong _sampleTick;

    // Game events can arrive during an async scene teardown. Only post a
    // flag here. All decisions are made by the next main-thread sample.
    private void OnRoomExit() => System.Threading.Interlocked.Exchange(ref _exitNotice, 1);

    private void WatchExits(System.Reflection.Assembly game)
    {
        var type = game.GetType("MegaCrit.Sts2.Core.Runs.RunManager");
        var manager = type?.GetProperty("Instance")?.GetValue(null);
        var signal = type?.GetEvent("RoomExited");
        if (manager == null || signal?.EventHandlerType != typeof(Action)) return;
        var weak = new WeakReference(manager);
        Action handler = OnRoomExit;
        signal.AddEventHandler(manager, handler);
        _detachExit = () => { if (weak.Target is object owner) signal.RemoveEventHandler(owner, handler); };
        _bootLog.Play("ROOM exit observer ready");
    }

    private void ResetRoomSession()
    {
        _roomPolicy.ResetRun();
        _touchCount = 0;
        _room = null;
        Array.Clear(_previousRooms, 0, _previousRooms.Length);
        _mapState = null;
        _boundary = null;
        _roomAct = _roomFloor = _sampleAct = -1;
        _roomCount = 0;
        _lastRoomBytes = _lastRoomHeap = 0;
        _changing = _safeWindow = false;
        _recheck = 0;
        _gcReason = null;
        System.Threading.Interlocked.Exchange(ref _exitNotice, 0);
        if (_lateTarget) { _lateTarget = false; QueueTargetRepair(); }
    }

    private Action _detachTargetRepair;
    private void QueueTargetRepair() => _repairTarget = true;

    private void PrepareBudget(Window root)
    {
        if (!_displayOptions.RoomMemory || !RoomPolicy.Constrained(DllCount, BootFootprint(), BootAvailable())) return;
        // Keep savings in reserve through the first room, even if the new
        // menu headroom would normally turn bulk atlas preloading back on.
        _constrained = true;
        if (_language.IsChinese && _textureMods.Count == 0)
        {
            long before = BootFootprint();
            foreach (var face in new[] { "NotoSansMonoCJKsc-Regular", "SourceHanSerifSC-Bold" })
            {
                try
                {
                    var font = DemandFont.Prepare("res://fonts/zhs/" + face + ".otf");
                    if (font != null) _fontPins.Add(font);
                }
                catch (Exception e) { _bootLog.Play("FONT fallback " + e.GetType().Name); }
            }
            _bootLog.Milestone($"FONT dynamic={_fontPins.Count} before={before} after={BootFootprint()}");
        }
        if (_displayOptions.NativeGraphics) return;
        _budgetRender = true;
        _detachTargetRepair?.Invoke();
        root.SizeChanged += QueueTargetRepair;
        _detachTargetRepair = () => root.SizeChanged -= QueueTargetRepair;
        ApplyBudgetTarget(root);
    }

    // Keep logical coordinates and input intact. Always derive the render
    // transform from the Window, never from a previous downscaled attachment.
    private void ApplyBudgetTarget(Window root)
    {
        _repairTarget = false;
        if (!_budgetRender || root.ContentScaleMode != Window.ContentScaleModeEnum.Viewport) return;
        var stretch = root.GetStretchTransform();
        var visible = root.GetVisibleRect().Size * stretch.Scale.Abs();
        int x = Mathf.RoundToInt(visible.X), y = Mathf.RoundToInt(visible.Y);
        if (x < y || y < 540 || x > 4096) return;
        var (w, h) = RoomPolicy.RenderTarget(x, y, _lateTarget);
        if (w == x) return;
        var rid = root.GetViewportRid();
        var canvas = stretch * root.GlobalCanvasTransform;
        try
        {
            RenderingServer.ViewportSetSize(rid, w, h);
            RenderingServer.ViewportSetGlobalCanvasTransform(rid, canvas.Scaled(new Vector2((float)w/x, (float)h/y)));
            _bootLog.Milestone($"TARGET base={x}x{y} render={w}x{h}");
        }
        catch (Exception e)
        {
            _budgetRender = false;
            RenderingServer.ViewportSetSize(rid, x, y);
            RenderingServer.ViewportSetGlobalCanvasTransform(rid, canvas);
            _bootLog.Play("TARGET fallback " + e.GetType().Name);
        }
    }

    private readonly RoomPolicy _roomPolicy = new();
    private readonly WeakReference[] _previousRooms = new WeakReference[8];
    private WeakReference _room;
    private int _roomCount, _roomFloor = -1;
    private bool _roomFailed, _changing, _safeWindow;
    public Func<(int Idle, int Removed)> CardPoolSweep;
    private ulong _recheck;
    private long _lastRoomBytes, _lastRoomHeap;

    private CombatResources _combatResources;
    public Func<string> ScenePatchStats;

    public void ObserveCombatResources(System.Reflection.Assembly game)
    {
        bool sparks = _displayOptions.SparkPool && ModLab && PortableSelection.Length == 0 && _textureMods.Count == 0;
        if (!sparks && !_displayOptions.RoomMemory && !_displayOptions.RecordFrames) return;
        try
        {
            _bootLog.Play($"ROOM management={_displayOptions.RoomMemory} extraAstc={_displayOptions.ExtraAstc} sparks={sparks}");
            _combatResources = new CombatResources(GetTree(), game, sparks, _displayOptions.RoomMemory, _bootLog.Play);
            if (_displayOptions.RoomMemory && DllCount >= 2)
            {
                WatchEntry(game);
                try { WatchExits(game); }
                catch (Exception e) { _bootLog.Play("ROOM exit fallback " + e.GetType().Name); }
            }
        }
        catch (Exception e) { _bootLog.Play("VFX fallback " + e.GetType().Name); }
    }

    private IntPtr _relief;
    private string _boundary;
    private bool _floorZeroSeen;
    private ulong _nextTrim;

    public void TrimModStartup()
    {
        if (_displayOptions.RoomMemory && DllCount >= 2) TrimIdlePages("mods", 512);
    }

    // Darwin's allocator can return unused pages without touching live
    // resources. A zero result is valid and is not a footprint measurement.
    private unsafe void TrimIdlePages(string phase, int limitMiB)
    {
        long available = BootAvailable();
        ulong now = Time.GetTicksMsec();
        if (available < 0 || available >= limitMiB * RoomPolicy.MiB || now < _nextTrim) return;
        _nextTrim = now + 3000;
        long before = BootFootprint();
        ulong start = Time.GetTicksUsec();
        long reported = _relief == IntPtr.Zero ? -1 :
            (long)((delegate* unmanaged<IntPtr, nuint, nuint>)_relief)(IntPtr.Zero, 64u << 20);
        _bootLog.Milestone($"ROOM trim={phase} before={before} after={BootFootprint()} available={available} remaining={BootAvailable()} reported={reported} us={Time.GetTicksUsec()-start}");
    }

    private void WatchEntry(System.Reflection.Assembly game)
    {
        var stages = new System.Collections.Generic.Dictionary<Type, string>();
        void Add(string name, string label)
        {
            var type = game.GetType("MegaCrit.Sts2.Core.Nodes." + name);
            if (type != null) stages[type] = label;
        }
        Add("Screens.MainMenu.NMainMenu", "menu");
        Add("Screens.MainMenu.NMultiplayerSubmenu", "lobby");
        Add("Screens.CharacterSelect.NMultiplayerLoadGameScreen", "resume");
        Add("Multiplayer.NRemoteLobbyPlayer", "peer");
        Add("NRun", "run");
        Add("Screens.Map.NMapScreen", "map");
        Add("Rooms.NEventRoom", "event");
        Add("Events.NAncientEventLayout", "ancient");
        Add("Rooms.NCombatRoom", "combat");
        var seen = new System.Collections.Generic.HashSet<string>();
        _combatResources.Boundary = type =>
        {
            if (!stages.TryGetValue(type, out var stage)) return;
            if (stage == "menu")
            {
                ResetRoomSession();
                seen.Clear();
                _floorZeroSeen = false;
            }
            if (!seen.Add(stage)) return;
            _bootLog.Milestone($"ROOM entry={stage} footprint={BootFootprint()} available={BootAvailable()} managed={GC.GetTotalMemory(false)}");
            if (stage is "menu" or "lobby" or "resume" or "peer" or "run" or "map")
            {
                _boundary = stage;
                _roomPolicy.QueueBoundary(Time.GetTicksMsec());
                _nextPlaySample = 0;
            }
        };
    }

    private int DllCount => PortableSelection.Length + (BaseLibSelected ? 1 : 0) + (DllModPairSelected ? 1 : 0);
    public bool GuardRoomShaders => _displayOptions.RoomMemory && DllCount >= 2;
    public bool TightModStartup => _displayOptions.RoomMemory && DllCount >= 2 &&
        (_constrained || RoomPolicy.TightStartup(DllCount, BootAvailable()));

    public bool ReduceMenuPreload()
    {
        if (!_displayOptions.RoomMemory || DllCount < 2) return false;
        long available = BootAvailable();
        if (!_constrained && !RoomPolicy.TightStartup(DllCount, available)) return false;
        _bootLog.Milestone($"ROOM menu-demand available={available}");
        if (_roomPolicy.AtMenu(Time.GetTicksMsec(), DllCount, available)) RequestRoomCollection("menu");
        return true;
    }

    public bool TrackRooms => !_roomFailed && !_suspended &&
        (_displayOptions.RoomMemory || _displayOptions.RecordFrames || _displayOptions.SparkPool);

    public void DisableRoomTracking(Exception error)
    {
        _roomFailed = true;
        _bootLog.Play("ROOM disabled " + error.GetType().Name);
    }

    private void SampleAllocation(ulong now, long start, long end)
    {
        if (_sampleAct != _roomAct || start < _sampleStart || now < _sampleTick)
        {
            _sampleAct = _roomAct;
            _sampleStart = start;
            _sampleTick = now;
            _sampleAlloc = 0;
        }
        _sampleAlloc += Math.Max(0, end - start);
        if (now - _sampleTick < 10000) return;
        _bootLog.Play($"ROOM allocation act={_sampleAct} floor={_roomFloor} ms={now-_sampleTick} main={end-_sampleStart} observer={_sampleAlloc}");
        _sampleTick = now;
        _sampleStart = end;
        _sampleAlloc = 0;
    }

    private void RoomSnapshot(string phase)
    {
        long bytes = BootFootprint(), heap = GC.GetTotalMemory(false);
        int alive = 0;
        foreach (var weak in _previousRooms) if (weak?.IsAlive == true) alive++;
        long delta = _lastRoomBytes == 0 ? 0 : bytes - _lastRoomBytes;
        long managedDelta = _lastRoomHeap == 0 ? 0 : heap - _lastRoomHeap;
        if (phase == "entered")
        {
            _lastRoomBytes = bytes;
            _lastRoomHeap = heap;
        }
        _bootLog.Play($"ROOM phase={phase} seq={_roomCount} floor={_roomFloor} pressure={_roomPolicy.Level} footprint={bytes} available={BootAvailable()} managed={heap} delta={delta} managedDelta={managedDelta} priorAlive8={alive} major={GC.CollectionCount(GC.MaxGeneration)} nodes={GetTree().GetNodeCount()} orphans={Performance.GetMonitor(Performance.Monitor.ObjectOrphanNodeCount)} resources={Performance.GetMonitor(Performance.Monitor.ObjectResourceCount)} textureBytes={RoomPolicy.TextureBytes(RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.TextureMemUsed))}");
    }

    // No strong references to game rooms. Sample faster only for a short
    // pending exit or for the second player-idle check.
    public void SampleRoom(object room, int floor, bool changing, bool safe, bool idleBeforeRoom, bool idleEvent,
        int act, bool emptyIdle, bool mapIdle, bool playerIdle)
    {
        ulong now = Time.GetTicksMsec();
        if (act >= 0) _roomAct = act;
        if (_combatResources?.Boundary != null && !_floorZeroSeen && floor == 0 && room == null)
        {
            _floorZeroSeen = true;
            _boundary = "floor0";
            _roomPolicy.QueueBoundary(now);
            _bootLog.Milestone($"ROOM entry=floor0 footprint={BootFootprint()} available={BootAvailable()} managed={GC.GetTotalMemory(false)}");
        }
        bool entered = !changing && room != null && !ReferenceEquals(room, _room?.Target);
        if (entered)
        {
            if (_room != null) _previousRooms[_roomCount % _previousRooms.Length] = _room;
            _room = new WeakReference(room);
            _roomFloor = floor;
            _roomCount++;
        }
        // Some reload paths skip the RunManager event. An observed empty
        // transition may arm the same short window, once per departure.
        if (_displayOptions.RoomMemory && DllCount >= 2 && changing && !_changing &&
            room == null && !_roomPolicy.ExitPending(now)) _roomPolicy.RoomExited(now);
        int previous = _roomPolicy.Level;
        long available = BootAvailable(), heap = GC.GetTotalMemory(false);
        bool collect = _roomPolicy.Observe(now, available, heap,
            GC.CollectionCount(GC.MaxGeneration), entered, changing, safe, DllCount >= 2);
        if (entered || previous != _roomPolicy.Level || (changing && !_changing))
        {
            _combatResources?.Pressure(_roomPolicy.Level);
            if (entered && ScenePatchStats != null) _bootLog.Play(ScenePatchStats());
        }
        if (changing && !_changing) RoomSnapshot("leaving");
        if (safe && !_safeWindow) RoomSnapshot("transition");
        _safeWindow = safe;
        _changing = changing;
        if (entered) RoomSnapshot("entered");
        if (previous != _roomPolicy.Level) RoomSnapshot("pressure");
        if (_recheck != 0 && now >= _recheck)
        {
            _recheck = 0;
            RoomSnapshot("settled");
            if (_gcReason != null)
            {
                _bootLog.Milestone($"ROOM recovery={_gcReason} act={_gcAct} floor={_gcFloor} majorDelta={GC.CollectionCount(GC.MaxGeneration)-_gcMajor} heapDelta={heap-_gcHeap} availableDelta={available-_gcAvailable}");
                _gcReason = null;
            }
        }
        if (!_displayOptions.RoomMemory) return;
        if (_roomPolicy.Level >= 2 && StopPreload != null)
        {
            StopPreload();
            StopPreload = null;
            LogPreload("PRELOAD pressure: future sessions on demand");
        }
        if (entered && CardPoolSweep != null)
        {
            try
            {
                var cards = CardPoolSweep();
                _bootLog.Play($"ROOM idleCards={cards.Idle} deadHandlersRemoved={cards.Removed}");
            }
            catch (Exception e)
            {
                CardPoolSweep = null;
                _bootLog.Play("ROOM card sweep unavailable " + e.GetType().Name);
            }
        }
        bool multi = DllCount >= 2;
        bool untouched = _touchCount == 0 && now >= _lastInteraction + 150;
        // Latch the lower target until returning to the menu. Never allocate a
        // replacement surface during an attack or in the last few MiB.
        if (_budgetRender && !_lateTarget && (mapIdle || idleEvent || emptyIdle) &&
            RoomPolicy.SmallerTarget(act, available))
        {
            _lateTarget = true;
            QueueTargetRepair();
        }
        string between = multi && !collect ?
            _roomPolicy.BetweenRooms(now, available, heap, emptyIdle, mapIdle && untouched) : null;
        if (collect || between != null)
        {
            _boundary = null;
            RequestRoomCollection(between ?? "transition");
        }
        else if (multi && _roomPolicy.CombatPressure(now, available, heap, playerIdle && untouched))
            RequestRoomCollection("combat");
        else if (multi && idleEvent &&
            _roomPolicy.EventPressure(now, available, heap, idleEvent))
            RequestRoomCollection("event");
        else if (_boundary != null)
        {
            var action = _roomPolicy.TakeBoundary(now, BootAvailable(), idleBeforeRoom || safe);
            if (action == RoomPolicy.EntryAction.Collect) RequestRoomCollection(_boundary);
            if (action == RoomPolicy.EntryAction.Trim) TrimIdlePages(_boundary, 100);
            if (idleBeforeRoom || safe || room != null) _boundary = null;
        }
    }

    private (bool Open, bool Enabled, bool Traveling, int Col, int Row, int Act, int Floor)? _mapState;
    public void ObserveTravel(bool open, bool enabled, bool traveling, int col, int row, int act, int floor)
    {
        var current = (open, enabled, traveling, col, row, act, floor);
        if (_mapState == current) return;
        _mapState = current;
        _bootLog.Milestone($"MAP open={open} enabled={enabled} traveling={traveling} col={col} row={row} act={act} floor={floor}");
    }

    private void RequestRoomCollection(string phase = "cleanup")
    {
        RoomSnapshot("before-gc");
        ulong start = Time.GetTicksUsec();
        _gcReason = phase;
        _gcAct = _roomAct;
        _gcFloor = _roomFloor;
        _gcHeap = GC.GetTotalMemory(false);
        _gcMajor = GC.CollectionCount(GC.MaxGeneration);
        _gcAvailable = BootAvailable();
        // Mono may still pause. Do not compact or wait for finalizers here.
        bool urgent = phase == "combat" || (phase is "exit" or "map" or "transition" &&
            _gcAvailable >= 0 && _gcAvailable < 100 * RoomPolicy.MiB);
        GC.Collect(GC.MaxGeneration, urgent ? GCCollectionMode.Forced : GCCollectionMode.Optimized,
            blocking: false, compacting: false);
        ulong elapsed = Time.GetTicksUsec()-start;
        _bootLog.Play($"ROOM gcRequestUs={elapsed}");
        _bootLog.Milestone($"ROOM request={phase} act={_roomAct} floor={_roomFloor} available={_gcAvailable} managed={_gcHeap} forced={urgent} us={elapsed}");
        if (phase != "combat" && DllCount >= 2) TrimIdlePages(phase, 256);
        _recheck = Time.GetTicksMsec() + 2000;
    }
}

// Reuse the original outline data through a Godot Variant. Never clear a
// cache with live glyph RIDs or copy the whole font into the managed heap.
internal static class DemandFont
{
    internal static FontFile Prepare(string path)
    {
        if (ResourceLoader.HasCached(path)) return null;
        using var source = ResourceLoader.Load<FontFile>(path, "", ResourceLoader.CacheMode.Ignore);
        if (source == null || !source.MultichannelSignedDistanceField || source.Fallbacks.Count != 0 ||
            source.GetCacheCount() == 0 || !source.HasChar(0x4E2D)) return null;
        var font = new FontFile();
        bool installed = false;
        try
        {
            using var data = source.Call(FontFile.MethodName.GetData);
            font.Call(FontFile.MethodName.SetData, data).Dispose();
            font.MsdfSize = source.MsdfSize;
            font.MsdfPixelRange = source.MsdfPixelRange;
            font.MultichannelSignedDistanceField = true;
            font.Antialiasing = source.Antialiasing;
            font.Hinting = source.Hinting;
            font.SubpixelPositioning = source.SubpixelPositioning;
            font.GenerateMipmaps = source.GenerateMipmaps;
            font.AllowSystemFallback = source.AllowSystemFallback;
            if (!font.HasChar(0x4E2D) || !font.HasChar(0x724C) || ResourceLoader.HasCached(path)) return null;
            font.TakeOverPath(path);
            installed = font.ResourcePath == path;
            return installed ? font : null;
        }
        finally { if (!installed) font.Dispose(); }
    }
}
