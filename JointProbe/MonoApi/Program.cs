using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;
using STS2Mobile.Tools.Mono;

if (args is ["--weave-startup", var original, var prepared, .. var references])
{
    try { WeaveStartup(original, prepared, references); }
    catch (Exception ex) { Console.Error.WriteLine(ex.Message); Environment.ExitCode = 1; }
    return;
}

if (args is ["--harmony-update", var harmony, var rewritten])
{
    HarmonyRewrite.Write(harmony, rewritten);
    return;
}

if (args is ["--quickrestart-anycpu", var input, var destination])
{
    PrepareQuickRestart(input, destination);
    return;
}

static void Pin(string path, string sha)
{
    if (Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant() != sha)
        throw new InvalidDataException("Unexpected GodotSharp image " + path);
}
var source = Path.Combine(args[0], "AirspireBindings.bin");
var stripped = Path.Combine(args[0], "stripped.dll");
var output = Path.Combine(args[0], "GodotSharp.dll");
bool modLab = Environment.GetEnvironmentVariable("AIRSPIRE_DEVICE_FAMILY") == "modlab";
var callables = modLab ? Path.Combine(args[0], "callables.dll") : output;
Pin(source, "0e4897ecdfb31456a97c7d8028dfb8d7dbdc632e2f73fc9b438d7b266a139289");
Console.WriteLine(GodotSharpRewrites.StripFunctionPointerModifiers(source, stripped));
Console.WriteLine(GodotSharpRewrites.RewriteCallables(stripped, callables));
Pin(callables, "763ebdbaf2f51a32326d13b3f01117c583928036dafe371a4feb5540d9070728");
if (modLab)
{
    GodotSharpRewrites.AddScenePostfix(callables, output);
    Pin(output, "01c69b3ff6eeeef33cebec3f2762d6292049334cf9e226fb352bc084a1e4cb87");
}
Console.WriteLine(GodotSharpRewrites.Verify(output));

// Only the unsigned managed DLL from the author's GitHub v1.2.1 release.
// The local output is a candidate for a later runtime test.
static void PrepareQuickRestart(string input, string destination)
{
    const string expected = "2117BD23634934D5C6DBF57301148BCB6C8E20BA0340F7A8C4CBB9D9567BB515";
    using var source = File.OpenRead(input);
    if (source.Length != 14336 || Convert.ToHexString(SHA256.HashData(source)) != expected)
        throw new InvalidDataException("Expected the original QuickRestart.dll from release v1.2.1.");
    source.Position = 0;
    using var module = ModuleDefinition.ReadModule(source);
    if (module.Kind != ModuleKind.Dll || module.Assembly.Name.Name != "QuickRestart" ||
        module.Assembly.Name.HasPublicKey || module.Attributes != ModuleAttributes.ILOnly ||
        module.Architecture != TargetArchitecture.AMD64)
        throw new InvalidDataException("Unexpected QuickRestart assembly identity or architecture.");
    module.Architecture = TargetArchitecture.I386; // ILOnly without Required32Bit is AnyCPU.
    using var packed = new MemoryStream();
    module.Write(packed);
    packed.Position = 0;
    using (var result = ModuleDefinition.ReadModule(packed))
        if (result.Architecture != TargetArchitecture.I386 || result.Attributes != ModuleAttributes.ILOnly ||
            result.Assembly.Name.FullName != module.Assembly.Name.FullName || result.Mvid != module.Mvid)
            throw new InvalidDataException("Unexpected output assembly.");
    packed.Position = 0;
    using var outputFile = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
    packed.CopyTo(outputFile);
    Console.WriteLine("Prepared QuickRestart.dll as AnyCPU; runtime execution remains unverified.");
}

