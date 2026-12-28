using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

if (args is ["--access", var host, var game, var modPath, var code, var build, var count])
{
    AccessAudit.Run(host, game, modPath, code, build, int.Parse(count));
    return;
}

InputTests.Run();
System.Console.WriteLine("PASS synthetic Mod packages, startup, saves and diagnostic export");

// Optional local-only integration check. No user code is executed and no
// files in the supplied documents, bundle or workshop folders are modified.
if (args.Length == 0) return;
if (args is not ["--local", var documents, var bundle, .. var packs] || packs.Length == 0)
    throw new ArgumentException("--local DOCUMENTS BUNDLE ZIP [ZIP ...]");
var inventory = DllModAudit.GameInventory(documents);
var root = Directory.CreateTempSubdirectory("airspire-regression-");
try
{
    var selected = new List<DllModAudit.RuntimeModule>();
    foreach (string path in packs)
    {
        if (Path.GetFileName(path).Equals(DllModAudit.PairName, StringComparison.OrdinalIgnoreCase))
            selected.AddRange(DllModAudit.ReadPair(path, true));
        else if (DllModAudit.DetectPackage(path) == DllModAudit.PackageKind.Texture)
            LocalMods.Install(root.FullName, path, _ => { });
        else
            DllModAudit.InstallPortable(root.FullName, path);
    }
    LocalMods.CheckSelection(root.FullName, LocalMods.Installed(root.FullName).ToList());
    var files = DllModAudit.PortableInstalled(root.FullName).ToArray();
    selected.AddRange(DllModAudit.ResolvePortable(root.FullName, files, selected.Count > 0, selected.Count > 0, true));
    DllModAudit.CheckRuntime(selected.ToArray(), inventory, bundle, Console.WriteLine);
    foreach (var module in selected)
    {
        var tree = new DllModAudit.WorkingTree(root.FullName, module);
        if (module.Libraries != null)
            foreach (var (name, image) in module.Libraries)
            {
                string file = tree.StageLibrary(module, name);
                if (!File.ReadAllBytes(file).AsSpan().SequenceEqual(image)) throw new InvalidDataException(name);
            }
        tree.Publish();
    }
    Console.WriteLine($"PASS local preflight DLL={selected.Count} texture={LocalMods.Installed(root.FullName).Count()}");
}
finally { root.Delete(recursive: true); }
