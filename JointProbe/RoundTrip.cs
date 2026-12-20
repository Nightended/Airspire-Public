using System;
using System.Reflection;
using Godot;

internal sealed class RoundTrip
{
    private int total;
    private bool late;
    internal ulong LastId { get; private set; }
    internal string Stage { get; private set; } = "IDLE";

    private static bool Matches(Node node, Assembly expected) =>
        node.GetType().Assembly == expected && node.GetType().FullName == "RoundNode";

    internal void Run(Node parent, int x, Assembly expected)
    {
        string id = x switch { 32 => "A", 96 => "B", _ => throw new ArgumentOutOfRangeException(nameof(x)) };
        Stage = "STALE";
        if (late) throw new InvalidOperationException("Late signal from released script");
        Stage = "PATH";
        string path = "res://airspire_lab/Proof" + id + ".tscn";
        if (ResourceLoader.Exists("res://airspire_lab/MissingProof.tscn") ||
            ResourceLoader.Exists("res://MissingRoundNode.cs") || !ResourceLoader.Exists(path))
            throw new InvalidOperationException("Unexpected scene path");
        Stage = "REJECT";
        // The original scene has the correct pack and input but no attached script.
        var plain = ResourceLoader.Load<PackedScene>("res://airspire_lab/" + id + ".tscn",
            "", ResourceLoader.CacheMode.Ignore).Instantiate<Node>();
        try
        {
            if (Matches(plain, expected)) throw new InvalidOperationException("Accepted unscripted scene");
        }
        finally { plain.Free(); }
        Stage = "LOAD";
        var scene = ResourceLoader.Load<PackedScene>(path, "", ResourceLoader.CacheMode.Ignore)
            ?? throw new InvalidOperationException("Scripted scene missing");
        Stage = "CREATE";
        var node = scene.Instantiate<Node>();
        ulong instance = node.GetInstanceId();
        int before = total;
        bool accepting = true;
        try
        {
            Stage = "BIND";
            if (!Matches(node, expected) ||
                instance == 0 || instance == LastId || node.Get("Marker").AsInt32() != x)
                throw new InvalidOperationException("Unexpected script, instance or exported marker: " + node.GetType());
            Stage = "CONNECT";
            long challenge = Random.Shared.Next(1, int.MaxValue);
            long response = challenge ^ x ^ (long)instance;
            long observed = 0, sender = 0;
            node.SetMeta("challenge", challenge);
            var receive = Callable.From<long,long>((source, answer) => {
                if (!accepting) { late = true; return; }
                total++;
                sender = source;
                observed = answer;
            });
            if (node.Connect("RoundProof", receive) != Error.Ok)
                throw new InvalidOperationException("Proof signal unavailable");
            Stage = "READY";
            parent.AddChild(node);
            if (!node.IsInsideTree() || node.GetMeta("round_order").AsString() != "ER" ||
                total != before + 1 || sender != (long)instance || observed != response ||
                node.GetMeta("reply").AsInt64() != response)
                throw new InvalidOperationException("Signal identity or script readback mismatch");
            Stage = "EXIT";
            parent.RemoveChild(node);
            if (node.IsInsideTree() || node.GetMeta("round_order").AsString() != "ERX")
                throw new InvalidOperationException("Exit order");
        }
        finally
        {
            accepting = false;
            if (node.GetParent() == parent) parent.RemoveChild(node);
            node.Free();
        }
        Stage = "FREE";
        if (late || GodotObject.IsInstanceValid(node) || total != before + 1)
            throw new InvalidOperationException("Stale node or extra signal");
        LastId = instance;
        GD.Print($"ROUND {id} id={instance} script={expected.GetName().Name} ERX reply OK");
        Stage = "OK";
    }
}