// Offline prototype. Never load the input into the tool. Insert paired
// notifications, not a replacement for the framework's target selection.
static void WeaveStartup(string input, string output, string[] references)
{
    using var resolver = new DefaultAssemblyResolver();
    resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(input))!);
    foreach (string folder in references) resolver.AddSearchDirectory(folder);
    using var module = ModuleDefinition.ReadModule(input, new ReaderParameters { AssemblyResolver = resolver });
    bool fixture = module.Assembly.Name.Name == "AirspireHarmonyFixture";
    if (!fixture)
        Pin(input, "24fe43ecb7abf84a9cdab7292e5db064531c68da7daeddc7aca8c3e91bd68da8");
    if (module.Assembly.Name.HasPublicKey || module.GetType("Airspire.StartupHooks") != null)
        throw new InvalidDataException("Unsupported or already woven image.");
    var types = module.TypeSystem;
    var hooks = new TypeDefinition("Airspire", "StartupHooks",
        TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed, types.Object);
    module.Types.Add(hooks);
    var action = new TypeReference("System", "Action`2", module, types.CoreLibrary);
    action.GenericParameters.Add(new GenericParameter(action));
    action.GenericParameters.Add(new GenericParameter(action));
    var signal = new FieldDefinition("Signal", FieldAttributes.Public | FieldAttributes.Static,
        action.MakeGenericInstanceType(types.String, types.Boolean));
    hooks.Fields.Add(signal);
    var invoke = new MethodReference("Invoke", types.Void, signal.FieldType) { HasThis = true };
    foreach (var arg in action.GenericParameters) invoke.Parameters.Add(new ParameterDefinition(arg));
    void Wrap(MethodDefinition method, string? label)
    {
        var body = method.Body;
        if (body.ExceptionHandlers.Any(e => e.HandlerEnd == null || e.TryEnd == null) ||
            body.Instructions.Any(i => i.OpCode == OpCodes.Tail))
            throw new InvalidDataException(method.FullName);
        body.SimplifyMacros();
        var il = body.GetILProcessor();
        var start = body.Instructions.First();
        var done = il.Create(OpCodes.Nop);
        VariableDefinition? result = null;
        if (method.ReturnType.MetadataType != MetadataType.Void)
        {
            result = new VariableDefinition(method.ReturnType);
            body.Variables.Add(result);
        }
        foreach (var ret in body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToArray())
        {
            ret.OpCode = result == null ? OpCodes.Nop : OpCodes.Stloc;
            ret.Operand = result;
            il.InsertAfter(ret, il.Create(OpCodes.Leave, done));
        }
        Instruction Name() => label == null ? il.Create(OpCodes.Ldarg_0) : il.Create(OpCodes.Ldstr, label);
        foreach (var i in new[] { il.Create(OpCodes.Ldsfld, signal), Name(), il.Create(OpCodes.Ldc_I4_1),
            il.Create(OpCodes.Callvirt, invoke) }) il.InsertBefore(start, i);
        var end = il.Create(OpCodes.Ldsfld, signal);
        il.Append(end);
        il.Append(Name());
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, invoke);
        il.Emit(OpCodes.Endfinally);
        il.Append(done);
        if (result != null) il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Ret);
        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally) {
            TryStart = start, TryEnd = end, HandlerStart = end, HandlerEnd = done
        });
        body.OptimizeMacros();
    }
    if (fixture)
    {
        Wrap(module.GetType("DirectLoop").Methods.Single(m => m.Name == "Run"), "direct");
        // Differential experiment only. A static patch has no Harmony owner
        // or unpatch history, so never apply this path to game binaries.
        var scope = module.GetType("Scope");
        var prefix = scope.Methods.Single(m => m.Name == "Prefix");
        // Straight-line success path only. Exception semantics stay dynamic.
        var onSuccess = scope.Methods.Single(m => m.Name == "Finalizer");
        var targets = module.GetType("StaticTargets").Methods.Where(m => m.Name.StartsWith("M")).ToArray();
        if (targets.Length == 0) throw new InvalidDataException("Missing static controls");
        foreach (var target in targets)
        {
            var body = target.Body;
            if (!target.IsStatic || target.Parameters.Count != 1 ||
                target.Parameters[0].ParameterType.MetadataType != MetadataType.Int32 ||
                target.ReturnType.MetadataType != MetadataType.Int32 || body.HasExceptionHandlers ||
                body.Instructions.Any(i => i.OpCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch) ||
                body.Instructions.Count(i => i.OpCode == OpCodes.Ret) != 1)
                throw new InvalidDataException(target.FullName);
            var il = body.GetILProcessor();
            var first = body.Instructions.First();
            var ret = body.Instructions.Single(i => i.OpCode == OpCodes.Ret);
            var result = new VariableDefinition(types.Int32);
            body.Variables.Add(result);
            il.InsertBefore(first, il.Create(OpCodes.Ldarga, target.Parameters[0]));
            il.InsertBefore(first, il.Create(OpCodes.Call, prefix));
            il.InsertBefore(ret, il.Create(OpCodes.Stloc, result));
            il.InsertBefore(ret, il.Create(OpCodes.Ldloca, result));
            il.InsertBefore(ret, il.Create(OpCodes.Call, onSuccess));
            il.InsertBefore(ret, il.Create(OpCodes.Ldloc, result));
        }
    }
    else
    {
        AdaptRegistration(module);
        var patcher = module.GetType("STS2RitsuLib.Patching.Core.ModPatcher");
        foreach (var name in new[] { "ApplyStaticPatchGroups", "ApplyDynamicPatchGroups" })
            Wrap(patcher.Methods.Single(m => m.Name == name), "direct");
        var audit = module.GetType("STS2RitsuLib.Diagnostics.RitsuLibStartupAudit");
        foreach (var m in audit.Methods.Where(m => m.Name == "Measure" && m.IsStatic &&
            m.Parameters.Count == 2 && m.Parameters[0].ParameterType.MetadataType == MetadataType.String))
            Wrap(m, null);
        // The host owns the patched 0Harmony image. Skip only optional
        // attempts to patch the bridge itself, never the gameplay patches.
        foreach (string name in new[] { "HarmonyRuntimeCompat", "HarmonyPatchAllTypeLoadGuard",
            "HarmonyGenericPatchCompat", "HarmonyInitSetterCompat" })
        {
            var owner = module.GetType("STS2RitsuLib.Patching.Compat." + name);
            var m = owner.Methods.Single(m => m.Name == (name is "HarmonyGenericPatchCompat" or
                "HarmonyInitSetterCompat" ? "EnsureInstalled" : "Install"));
            if (!m.IsStatic || m.ReturnType.MetadataType != MetadataType.Void) throw new InvalidDataException(name);
            m.Body = new MethodBody(m);
            m.Body.GetILProcessor().Emit(OpCodes.Ret);
        }
    }
    using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
    module.Write(file, new WriterParameters { Timestamp = 0 });
}


