using System;
using Godot;

public partial class ManagedProbe
{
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
            if (_displayOptions.RoomMemory && DllCount >= 2) WatchEntry(game);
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
    public bool TightModStartup => _displayOptions.RoomMemory && DllCount >= 2 &&
        RoomPolicy.TightStartup(DllCount, BootAvailable());

    public bool ReduceMenuPreload()
    {
        if (!_displayOptions.RoomMemory || DllCount < 2) return false;
        long available = BootAvailable();
        if (!RoomPolicy.TightStartup(DllCount, available)) return false;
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
        _bootLog.Play($"ROOM phase={phase} seq={_roomCount} floor={_roomFloor} pressure={_roomPolicy.Level} footprint={bytes} available={BootAvailable()} managed={heap} delta={delta} managedDelta={managedDelta} priorAlive8={alive} major={GC.CollectionCount(GC.MaxGeneration)} nodes={GetTree().GetNodeCount()} orphans={Performance.GetMonitor(Performance.Monitor.ObjectOrphanNodeCount)} resources={Performance.GetMonitor(Performance.Monitor.ObjectResourceCount)} textureBytes={RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.TextureMemUsed)}");
    }

    // Called by the existing 500 ms observer. Never retain a run, room or resource.
    public void SampleRoom(object room, int floor, bool changing, bool safe, bool idleBeforeRoom)
    {
        ulong now = Time.GetTicksMsec();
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
        int previous = _roomPolicy.Level;
        bool collect = _roomPolicy.Observe(now, BootAvailable(), GC.GetTotalMemory(false),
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
        if (collect)
        {
            _boundary = null;
            RequestRoomCollection("transition");
        }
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
        // Mono can still block. Never wait for finalizers or collect in active combat.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: false);
        _bootLog.Play($"ROOM gcRequestUs={Time.GetTicksUsec()-start}");
        if (DllCount >= 2) TrimIdlePages(phase, 256);
        _recheck = Time.GetTicksMsec() + 2000;
    }
}
