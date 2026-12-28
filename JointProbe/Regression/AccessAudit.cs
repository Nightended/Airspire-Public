using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

// Optional local check. Load only the trusted desktop probe host. The game
// and the portable mod are metadata inputs. Only the verifier reads the log.
internal static class AccessAudit
{
    internal static void Run(string host, string game, string module, string code, string build, int expected)
    {
        var bytes = File.ReadAllBytes(game);
        using var original = new PEReader(new MemoryStream(bytes, false));
        var before = original.GetMetadataReader();
        string prefix = $"DLL MOD protected reference module={before.GetGuid(before.GetModuleDefinition().Mvid)} token=";
        bool active = false;
        var tokens = new HashSet<int>();
        foreach (string line in File.ReadLines(code))
        {
            if (line.Contains(" | Build ") && line.Contains(" mode="))
                active = line.Contains(" | Build " + build + " | ");
            if (active && line.StartsWith(prefix, StringComparison.Ordinal))
                tokens.Add(Convert.ToInt32(line[prefix.Length..], 16));
        }
        if (expected <= 0 || tokens.Count != expected)
            throw new InvalidDataException($"Expected {expected} distinct references, found {tokens.Count}.");

        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var launch = Assembly.LoadFrom(Path.GetFullPath(host)).GetType("DllModLaunch", true)!;
        var patch = launch.GetMethod("PatchGame", flags)!;
        var record = patch.GetParameters()[4].ParameterType.GetElementType()!;
        var modules = Array.CreateInstance(record, 1);
        var image = File.ReadAllBytes(module);
        modules.SetValue(Activator.CreateInstance(record, new object?[] {
            "OfflineFixture", Array.Empty<byte>(), image, Array.Empty<byte>(), Array.Empty<string>(),
            null, "auto", null, null }), 0);
        byte[] adapted = (byte[])bytes.Clone();
        patch.Invoke(null, new object?[] { adapted, false, false, true, modules, (Action<string>)Console.WriteLine, null, null });
        using var result = new PEReader(new MemoryStream(adapted, false));
        var after = result.GetMetadataReader();
        foreach (int token in tokens.Order())
        {
            var h = MetadataTokens.EntityHandle(token);
            int Attributes(MetadataReader md) => h.Kind switch {
                HandleKind.FieldDefinition => (int)md.GetFieldDefinition((FieldDefinitionHandle)h).Attributes,
                HandleKind.MethodDefinition => (int)md.GetMethodDefinition((MethodDefinitionHandle)h).Attributes,
                _ => throw new InvalidDataException($"Unexpected token {token:X8}")
            };
            int old = Attributes(before);
            if ((old & 7) != (int)MethodAttributes.Family ||
                Attributes(after) != ((old & ~7) | (int)MethodAttributes.FamORAssem))
                throw new InvalidDataException($"Access mismatch {token:X8}");
        }
        Console.WriteLine($"PASS build={build} protected references={tokens.Count}/{expected}");
    }
}
