using System.Security.Cryptography;
using STS2Mobile.Tools.Mono;

static void Pin(string path, string sha)
{
    if (Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant() != sha)
        throw new InvalidDataException("Unexpected GodotSharp image " + path);
}
var source = Path.Combine(args[0], "AirspireBindings.bin");
var stripped = Path.Combine(args[0], "stripped.dll");
var output = Path.Combine(args[0], "GodotSharp.dll");
Pin(source, "0e4897ecdfb31456a97c7d8028dfb8d7dbdc632e2f73fc9b438d7b266a139289");
Console.WriteLine(GodotSharpRewrites.StripFunctionPointerModifiers(source, stripped));
Console.WriteLine(GodotSharpRewrites.RewriteCallables(stripped, output));
Console.WriteLine(GodotSharpRewrites.Verify(output));
Pin(output, "763ebdbaf2f51a32326d13b3f01117c583928036dafe371a4feb5540d9070728");
