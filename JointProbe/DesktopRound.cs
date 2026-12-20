using System;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using Godot;
using Godot.Bridge;

// Desktop only. Loaded by the isolated Godot process before any iOS export.
public partial class DesktopRound : Node
{
    public override void _Ready() => Callable.From(CheckDesktop).CallDeferred();

    private void CheckDesktop()
    {
        var round = new RoundTrip();
        string stage = "ASSEMBLY";
        try
        {
            string[] args = OS.GetCmdlineUserArgs();
            if (args.Length != 3) throw new ArgumentException("Expected fixture and two packs");
            var context = AssemblyLoadContext.GetLoadContext(typeof(DesktopRound).Assembly);
            using var stream = File.OpenRead(args[0]);
            var assembly = context.LoadFromStream(stream);
            stage = "METADATA";
            var type = assembly.GetType("RoundNode", true);
            if (type.BaseType != typeof(Node) || assembly == typeof(DesktopRound).Assembly ||
                !assembly.CustomAttributes.Any(a => a.AttributeType.Name == "AssemblyHasScriptsAttribute") ||
                !type.CustomAttributes.Any(a => a.AttributeType.Name == "ScriptPathAttribute" &&
                    a.ConstructorArguments.Count == 1 && (string)a.ConstructorArguments[0].Value == "res://RoundNode.cs"))
                throw new InvalidOperationException("Missing script metadata or wrong GodotSharp identity");
            stage = "REGISTER";
            ScriptManagerBridge.LookupScriptsInAssembly(assembly);
            stage = "MOUNT";
            foreach (string file in args.Skip(1))
                if (!ProjectSettings.LoadResourcePack(file, false)) throw new IOException("Mount failed");
            stage = "SCENE";
            foreach (int x in new[] { 32, 96, 32 }) round.Run(this, x, assembly);
            GD.Print("AIRSPIRE DESKTOP DIRECT A-B-A OK");
            GetTree().Quit();
        }
        catch (Exception e)
        {
            GD.Print("DESKTOP DIRECT FAILED " + stage + "/" + round.Stage + " " + e);
            GetTree().Quit(1);
        }
    }
}
