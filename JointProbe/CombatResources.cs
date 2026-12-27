using System;
using Environment = System.Environment;
using System.Collections.Generic;
using System.Reflection;
using Godot;

// Only attach to the verified game's concrete node types. Nodes outside this
// room and edited scenes follow the original GodotSharp methods.
internal sealed class CombatResources : IDisposable
{
    private const string Path = "res://scenes/vfx/hit_spark_vfx.tscn";
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private readonly SceneTree tree;
    private readonly Action<string> log;
    private readonly Type roomType, sparkType, mapType;
    private readonly FieldInfo rent = typeof(PackedScene).GetField("AirspireRentSpark");
    private readonly FieldInfo release = typeof(Node).GetField("AirspireReturnSpark");
    private readonly FieldInfo specks, creature;
    private readonly Stack<Node> idle = new(8);
    private readonly int thread = Environment.CurrentManagedThreadId;
    private PackedScene scene;
    private Node room;
    private int capacity = 8, hits, stored, epoch;
    private bool enabled, subscribed;

    internal CombatResources(SceneTree tree, Assembly game, bool sparks, bool maps, Action<string> log)
    {
        this.tree = tree;
        this.log = log;
        const string ns = "MegaCrit.Sts2.Core.Nodes.";
        roomType = game.GetType(ns + "Rooms.NCombatRoom");
        sparkType = game.GetType(ns + "Vfx.NHitSparkVfx");
        mapType = maps ? game.GetType(ns + "Screens.Map.NMapDrawings") : null;
        specks = sparkType?.GetField("_specks", Private);
        creature = sparkType?.GetField("_creatureNode", Private);
        enabled = sparks && roomType != null && specks != null && creature != null &&
            rent?.FieldType == typeof(Func<Node>) && release?.FieldType == typeof(Func<bool>);
        log($"VFX sparkPool={enabled} mapGuard={mapType != null}");
        subscribed = enabled || mapType != null;
        if (subscribed) tree.NodeAdded += Added;
    }

    private static bool Live(Node n) => GodotObject.IsInstanceValid(n) && !n.IsQueuedForDeletion();

    internal Action<Type> Boundary;
    private void Added(Node node)
    {
        try
        {
            var type = node.GetType();
            Boundary?.Invoke(type);
            if (type == mapType)
            {
                // Ready populates the game's own per-map cached scenes first.
                node.Ready += () => { if (Live(node)) map = new WeakReference<Node>(node); };
                return;
            }
            if (!enabled) return;
            if (type == roomType)
            {
                Clear();
                room = node;
                node.TreeExiting += () => { if (room == node) Clear(); };
            }
            else if (type == sparkType && capacity > 0 && Live(room) && room.IsAncestorOf(node) &&
                node.SceneFilePath == Path && specks.GetValue(node) is GpuParticles2D emitter &&
                Live(emitter) && emitter.OneShot && release.GetValue(node) == null)
            {
                if (!GodotObject.IsInstanceValid(scene))
                {
                    if (scene != null) { Disable(new ObjectDisposedException(nameof(PackedScene))); return; }
                    if (ResourceLoader.GetCachedRef(Path) is not PackedScene cached ||
                        !GodotObject.IsInstanceValid(cached) || rent.GetValue(cached) != null) return;
                    rent.SetValue(cached, (Func<Node>)Rent);
                    scene = cached;
                }
                int generation = epoch;
                // _Ready starts FlashAndFree after this connection. Cancellation or
                // early QueueFree never sets completed and follows the stock path.
                bool completed = false;
                if (emitter.Connect(GpuParticles2D.SignalName.Finished,
                    Callable.From(() => completed = true), (uint)GodotObject.ConnectFlags.OneShot) != Error.Ok) return;
                release.SetValue(node, (Func<bool>)(() => completed && Return(node, generation)));
            }
        }
        catch (Exception e) { Disable(e); }
    }

    private Node Rent()
    {
        if (Environment.CurrentManagedThreadId != thread || !enabled || capacity == 0) return null;
        try
        {
            while (Live(room) && idle.TryPop(out var node))
            {
                if (!Live(node)) continue;
                node.RequestReady();
                hits++;
                return node;
            }
        }
        catch (Exception e) { Disable(e); }
        return null;
    }

    private bool Return(Node node, int generation)
    {
        if (Environment.CurrentManagedThreadId != thread || !enabled || generation != epoch ||
            idle.Count >= capacity || !Live(room) || !Live(node) || !room.IsAncestorOf(node)) return false;
        try
        {
            release.SetValue(node, null);
            // Leave the particle signal stack before removing the node.
            Callable.From(() => Store(node, generation)).CallDeferred();
            return true;
        }
        catch (Exception e) { Disable(e); return false; }
    }

    private void Store(Node node, int generation)
    {
        if (!Live(node)) return;
        try
        {
            if (enabled && generation == epoch && idle.Count < capacity && Live(room) && room.IsAncestorOf(node))
            {
                node.GetParent().RemoveChild(node);
                if (!Live(node)) return;
                creature.SetValue(node, null);
                idle.Push(node);
                stored++;
                return;
            }
        }
        catch (Exception e) { Disable(e); }
        if (Live(node)) node.QueueFree();
    }

    private WeakReference<Node> map;
    private void CheckMap(Node drawings, string fieldName, string name)
    {
        var field = mapType.GetField(fieldName, Private);
        if (field?.FieldType != typeof(PackedScene) ||
            field.GetValue(drawings) is not PackedScene old || GodotObject.IsInstanceValid(old)) return;
        // Never dispose a shared resource or overwrite a valid mod-provided scene.
        var fresh = ResourceLoader.Load<PackedScene>("res://scenes/screens/map/" + name + ".tscn",
            cacheMode: ResourceLoader.CacheMode.Ignore);
        if (GodotObject.IsInstanceValid(fresh))
        {
            field.SetValue(drawings, fresh);
            log("ROOM restored " + name);
        }
    }

    internal void Pressure(int level)
    {
        capacity = level >= 2 ? 0 : level == 1 ? 2 : 8;
        Trim();
        try
        {
            if (map != null && map.TryGetTarget(out var drawings) && Live(drawings) && drawings.IsInsideTree())
            {
                CheckMap(drawings, "_lineDrawScene", "map_line_draw");
                CheckMap(drawings, "_lineEraseScene", "map_line_erase");
            }
        }
        catch (Exception e) { map = null; log("ROOM map fallback " + e.GetType().Name); }
    }

    private void Trim()
    {
        while (idle.Count > capacity)
            if (idle.TryPop(out var node) && Live(node)) node.QueueFree();
    }

    private void Disable(Exception e)
    {
        enabled = false;
        log("VFX disabled " + e.GetType().Name);
        Clear();
    }

    private void Clear()
    {
        epoch++;
        room = null;
        if (scene != null)
        {
            if (GodotObject.IsInstanceValid(scene) && Equals(rent.GetValue(scene), (Func<Node>)Rent))
                rent.SetValue(scene, null);
            scene = null;
            log($"VFX spark stored={stored} reused={hits}");
        }
        stored = hits = 0;
        int limit = capacity;
        capacity = 0;
        Trim();
        capacity = limit;
    }

    public void Dispose()
    {
        enabled = false;
        if (subscribed && GodotObject.IsInstanceValid(tree)) tree.NodeAdded -= Added;
        subscribed = false;
        Clear();
    }
}
