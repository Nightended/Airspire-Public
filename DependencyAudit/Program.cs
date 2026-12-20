using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;

// Metadata only. Never resolve an assembly by loading it or by following a path in the input.
using System.Reflection.Emit;
using System.Reflection.Metadata.Ecma335;

bool sites = args.Length == 2 && args[1] == "--sites";
bool routes = args.Length == 2 && args[1] == "--routes";
if (args.Length != 1 && !sites && !routes) return 2;
var graph = new Dictionary<MethodDefinitionHandle,List<MethodDefinitionHandle>>();
var rows = new List<Site>();
var opcodes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
    .Select(f => (OpCode)f.GetValue(null)!).ToDictionary(o => unchecked((ushort)o.Value), o => o.OperandType);
try
{
    var directory = new DirectoryInfo(args[0]);
    if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
    var files = directory.EnumerateFiles("*.dll").Take(513).ToArray();
    if (files.Length > 512) throw new InvalidDataException();
    var modules = new SortedDictionary<string, ModuleInfo>(StringComparer.OrdinalIgnoreCase);
    foreach (var file in files)
    {
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length is < 1 or > 268435456)
            throw new InvalidDataException();
        using var stream = file.OpenRead();
        using var pe = new PEReader(stream);
        if (!pe.HasMetadata) continue;
        var reader = pe.GetMetadataReader();
        if (!reader.IsAssembly) continue;
        var def = reader.GetAssemblyDefinition();
        string name = reader.GetString(def.Name);
        if (routes)
        {
            if (name != "sts2") continue;
            Scan(pe,reader,name);
            ReportRoutes(reader);
            return 0;
        }
        if (sites)
        {
            if (name is "sts2" or "0Harmony" or "Sentry" or "Sentry.Godot" or "SmartFormat.ZString" or "Vortice.Mathematics")
                Scan(pe, reader, name);
            continue;
        }
        var refs = reader.AssemblyReferences.Select(h => reader.GetAssemblyReference(h))
            .GroupBy(r => reader.GetString(r.Name), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Version.ToString()).Distinct().Order().ToArray());
        var imports = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var handle in reader.MethodDefinitions)
        {
            var method = reader.GetMethodDefinition(handle);
            if ((method.Attributes & MethodAttributes.PinvokeImpl) == 0) continue;
            var module = reader.GetModuleReference(method.GetImport().Module);
            string library = reader.GetString(module.Name);
            imports[library] = imports.GetValueOrDefault(library) + 1;
        }
        var types = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var h in reader.TypeReferences)
        {
            var scope = reader.GetTypeReference(h).ResolutionScope;
            if (scope.Kind != HandleKind.AssemblyReference || scope.IsNil) continue;
            var owner = reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name);
            types[owner] = types.GetValueOrDefault(owner) + 1;
        }
        modules.Add(name, new ModuleInfo(def.Version.ToString(), refs, imports, types));
    }
    if (routes) return 2;
    if (sites)
    {
        Console.WriteLine(JsonSerializer.Serialize(rows));
        return 0;
    }
    if (modules.Count == 0) throw new InvalidDataException();
    Console.WriteLine(JsonSerializer.Serialize(modules));
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine("Metadata scan stopped: " + e.GetType().Name);
    return 1;
}

// Only direct IL operands. This does not infer startup reachability or execute target code.
void Scan(PEReader pe, MetadataReader r, string source)
{
    foreach (var h in r.MethodDefinitions)
    {
        var method = r.GetMethodDefinition(h);
        if (method.RelativeVirtualAddress == 0 || (method.ImplAttributes & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.IL) continue;
        var body = pe.GetMethodBody(method.RelativeVirtualAddress).GetILReader();
        while (body.RemainingBytes > 0)
        {
            int offset = body.Offset;
            ushort op = body.ReadByte();
            if (op == 0xfe) op = (ushort)(0xfe00 | body.ReadByte());
            var kind = opcodes[op];
            if (kind is not (OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineTok))
            {
                int size = kind switch {
                    OperandType.InlineNone => 0,
                    OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                    OperandType.InlineVar => 2,
                    OperandType.InlineI8 or OperandType.InlineR => 8,
                    OperandType.InlineSwitch => checked(4 * (int)body.ReadUInt32()),
                    _ => 4
                };
                body.Offset = checked(body.Offset + size);
                continue;
            }
            var token = MetadataTokens.EntityHandle(body.ReadInt32());
            if (token.Kind == HandleKind.MethodSpecification)
                token = r.GetMethodSpecification((MethodSpecificationHandle)token).Method;
            if (routes)
            {
                // call, callvirt, newobj. Do not count delegate creation as invocation.
                if (op is not (0x28 or 0x6f or 0x73)) continue;
                if (token.Kind == HandleKind.MethodDefinition)
                {
                    if (!graph.TryGetValue(h,out var edges)) graph[h]=edges=new();
                    edges.Add((MethodDefinitionHandle)token);
                }
            }
            if (token.Kind != HandleKind.MemberReference) continue;
            var member = r.GetMemberReference((MemberReferenceHandle)token);
            if (member.Parent.Kind != HandleKind.TypeReference) continue;
            var type = r.GetTypeReference((TypeReferenceHandle)member.Parent);
            if (type.ResolutionScope.Kind != HandleKind.AssemblyReference) continue;
            var target = r.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope);
            var owner = r.GetString(target.Name);
            if (owner is not ("System.IO.MemoryMappedFiles" or "System.Net.Ping" or "System.Reflection.Metadata"
                or "System.Runtime.CompilerServices.Unsafe" or "System.Runtime.Serialization.Primitives"
                or "System.Threading.Tasks.Parallel") && !(source == "sts2" && owner is
                ("Steamworks.NET" or "Sentry" or "Sentry.Godot" or "Vortice.DXGI" or "0Harmony"))) continue;
            var caller = r.GetTypeDefinition(method.GetDeclaringType());
            if (rows.Count >= 100000) throw new InvalidDataException();
            rows.Add(new Site(source, MetadataTokens.GetToken(h), r.GetString(caller.Namespace) + "." +
                r.GetString(caller.Name) + "::" + r.GetString(method.Name), offset, owner, target.Version.ToString(),
                r.GetString(type.Namespace) + "." + r.GetString(type.Name) + "::" + r.GetString(member.Name),
                Convert.ToHexString(r.GetBlobBytes(member.Signature))));
        }
    }
}

