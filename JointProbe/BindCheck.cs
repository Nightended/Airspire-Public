using System;
using System.IO;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Loader;
using System.Runtime.InteropServices;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Reflection.Metadata.Ecma335;

internal static partial class CodeProbe
{
    // Use an isolated instance of the pinned API's managed path map. The global
    // ScriptManagerBridge also calls NativeFuncs, which belong to the live API, not this inspection copy.
    static string BindScripts(string docs, Dictionary<string,byte[]> files, Action<string> log)
    {
        var menu = new HashSet<string>(StringComparer.Ordinal);
        var paths = new Dictionary<string,string>(StringComparer.Ordinal);
        log(SceneMap(docs,files[Game],log,menu,paths));
        CheckBridge();
        var scope = new Scope(files);
        var api = scope.LoadFromAssemblyName(new AssemblyName(Api));
        var game = scope.LoadFromAssemblyName(new AssemblyName(Game));
        if (AssemblyLoadContext.GetLoadContext(api) != scope || AssemblyLoadContext.GetLoadContext(game) != scope)
            throw new InvalidDataException("BIND CONTEXT");
        log(InspectLoadedGame(scope,api,game,log,true));
        string platform = CheckPlatform(files,log);
        string members = ResolvePlatformMembers(files[Game],game,scope,log);
        log(members);
        log("Reading AssemblyHasScriptsAttribute");
        var marker = api.GetType("Godot.AssemblyHasScriptsAttribute",true)!;
        var attributes = game.GetCustomAttributes(marker,false);
        if (attributes.Length!=1) throw new InvalidDataException("MANIFEST COUNT");
        var attr = attributes[0];
        if ((bool)marker.GetProperty("RequiresLookup")!.GetValue(attr)! ||
            marker.GetProperty("ScriptTypes")!.GetValue(attr) is not Type[] declarations || declarations.Length != 745)
            throw new InvalidDataException("SCRIPT MANIFEST");
        var node = api.GetType("Godot.Node",true)!;
        var registry = api.GetType("Godot.Bridge.ScriptManagerBridge+PathScriptTypeBiMap",true)!;
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var add = registry.GetMethod("Add",flags) ?? throw new MissingMethodException("Add");
        var remove = registry.GetMethod("RemoveByScriptType",flags) ?? throw new MissingMethodException("Remove");
        var forward = registry.GetMethod("TryGetScriptType",flags) ?? throw new MissingMethodException("Find type");
        var reverse = registry.GetMethod("TryGetScriptPath",flags) ?? throw new MissingMethodException("Find path");
        var map = Activator.CreateInstance(registry,true)!;
        var targets = new Dictionary<string,Type>(StringComparer.Ordinal);
        log("Reading script declarations");
        foreach (var expected in paths)
        {
            var t = game.GetType(expected.Value,true)!;
            foreach (var attribute in t.CustomAttributes)
            {
                if (attribute.AttributeType.Name != "ScriptPathAttribute" || attribute.AttributeType.Assembly != api)
                    continue;
                var path = (string)attribute.ConstructorArguments[0].Value!;
                if (path == expected.Key) targets.Add(path,t);
            }
        }
        if (targets.Count != 680) throw new InvalidDataException("DECLARATIONS "+targets.Count);
        var bases = new List<string>();
        foreach (string path in new SortedSet<string>(menu,StringComparer.Ordinal))
        {
            var type = targets[path];
            var parent = type.BaseType;
            while (parent != null && parent.Assembly == game) parent = parent.BaseType;
            if (parent == null || parent.Assembly != api || !node.IsAssignableFrom(parent))
                throw new InvalidDataException("MENU BASE "+type.Name);
            log("HOST BASE "+type.Name+" -> "+parent.FullName);
            bases.Add(parent.Name);
        }
        for (int round = 1; round <= 2; round++)
        {
            log("Local path map round "+round);
            foreach (var pair in targets) add.Invoke(map,new object[]{pair.Key,pair.Value});
            foreach (var pair in targets)
            {
                object?[] a = {pair.Key,null}, b = {pair.Value,null};
                if (!(bool)forward.Invoke(map,a)! || a[1] as Type != pair.Value ||
                    !(bool)reverse.Invoke(map,b)! || b[1] as string != pair.Key)
                    throw new InvalidDataException("MAP "+pair.Key);
            }
            foreach (var pair in targets) remove.Invoke(map,new object[]{pair.Value});
            foreach (var pair in targets)
                if ((bool)forward.Invoke(map,new object?[]{pair.Key,null})! ||
                    (bool)reverse.Invoke(map,new object?[]{pair.Value,null})!)
                    throw new InvalidDataException("STALE "+pair.Key);
            log("Round "+round+" forward/reverse/remove 680/680");
        }
        string report = RegisterManaged(api,game,declarations,targets,menu,log);
        files.Clear();
        return "LOCAL 680/680 x2\n"+report+"\n"+members+"\n"+platform+"|"+string.Join(",",bases);
    }

