using System;
using System.IO;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;

internal static partial class CodeProbe
{
    const string DirectoryHash = "bc9a8086d43cecff3150e08cd6e985b1c076a7f859594ae119c48342cd5a1445";
    const string ScenesHash = "4c278f3b0771bbb2ad75e6143b79cda120fbcc8585c410d62016472567280ceb";
    const string Menu = "scenes/screens/main_menu.tscn";

    internal static void CheckSceneGuard()
    {
        var temp = Directory.CreateTempSubdirectory("airspire-index-");
        try
        {
            string folder = Directory.CreateDirectory(Path.Combine(temp.FullName,"Game")).FullName;
            File.WriteAllBytes(Path.Combine(folder,"SlayTheSpire2.pck"),new byte[128]);
            try { SceneMap(temp.FullName,Array.Empty<byte>(),_=>{}); }
            catch (InvalidDataException ex) when (ex.Message=="PCK SIZE") { return; }
            throw new Exception("Accepted truncated pack");
        }
        finally { temp.Delete(true); }
    }

    // Only read the pinned index and text scenes. Never deserialize a PackedScene.
    static string SceneMap(string docs, byte[] game, Action<string> log, HashSet<string>? selected = null, Dictionary<string,string>? allPaths = null)
    {
        string path = Path.Combine(docs,"Game","SlayTheSpire2.pck");
        Inspect(path,false);
        using var pack = File.OpenRead(path);
        if (pack.Length != 2163073192L) throw new InvalidDataException("PCK SIZE");
        pack.Position = 2161708968L;
        var index = new byte[1364224];
        pack.ReadExactly(index);
        if (!Convert.ToHexString(SHA256.HashData(index)).Equals(DirectoryHash,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("PCK INDEX HASH");
        using var reader = new BinaryReader(new MemoryStream(index,false));
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var scripts = new HashSet<string>(StringComparer.Ordinal);
        var menu = new HashSet<string>(StringComparer.Ordinal);
        int entries = reader.ReadInt32(), scenes = 0, references = 0;
        for (int i=0; i<entries; i++)
        {
            string name = Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadInt32())).TrimEnd((char)0);
            long offset = reader.ReadInt64()+112;
            int size = checked((int)reader.ReadInt64());
            reader.BaseStream.Position += 20;
            if (!name.EndsWith(".tscn",StringComparison.Ordinal)) continue;
            scenes++;
            pack.Position = offset;
            byte[] bytes = new byte[size];
            pack.ReadExactly(bytes);
            digest.AppendData(bytes);
            using var lines = new StringReader(Encoding.UTF8.GetString(bytes));
            while (lines.ReadLine() is string line)
            {
                if (!line.StartsWith("[ext_resource ",StringComparison.Ordinal)) continue;
                int start = line.IndexOf("path=\"res://",StringComparison.Ordinal);
                if (start < 0) continue;
                start += 6;
                int end = line.IndexOf('"', start);
                if (end < 0) continue;
                var script = line.Substring(start,end-start);
                if (!script.EndsWith(".cs",StringComparison.Ordinal)) continue;
                scripts.Add(script);
                references++;
                if (name == Menu) menu.Add(script);
            }
        }
        if (!Convert.ToHexString(digest.GetHashAndReset()).Equals(ScenesHash,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("SCENE HASH");
        var table = new Dictionary<string,string>(StringComparer.Ordinal);
        using var pe = new PEReader(new MemoryStream(game,false));
        var md = pe.GetMetadataReader();
        foreach (var handle in md.TypeDefinitions)
        {
            var type = md.GetTypeDefinition(handle);
            foreach (var ah in type.GetCustomAttributes())
            {
                var a = md.GetCustomAttribute(ah);
                if (a.Constructor.Kind != HandleKind.MemberReference) continue;
                var parent = md.GetMemberReference((MemberReferenceHandle)a.Constructor).Parent;
                if (parent.Kind != HandleKind.TypeReference ||
                    md.GetString(md.GetTypeReference((TypeReferenceHandle)parent).Name) != "ScriptPathAttribute") continue;
                var blob = md.GetBlobReader(a.Value);
                if (blob.ReadUInt16()!=1) throw new InvalidDataException("ATTRIBUTE");
                var script = blob.ReadSerializedString() ?? "";
                if (!table.TryAdd(script,md.GetString(type.Namespace)+"."+md.GetString(type.Name)))
                    throw new InvalidDataException("DUPLICATE SCRIPT "+script);
            }
        }
        int matched = 0, menuCount = 0;
        foreach (var script in scripts)
        {
            if (!table.TryGetValue(script,out string? type)) { log("Unmatched "+script); continue; }
            matched++;
            if (menu.Contains(script)) { menuCount++; log("Menu "+script+" => "+type); }
        }
        if (scenes!=1061 || references!=1334 || scripts.Count!=680 || menu.Count!=7)
            throw new InvalidDataException("SCENE PROFILE");
        if (selected != null && (matched != 680 || menuCount != 7))
            throw new InvalidDataException("SCRIPT MAP");
        selected?.UnionWith(menu);
        if (allPaths != null)
            foreach (var script in scripts) allPaths.Add(script,table[script]);
        return $"Scenes {scenes}   C# refs {references}\nPaths {matched}/{scripts.Count}   Menu {menuCount}/{menu.Count}\nPath match only / no scene loaded";
    }

    internal static void CheckBridge()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SENTRY_GODOT_LIB_PATH")) ||
            NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(),
                "csharp_interop_register_managed_functions",out _))
            throw new InvalidDataException("SENTRY NATIVE PRESENT");
    }

    static string InspectGame(Dictionary<string,byte[]> files, Action<string> log)
    {
        CheckBridge();
        log("No Sentry bridge detected. Loading pinned game in private context.");
        var scope = new Scope(files);
        var apiAssembly = scope.LoadFromAssemblyName(new AssemblyName(Api));
        var assembly = scope.LoadFromAssemblyName(new AssemblyName(Game));
        if (AssemblyLoadContext.GetLoadContext(assembly)!=scope || AssemblyLoadContext.GetLoadContext(apiAssembly)!=scope)
            throw new InvalidDataException("CONTEXT");
        return InspectLoadedGame(scope,apiAssembly,assembly,log,false);
    }

    static string InspectLoadedGame(Scope scope, Assembly apiAssembly, Assembly assembly, Action<string> log, bool strict)
    {
        var node = apiAssembly.GetType("Godot.Node",true)!;
        log("GAME LOAD OK / GetTypes");
        Type?[] types;
        var errors = new HashSet<string>();
        void Report(Exception e)
        {
            if (errors.Add(e.Message) && errors.Count<=12) log(e.GetType().Name+" "+e.Message);
        }
        try { types = assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types;
            foreach (var e in ex.LoaderExceptions) if (e != null) Report(e);
        }
        int count=0, nodes=0, paths=0, dispatch=0, inherited=0, engine=0, menu=0;
        foreach (var type in types)
        {
            if (type == null) continue;
            count++;
            try
            {
                if (!node.IsAssignableFrom(type)) continue;
                nodes++;
                foreach (var attr in type.CustomAttributes)
                    if (attr.AttributeType.Name=="ScriptPathAttribute" && attr.AttributeType.Assembly==apiAssembly)
                    {
                        paths++;
                        break;
                    }
                var method = type.GetMethod("InvokeGodotClassMethod",
                    BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                if (method?.DeclaringType == type) dispatch++;
                else
                {
                    log($"Dispatch {type.FullName} via {method?.DeclaringType?.FullName ?? "none"}");
                    if (method?.DeclaringType?.Assembly == assembly) inherited++;
                    else if (method?.DeclaringType?.Assembly == apiAssembly) engine++;
                }
                if (type.FullName == "MegaCrit.Sts2.Core.Nodes.Screens.MainMenu.NMainMenu")
                {
                    log("Menu class resolved, checking signatures");
                    foreach (var m in type.GetMethods(BindingFlags.NonPublic | BindingFlags.Public |
                             BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    {
                        _ = m.ReturnType;
                        foreach (var parameter in m.GetParameters()) _ = parameter.ParameterType;
                        menu++;
                    }
                }
            }
            catch (Exception ex) { Report(ex); }
        }
        foreach (var item in scope.Assemblies) log("Resolved "+item.GetName().Name);
        if (strict && (count!=10866 || nodes!=725 || paths!=725 || dispatch!=718 || inherited!=2 ||
            engine!=5 || menu!=56 || errors.Count!=0)) throw new InvalidDataException("GAME PROFILE");
        return $"GAME LOAD OK   Types {count}/10866\nNodes {nodes}/725   Paths {paths}/725\nDispatch {dispatch}+{inherited}+{engine}  Menu {menu}/56  Errors {errors.Count}\nReflection only / no registration";
    }
}