// Conservative candidate paths. An edge can be conditional, virtual, or the
// compiler-generated continuation of an async method. Never execute IL.
void ReportRoutes(MetadataReader md)
{
    string TypeName(TypeDefinitionHandle h)
    {
        var t=md.GetTypeDefinition(h);
        return (t.IsNested ? TypeName(t.GetDeclaringType())+"+" : md.GetString(t.Namespace)+".")+md.GetString(t.Name);
    }
    string Label(MethodDefinitionHandle h)
    {
        var m=md.GetMethodDefinition(h);
        return TypeName(m.GetDeclaringType())+"::"+md.GetString(m.Name);
    }
    var roots=new List<MethodDefinitionHandle>();
    var asyncEdges=new HashSet<(MethodDefinitionHandle,MethodDefinitionHandle)>();
    foreach (var h in md.MethodDefinitions)
    {
        var method=md.GetMethodDefinition(h);
        var type=md.GetTypeDefinition(method.GetDeclaringType());
        var name=md.GetString(method.Name);
        var owner=md.GetString(type.Name);
        if (owner is "NGame" or "NMainMenu" && name is ".ctor" or ".cctor" or "_Ready" or "_EnterTree")
            roots.Add(h);
        if (name!="MoveNext" || !type.IsNested || !owner.StartsWith('<')) continue;
        int end=owner.LastIndexOf(">d__",StringComparison.Ordinal);
        if (end<2) continue;
        // Match the state machine attribute, including overloaded methods.
        foreach (var parent in md.GetTypeDefinition(type.GetDeclaringType()).GetMethods())
        {
            var m=md.GetMethodDefinition(parent);
            if (md.GetString(m.Name)!=owner[1..end]) continue;
            foreach (var a in m.GetCustomAttributes())
            {
                var attr=md.GetCustomAttribute(a);
                if (attr.Constructor.Kind!=HandleKind.MemberReference) continue;
                var target=md.GetMemberReference((MemberReferenceHandle)attr.Constructor).Parent;
                if (target.Kind!=HandleKind.TypeReference ||
                    md.GetString(md.GetTypeReference((TypeReferenceHandle)target).Name)!="AsyncStateMachineAttribute") continue;
                var blob=md.GetBlobReader(attr.Value);
                if (blob.ReadUInt16()!=1 || blob.ReadSerializedString()?.Split(',')[0]!=TypeName(method.GetDeclaringType())) continue;
                if (!graph.TryGetValue(parent,out var edges)) graph[parent]=edges=new();
                edges.Add(h);
                asyncEdges.Add((parent,h));
            }
        }
    }
    if (roots.Count==0 || asyncEdges.Count==0) throw new InvalidDataException();
    var sitesByCaller=rows.ToLookup(x=>x.MethodToken);
    var results=new List<object>();
    foreach (var root in roots)
    {
        var queue=new Queue<MethodDefinitionHandle>();
        queue.Enqueue(root);
        var previous=new Dictionary<MethodDefinitionHandle,MethodDefinitionHandle>{{root,default}};
        var seen=new HashSet<string>();
        var paths=new List<object>();
        while (queue.TryDequeue(out var current))
        {
            foreach (var site in sitesByCaller[MetadataTokens.GetToken(current)])
            {
                if (!seen.Add(site.Target+" "+site.Member)) continue;
                var path=new List<string>();
                for (var pos=current; !pos.IsNil; pos=previous[pos])
                    path.Add((asyncEdges.Contains((previous[pos],pos)) ? "async " : "")+Label(pos));
                path.Reverse();
                paths.Add(new {site.Target,site.Member,site.MethodToken,site.Offset,path});
            }
            if (graph.TryGetValue(current,out var next))
                foreach (var edge in next)
                    if (previous.TryAdd(edge,current)) queue.Enqueue(edge);
        }
        results.Add(new {root=Label(root),reachable=previous.Count,paths});
    }
    Console.WriteLine(JsonSerializer.Serialize(new {continuations=asyncEdges.Count,results}));
}

record Site(string Source, int MethodToken, string Caller, int Offset, string Target, string Version, string Member, string SignatureBlob);
record ModuleInfo(string Version, Dictionary<string,string[]> References,
    SortedDictionary<string,int> NativeImports, SortedDictionary<string,int> TypeRefs);