    // Only the per-class portion of LookupScriptsInAssembly is managed-only.
    // The pinned API's outer method also calls through the native callback table.
    static string RegisterManaged(Assembly api, Assembly game, Type[] declarations,
        Dictionary<string,Type> targets, HashSet<string> menu, Action<string> log)
    {
        const BindingFlags stat = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        const BindingFlags inst = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var native = api.GetType("Godot.NativeInterop.NativeFuncs",true)!;
        if (native.GetField("initialized",stat)?.GetValue(null) is not false)
            throw new InvalidDataException("EXPECTED ISOLATED API");
        log("Mono NativeFuncs.initialized=false / engine attachment blocked");
        var bridge = api.GetType("Godot.Bridge.ScriptManagerBridge",true)!;
        var register = bridge.GetMethod("<LookupScriptsInAssembly>g__LookupScriptForClass|13_0",stat)
            ?? throw new MissingMethodException("class lookup");
        var map = bridge.GetField("_pathTypeBiMap",stat)!.GetValue(null)!;
        var registry = map.GetType();
        var remove = registry.GetMethod("RemoveByScriptType",inst)!;
        var forward = registry.GetMethod("TryGetScriptType",inst)!;
        var reverse = registry.GetMethod("TryGetScriptPath",inst)!;
        var manifest = new Dictionary<string,Type>(StringComparer.Ordinal);
        foreach (Type t in declarations)
        {
            if (t.Assembly != game) throw new InvalidDataException("FOREIGN SCRIPT");
            foreach (var attr in t.CustomAttributes)
                if (attr.AttributeType == api.GetType("Godot.ScriptPathAttribute",true))
                    manifest.Add((string)attr.ConstructorArguments[0].Value!,t);
        }
        if (manifest.Count != declarations.Length) throw new InvalidDataException("PATH COUNT");
        foreach (var pair in targets)
            if (!manifest.TryGetValue(pair.Key,out var t) || t!=pair.Value)
                throw new InvalidDataException("MANIFEST "+pair.Key);
        void Verify(bool present)
        {
            foreach (var pair in manifest)
            {
                object?[] a = {pair.Key,null}, b = {pair.Value,null};
                if ((bool)forward.Invoke(map,a)! != present || (bool)reverse.Invoke(map,b)! != present ||
                    (present && (a[1] as Type != pair.Value || b[1] as string != pair.Key)))
                    throw new InvalidDataException("REGISTRY "+pair.Key);
            }
        }
        int constructors=0, menus=0;
        foreach (var pair in targets)
        {
            var t = pair.Value;
            bool valid = !t.IsAbstract && !t.ContainsGenericParameters &&
                t.GetConstructor(inst,null,Type.EmptyTypes,null)!=null;
            if (valid) constructors++;
            if (!valid) log("No default constructor "+t.FullName);
            if (!menu.Contains(pair.Key)) continue;
            if (valid) menus++;
            string hooks="";
            foreach (var name in new[]{"_EnterTree","_Ready","_ExitTree"})
            {
                var m=t.GetMethod(name,inst,null,Type.EmptyTypes,null);
                if (m==null || m.ReturnType!=typeof(void)) throw new InvalidDataException("HOOK "+t.Name+name);
                hooks+=" "+name+"="+m.DeclaringType!.Name;
            }
            log($"Menu {t.Name} ctor={valid}"+hooks);
        }
        if (constructors!=680 || menus!=7) throw new InvalidDataException("CONSTRUCTOR PROFILE");
        string signatures = $"Ctor sig {constructors}/680  Menu {menus}/7";
        log(signatures);
        Verify(false);
        var added = new List<Type>();
        try
        {
            foreach (Type t in declarations)
            {
                try { register.Invoke(null,new object[]{t}); }
                catch (Exception ex)
                {
                    log("Registration failed "+t.FullName+" "+ex);
                    // Only a clean rollback permits independent host checks to continue.
                    if (ex.GetBaseException() is MissingMemberException or TypeLoadException)
                        return $"Mono FAIL at {added.Count+1}/745  "+signatures;
                    throw;
                }
                added.Add(t);
            }
            Verify(true);
            log("Mono ScriptManagerBridge 745/745 / scene paths 680/680");
        }
        finally
        {
            foreach (Type t in added) remove.Invoke(map,new object[]{t});
            Verify(false);
            log("Mono registry cleanup OK");
        }
        return "Mono paths 745/745  "+signatures;
    }

