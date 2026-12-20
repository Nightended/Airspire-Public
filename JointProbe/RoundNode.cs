using Godot;

// Both desktop and iOS construct this only in the runtime that owns Godot callbacks.
public partial class RoundNode : Node
{
    [Signal] public delegate void RoundProofEventHandler(long instance, long reply);
    [Export] public int Marker { get; set; }

    public override void _EnterTree() => SetMeta("round_order", "E");

    public override void _Ready()
    {
        SetMeta("round_order", GetMeta("round_order").AsString() + "R");
        long reply = GetMeta("challenge").AsInt64() ^ Marker ^ (long)GetInstanceId();
        SetMeta("reply", reply);
        EmitSignal(SignalName.RoundProof, (long)GetInstanceId(), reply);
    }

    public override void _ExitTree() =>
        SetMeta("round_order", GetMeta("round_order").AsString() + "X");
}
