using System;
using System.Globalization;
using Godot;

public partial class ManagedProbe : Control
{
    [Signal] public delegate void PingEventHandler(int value);

    private const string SavePath = "user://airspire-managed-startups-v1.txt";
    private Label _status;
    private string _checks = "Starting";
    private bool _signalOk;
    private int _pauses;
    private int _resumes;

    public override void _Ready()
    {
        _status = GetNode<Label>("Status");
        var step = "_Ready";
        try
        {
            _checks = "C# READY";
            step = "signal";
            Ping += OnPing;
            EmitSignal(SignalName.Ping, 37);
            Ping -= OnPing;
            if (!_signalOk) throw new InvalidOperationException("Callback did not receive 37.");
            _checks += "\nSIGNAL OK (37)";

            step = "scene";
            var packed = GD.Load<PackedScene>("res://Fixture.tscn");
            if (packed == null) throw new InvalidOperationException("Fixture.tscn not found.");
            var instance = packed.Instantiate();
            AddChild(instance);
            if (instance.GetNodeOrNull<Node>("FixtureMarker37") == null)
                throw new InvalidOperationException("Missing instantiated marker.");
            instance.QueueFree();
            _checks += "\nBUNDLED SCENE OK";

            step = "save";
            var count = FileAccess.FileExists(SavePath) ? ReadCount() : 0;
            var next = checked(count + 1);
            using (var output = FileAccess.Open(SavePath, FileAccess.ModeFlags.Write))
            {
                if (output == null) throw new InvalidOperationException(FileAccess.GetOpenError().ToString());
                output.StoreString(next.ToString(CultureInfo.InvariantCulture));
                output.Flush();
                if (output.GetError() != Error.Ok)
                    throw new InvalidOperationException(output.GetError().ToString());
            }
            if (ReadCount() != next) throw new InvalidOperationException("Readback mismatch.");
            _checks += $"\nSAVE OK: {count} -> {next}";
        }
        catch (Exception ex)
        {
            _checks += $"\nFAIL {step}: {ex.Message}";
            GD.PushError(ex.ToString());
        }
        ShowStatus();
    }

    private void OnPing(int value) => _signalOk = value == 37;

    private static int ReadCount()
    {
        using var input = FileAccess.Open(SavePath, FileAccess.ModeFlags.Read);
        if (input == null) throw new InvalidOperationException(FileAccess.GetOpenError().ToString());
        if (!int.TryParse(input.GetAsText(), NumberStyles.None, CultureInfo.InvariantCulture, out var count))
            throw new InvalidOperationException("Invalid stored startup count.");
        return count;
    }

    public override void _Notification(int what)
    {
        if (what == NotificationApplicationPaused) _pauses++;
        else if (what == NotificationApplicationResumed) _resumes++;
        else return;
        ShowStatus();
    }

    private void ShowStatus()
    {
        if (_status == null) return;
        _status.Text = $"AIRSPIRE MANAGED PROBE\n{_checks}\nPAUSE: {_pauses}   RESUME: {_resumes}";
        GD.Print(_status.Text);
    }
}