    static string ResolvePlatformMembers(byte[] bytes, Assembly game, Scope scope, Action<string> log)
    {
        using var pe = new PEReader(new MemoryStream(bytes,false));
        var md = pe.GetMetadataReader();
        var counts = new SortedDictionary<string,int>();
        int total=0, resolved=0;
        foreach (var h in md.MemberReferences)
        {
            var member=md.GetMemberReference(h);
            var owner=member.Parent;
            while (owner.Kind==HandleKind.TypeReference)
                owner=md.GetTypeReference((TypeReferenceHandle)owner).ResolutionScope;
            if (owner.Kind!=HandleKind.AssemblyReference) continue;
            string name=md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)owner).Name);
            if (name is not ("Steamworks.NET" or "Sentry" or "Sentry.Godot" or "0Harmony" or
                "Vortice.DXGI" or "Vortice.DirectX" or "SharpGen.Runtime" or "SharpGen.Runtime.COM")) continue;
            total++;
            counts.TryGetValue(name,out int n);
            counts[name]=n+1;
            try
            {
                var symbol=game.ManifestModule.ResolveMember(MetadataTokens.GetToken(h));
                if (symbol==null || AssemblyLoadContext.GetLoadContext(symbol.Module.Assembly)!=scope)
                    throw new InvalidDataException("MEMBER SCOPE");
                resolved++;
            }
            catch (Exception ex)
            {
                if (total-resolved<=10) log($"Member {name} {md.GetString(member.Name)} {ex.GetType().Name} {ex.Message}");
            }
        }
        foreach (var pair in counts) log($"Platform direct references {pair.Key} {pair.Value}");
        if (total!=203) throw new InvalidDataException("PLATFORM PROFILE");
        return $"Managed members {resolved}/{total}";
    }

    static string CheckPlatform(Dictionary<string,byte[]> files, Action<string> log)
    {
        var main=NativeLibrary.GetMainProgramHandle();
        int found=0, total=0;
        foreach (var name in new[]{"Steamworks.NET","Vortice.DXGI","Vortice.DirectX",Game})
        {
            using var pe=new PEReader(new MemoryStream(files[name],false));
            var md=pe.GetMetadataReader();
            var imports=new Dictionary<string,HashSet<string>>();
            foreach (var h in md.MethodDefinitions)
            {
                var method=md.GetMethodDefinition(h);
                if ((method.Attributes & MethodAttributes.PinvokeImpl)==0) continue;
                var import=method.GetImport();
                string lib=md.GetString(md.GetModuleReference(import.Module).Name);
                if (!imports.TryGetValue(lib,out var symbols)) imports.Add(lib,symbols=new HashSet<string>());
                symbols.Add(md.GetString(import.Name));
            }
            foreach (var pair in imports)
            {
                int visible=0;
                foreach (string symbol in pair.Value)
                    if (NativeLibrary.TryGetExport(main,symbol,out _)) visible++;
                log($"Process exports {name} / {pair.Key} {visible}/{pair.Value.Count} (no library loaded)");
                if (name=="Steamworks.NET") { found+=visible; total+=pair.Value.Count; }
            }
        }
        if (total!=963) throw new InvalidDataException("STEAM IMPORTS");
        return $"Steam exports {found}/{total}   Auth untested";
    }
}
