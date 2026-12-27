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
        }
        catch (Exception e) { _bootLog.Play("VFX fallback " + e.GetType().Name); }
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
        if (_roomPolicy.AtMenu(Time.GetTicksMsec(), DllCount, available)) RequestRoomCollection();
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
    public void SampleRoom(object room, int floor, bool changing, bool safe)
    {
        ulong now = Time.GetTicksMsec();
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
        if (collect) RequestRoomCollection();
    }

    private (bool Open, bool Enabled, bool Traveling, int Col, int Row, int Act, int Floor)? _mapState;
    public void ObserveTravel(bool open, bool enabled, bool traveling, int col, int row, int act, int floor)
    {
        var current = (open, enabled, traveling, col, row, act, floor);
        if (_mapState == current) return;
        _mapState = current;
        _bootLog.Milestone($"MAP open={open} enabled={enabled} traveling={traveling} col={col} row={row} act={act} floor={floor}");
    }

    private void RequestRoomCollection()
    {
        RoomSnapshot("before-gc");
        ulong start = Time.GetTicksUsec();
        // Mono can still block. Never wait for finalizers or collect in active combat.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: false);
        _bootLog.Play($"ROOM gcRequestUs={Time.GetTicksUsec()-start}");
        _recheck = Time.GetTicksMsec() + 2000;
    }
}
