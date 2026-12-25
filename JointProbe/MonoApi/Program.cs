using System.Security.Cryptography;
using Mono.Cecil;
using STS2Mobile.Tools.Mono;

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
    Pin(output, "ef38e3d116e8af822ceab56571a6f30bbe8a7b5c8c78ed065191e43b3977877f");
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
