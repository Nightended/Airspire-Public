using System;
using System.Reflection;
using System.Threading.Tasks;
using Godot;

// Kept in the host, independent of Harmony and external assemblies. Bind only
// when a pause menu appears. All save and gameplay operations belong to STS2.
internal sealed class BuiltinRestart
{
    private readonly Assembly game;
    private readonly bool chinese;
    private readonly Action<string> log;
    private bool busy;
    private bool failed;
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    private BuiltinRestart(Assembly assembly, bool zh, Action<string> trace)
    {
        game = assembly;
        chinese = zh;
        log = trace;
    }

    internal static void Attach(SceneTree tree, Assembly game, bool zh, Action<string> trace)
    {
        var handler = new BuiltinRestart(game, zh, trace);
        tree.NodeAdded += handler.Added;
        trace("RESTART built-in enabled");
    }

    private Type GameType(string name) => game.GetType("MegaCrit.Sts2.Core." + name, true)!;
    private static object Get(object obj, string name)
    {
        var t = obj as Type ?? obj.GetType();
        return (t.GetProperty(name, Flags) ?? throw new MissingMemberException(t.Name, name))
            .GetValue(obj is Type ? null : obj)!;
    }
    private object Instance(string name) => Get(GameType(name), "Instance");
    private static object Call(object obj, string name, params object[] args)
    {
        var t = obj as Type ?? obj.GetType();
        var method = t.GetMethod(name, Flags) ?? throw new MissingMethodException(t.Name, name);
        var parameters = method.GetParameters();
        if (args.Length > parameters.Length) throw new TargetParameterCountException();
        if (parameters.Length != args.Length)
        {
            int supplied = args.Length;
            Array.Resize(ref args, parameters.Length);
            for (int i = supplied; i < args.Length; ++i) args[i] = parameters[i].DefaultValue!;
        }
        return method.Invoke(obj is Type ? null : obj, args)!;
    }

    private static bool Allowed(object run) => Get(run, "IsInProgress") is true &&
        Get(run, "IsGameOver") is false && Get(run, "IsChangingRooms") is false &&
        Get(Get(run, "NetService"), "Type").ToString() == "Singleplayer";

    private void Added(Node node)
    {
        if (node.GetType().FullName != "MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu.NPauseMenu") return;
        node.Ready += () => Install(node);
    }

    private void Install(Node menu)
    {
        try
        {
            if (failed || !Allowed(Instance("Runs.RunManager"))) return;
            var box = menu.GetNode<Control>("%ButtonContainer");
            if (box.HasNode("AirspireRestart") || box.HasNode("QuickRestartButton")) return;
            var save = Instance("Saves.SaveManager");
            if (Get(save, "HasRunSave") is false && Get(save, "CurrentRunSaveTask") is not Task { IsCompleted: false }) return;
            var button = new Button {
                Name = "AirspireRestart", Text = chinese ? "快速重启" : "Quick restart",
                CustomMinimumSize = new Vector2(0, 64), FocusMode = Control.FocusModeEnum.All
            };
            button.AddThemeFontSizeOverride("font_size", 30);
            var template = box.GetNodeOrNull<Control>("SaveAndQuit")?.GetNodeOrNull<Control>("Label");
            if (template?.GetThemeFont("font") is Font font && (!chinese || font.HasChar('快')))
                button.AddThemeFontOverride("font", font);
            button.Pressed += () => _ = Restart(menu, button);
            box.AddChild(button);
            if (box.GetNodeOrNull<Node>("GiveUp") is Node giveUp) box.MoveChild(button, giveUp.GetIndex());
            log("RESTART button ready");
        }
        catch (Exception e) { log("RESTART unavailable " + e.GetBaseException().GetType().Name); }
    }

    private async Task Restart(Node menu, Button button)
    {
        if (failed || busy || button.Disabled) return;
        var tree = menu.GetTree();
        busy = button.Disabled = true;
        object? transition = null;
        string phase = "save";
        try
        {
            var run = Instance("Runs.RunManager");
            var save = Instance("Saves.SaveManager");
            var state = Get(run, "State");
            if (Get(save, "CurrentRunSaveTask") is Task writing) await writing;
            if (!GodotObject.IsInstanceValid(menu) || !menu.IsInsideTree() || !Allowed(run) ||
                !ReferenceEquals(state, Get(run, "State")) || Get(save, "HasRunSave") is false ||
                Get(save, "CurrentRunSaveTask") is Task { IsCompleted: false })
                throw new InvalidOperationException("Run changed");
            var result = Call(save, "LoadRunSave");
            if (Get(result, "Success") is not true) throw new InvalidOperationException("Unreadable save");
            var data = Get(result, "SaveData");
            if (!Equals(Get(data, "StartTime"), run.GetType().GetField("_startTime", Flags)!.GetValue(run)))
                throw new InvalidOperationException("Different run");
            var restored = Call(GameType("Runs.RunState"), "FromSerializable", data);
            var ng = Instance("Nodes.NGame");
            phase = "fade";
            transition = Get(ng, "Transition");
            await (Task)Call(transition, "FadeOut");
            if (!Allowed(run) || !ReferenceEquals(state, Get(run, "State")) ||
                !GodotObject.IsInstanceValid(menu) || !menu.IsInsideTree() ||
                Get(save, "CurrentRunSaveTask") is Task { IsCompleted: false })
                throw new InvalidOperationException("Stale pause menu");
            phase = "reload";
            Call(Get(run, "ActionQueueSet"), "Reset");
            if (Instance("Nodes.Audio.NRunMusicController") is object music) Call(music, "StopMusic");
            Call(run, "CleanUp");
            await (Task)Call(run, "SetUpSavedSingleplayer", restored, data);
            Call(Get(ng, "ReactionContainer"), "InitializeNetworking", Get(run, "NetService"));
            await (Task)Call(ng, "LoadRun", restored, Get(data, "PreFinishedRoom"));
            await (Task)Call(transition, "FadeIn");
            log("RESTART completed");
        }
        catch (Exception e)
        {
            log("RESTART failed " + phase + " " + e.GetBaseException().GetType().Name);
            if (transition != null)
            {
                try { await (Task)Call(transition, "FadeIn"); }
                catch (Exception fade) { log("RESTART recovery failed " + fade.GetBaseException().GetType().Name); }
            }
            failed = phase == "reload";
            var message = failed
                ? (chinese ? "重载未完成，请重新打开游戏后继续。" : "Reload failed. Reopen the game to continue.")
                : (chinese ? "无法重新载入当前存档，请稍后再试。" : "Cannot reload this save. Try again later.");
            if (GodotObject.IsInstanceValid(tree) && tree.Root != null)
            {
                var dialog = new AcceptDialog { Title = chinese ? "快速重启" : "Quick restart",
                    DialogText = message, ProcessMode = Node.ProcessModeEnum.Always };
                dialog.Confirmed += dialog.QueueFree;
                dialog.Canceled += dialog.QueueFree;
                tree.Root.AddChild(dialog);
                dialog.PopupCentered();
            }
        }
        finally
        {
            busy = false;
            if (GodotObject.IsInstanceValid(button)) button.Disabled = failed;
        }
    }
}