// v0.6.27 RitsuLibFramework.PatcherSetup and ModPatcherExtensions are
// the contract. Only rewrite the pinned copy, never an extension mod.
static void AdaptRegistration(ModuleDefinition module)
{
    var framework = module.GetType("STS2RitsuLib.RitsuLibFramework");
    var ext = module.GetType("STS2RitsuLib.Patching.Core.ModPatcherExtensions");
    var helper = ext.Methods.Single(m => m.Name == "RegisterPatch");
    var template = helper.Body.Instructions;
    if (template.Count != 7 || template[0].Operand is not GenericInstanceMethod create ||
        create.Name != "CreatePatchInfos" || template[4].Operand is not MethodReference convert ||
        convert.Name != "op_Implicit" || template[5].Operand is not MethodReference register ||
        register.Name != "RegisterPatches")
        throw new InvalidDataException("Unknown registration contract");

    var platform = new HashSet<string> {
        "RitsuSteamInputManifestInstallPatch", "RitsuSteamInputBackendProcessPatch",
        "SteamWorkshopRuntimeInstallCallbackPatch", "GodotExceptionDiagnosticsPatch",
        "EmptyModelHookDispatchPatch", "EmptyModelHookDetourPatch"
    };
    int optional = 0, inlined = 0;
    foreach (var method in framework.Methods.Where(m => m.Name.StartsWith("Register", StringComparison.Ordinal)
        && m.Name.EndsWith("Patches", StringComparison.Ordinal) && m.HasBody))
    {
        method.Body.SimplifyMacros();
        var il = method.Body.GetILProcessor();
        foreach (var site in method.Body.Instructions.ToArray())
        {
            if (site.OpCode != OpCodes.Call || site.Operand is not GenericInstanceMethod call ||
                call.DeclaringType != ext || call.Name is not ("RegisterPatch" or "RegisterOptionalPatch")) continue;
            var type = call.GenericArguments.Single();
            // The index producers, consumers and invalidators form one unit.
            // Retain vanilla iteration instead of publishing a partial index.
            bool performance = method.Name == "RegisterPerformancePatches";
            if (performance || platform.Remove(type.Name))
            {
                var critical = type.Resolve().Methods.Single(m => m.Name == "get_IsCritical");
                if (critical.Body.Instructions.Count != 2 || critical.Body.Instructions[0].OpCode != OpCodes.Ldc_I4_0 ||
                    critical.Body.Instructions[1].OpCode != OpCodes.Ret || call.Parameters.Count != 1)
                    throw new InvalidDataException("Cannot exclude " + type.FullName);
                site.OpCode = OpCodes.Pop;
                site.Operand = null;
                if (call.ReturnType.MetadataType == MetadataType.Boolean)
                    il.InsertAfter(site, il.Create(OpCodes.Ldc_I4_0));
                else if (call.ReturnType.MetadataType != MetadataType.Void) throw new InvalidDataException(type.FullName);
                optional++;
                continue;
            }
            if (call.ElementMethod != helper) continue;
            // Stack already holds the patcher. Keep CreatePatchInfos, the
            // span conversion and RegisterPatches in the original order.
            var make = new GenericInstanceMethod(create.ElementMethod);
            make.GenericArguments.Add(type);
            site.Operand = make;
            var span = il.Create(OpCodes.Call, convert);
            il.InsertAfter(site, span);
            il.InsertAfter(span, il.Create(OpCodes.Callvirt, register));
            inlined++;
        }
        method.Body.OptimizeMacros();
    }
    if (platform.Count != 0 || optional != 48 || inlined != 655)
        throw new InvalidDataException($"Registration mismatch optional={optional} inline={inlined}");
    Console.WriteLine($"Airspire registration inline={inlined} optional={optional}");
}
