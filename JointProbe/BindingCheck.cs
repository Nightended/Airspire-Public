using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;

internal static partial class PinnedLoader
{
    private static Assembly? api;
    private static readonly string[] Steps = {
        "PAIR", "Immutable", "ComponentModel", "Console", "Data", "Process", "DriveInfo",
        "Http", "IP", "Numerics", "Encoder", "Json", "Regex", "GodotSharp", "SCENE"
    };

    internal static string CheckBindings(byte[] pair, int input, string sdkFile, Func<int,int> move,
        Action<string> trace, out int verified, Action<string>? report = null)
    {
        verified = 0;
        string textStatus = "SKIP", typeStatus = "SKIP";
        Action<string> log = line => {
            if (line.StartsWith("TEXT ", StringComparison.Ordinal)) textStatus = line == "TEXT OK" ? "OK" : "FAIL";
            if (line.StartsWith("TYPE ", StringComparison.Ordinal)) typeStatus = line == "TYPE OK" ? "OK" : "FAIL";
            report?.Invoke(line);
        };
        lock (Gate)
        {
            string baseline = CheckPair(pair, input, out int original);
            if (original == 0 || entry == null) return baseline;
            int step = 0, calls = 0, readback = 0;
            string phase = "ENTRY";
            try
            {
                var scope = AssemblyLoadContext.GetLoadContext(entry) ?? throw new InvalidOperationException();
                Assembly? Resolve(AssemblyLoadContext _, AssemblyName requested)
                {
                    if (requested.Name != "GodotSharp" || requested.Version != new Version(4, 5, 1, 0))
                        return null;
                    if (api == null)
                    {
                        byte[] bytes = File.ReadAllBytes(sdkFile);
                        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(Lab.ApiHash)))
                            throw new InvalidDataException("SDK hash");
                        var loaded = Assembly.Load(bytes);
                        if (loaded.FullName != requested.FullName) throw new FileLoadException();
                        api = loaded;
                    }
                    return api.FullName == requested.FullName ? api : null;
                }
                scope.Resolving += Resolve;
                try
                {
                    var method = entry.GetType(EntryName + ".Bindings", true)!.GetMethod("Run",
                        new[] { typeof(int), typeof(Action<int>), typeof(Func<int,int>), typeof(Action<string>) })
                        ?? throw new MissingMethodException();
                    Action<int> progress = i => {
                        if (i != step + 1 || i >= Steps.Length) throw new InvalidOperationException();
                        phase = Steps[step = i];
                        trace(phase);
                        log($"STAGE {step} {phase}");
                    };
                    Func<int,int> apply = x => {
                        if (step != 14 || ++calls != 1 || x != (input == 8 ? 32 : 96))
                            throw new InvalidOperationException();
                        return readback = move(x);
                    };
                    object? result = method.Invoke(null, new object[] { input, progress, apply, log });
                    if (api == null || step != 14 || calls != 1 || result is not int x || x != readback || x != (input == 8 ? 32 : 96))
                        throw new InvalidOperationException();
                    verified = x;
                    return baseline + "\nBCL 12/12   GodotSharp 4.5.1 OK   X=" + x +
                        $"\nTEXT {textStatus}   TYPE {typeStatus}";
                }
                finally { scope.Resolving -= Resolve; }
            }
            catch (Exception ex)
            {
                // Preserve the reflection wrapper, every inner exception and all runtime frames.
                log(ex.ToString());
                if (step == 12 && ex is TargetInvocationException { InnerException: AggregateException errors }
                    && errors.InnerExceptions.Count > 0
                    && errors.InnerExceptions[0].Data["BCL.Index"] is int index && index is >= 1 and <= 12)
                {
                    var first = errors.InnerExceptions[0];
                    var root = first.GetBaseException();
                    return baseline + $"\nBCL {12 - errors.InnerExceptions.Count}/12   FAIL {Steps[index]}" +
                        $"\n{root.GetType().Name} 0x{root.HResult:X8}\nSee Airspire-BCL.txt";
                }
                var cause = ex.GetBaseException();
                return baseline + $"\nBCL {Math.Clamp(step - 1, 0, 12)}/12   FAIL {phase}\n" +
                    $"{cause.GetType().Name} 0x{cause.HResult:X8} " + DiagnosticIdentity(cause);
            }
        }
    }
}
