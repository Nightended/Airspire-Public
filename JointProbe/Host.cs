using System;
using System.IO;
using System.Runtime.InteropServices;
using Foundation;

internal static class Host
{
    // Enter Godot's original iOS main on the process main thread. Only Godot starts UIKit.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Start();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Move(int x);
    private static Move? move;
    internal static bool ModLabEnabled { get; private set; }

    private static readonly NSString Topic = new("Airspire.Probe.Request");
    private static readonly NSString KeyInput = new("input"), KeyMode = new("mode"),
        KeyText = new("text"), KeyValue = new("value");

    private static string Folder(NSSearchPathDirectory kind) =>
        NSFileManager.DefaultManager.GetUrls(kind, NSSearchPathDomain.User)[0].Path ?? throw new IOException();

    private static void Trace(string stage)
    {
        try
        {
            var path = Path.Combine(Folder(NSSearchPathDirectory.DocumentDirectory), "Airspire-stage.txt");
            File.AppendAllText(path, DateTime.UtcNow.ToString("O") + " " + Lab.Label + "\n" + stage + "\n");
        }
        catch (Exception) { /* Diagnostics must never prevent app startup. */ }
    }

    // The pinned external entry is invisible to ILLink. Keep its OS predicate
    // even when platform optimizations remove all direct calls from the host.
    [System.Diagnostics.CodeAnalysis.DynamicDependency("IsWindows()", typeof(OperatingSystem))]
    public static int Main()
    {
        using var pool = new NSAutoreleasePool();
        Trace("Mono ready / loading Godot");
        string folder = NSBundle.MainBundle.BundlePath;
        // Local repacks may carry a complete, read-only runtime. Never mirror
        // it into Documents or let an older external copy shadow this build.
        string runtime = Path.Combine(folder, "AirspireRuntime");
        Environment.SetEnvironmentVariable("AIRSPIRE_RUNTIME", Directory.Exists(runtime) ? runtime : null);
        try { MonoEntry.Install(folder, Trace); }
        catch (Exception ex) { Trace("MONO install failed " + ex); return 1; }
        var engine = NativeLibrary.Load(Path.Combine(folder, "Frameworks/AirspireEngine.framework/AirspireEngine"));
        var start = Marshal.GetDelegateForFunctionPointer<Start>(NativeLibrary.GetExport(engine, "airspire_start"));
        move = Marshal.GetDelegateForFunctionPointer<Move>(NativeLibrary.GetExport(engine, "airspire_move"));
        int modLab = Marshal.GetDelegateForFunctionPointer<Start>(NativeLibrary.GetExport(engine, "airspire_mod_lab"))();
        ModLabEnabled = modLab == 1;
        using var observer = NSNotificationCenter.DefaultCenter.AddObserver(Topic, Respond);
        Trace($"Bridge ready / Mod Lab status={modLab} / starting Godot");
        int code = start();
        GC.KeepAlive(observer);
        return code;
    }

    // A concrete reference in addition to the descriptor. Keep it out of startup.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int HostSize() => System.Runtime.CompilerServices.Unsafe.SizeOf<int>();

    // Keep TypeRefs through the facade as well as the underlying CoreLib definitions.
    // The dynamically loaded serializer resolves these via System.Runtime.
    private static void CheckRuntimeFacade(Action<string> log)
    {
        Type[] required = {
            typeof(System.Runtime.CompilerServices.RequiredMemberAttribute),
            typeof(System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute),
            typeof(System.Runtime.CompilerServices.ModuleInitializerAttribute),
            typeof(System.Threading.Lock)
        };
        foreach (var expected in required)
            if (Type.GetType(expected.FullName + ", System.Runtime",true) != expected)
                throw new TypeLoadException(expected.FullName);
        log("RUNTIME forwards 4/4");
    }

    private static string InspectCode(int mode)
    {
        string docs = Folder(NSSearchPathDirectory.DocumentDirectory);
        string app = NSBundle.MainBundle.BundlePath;
        bool failed = false;
        void Log(string line)
        {
            if (failed) return;
            try { File.AppendAllText(Path.Combine(docs, "Airspire-Code.txt"), line+"\n"); }
            catch (Exception) { failed = true; }
        }
        Log($"\n{DateTime.UtcNow:O} {Lab.Label} mode={mode}");
        string result;
        try
        {
            string sdk = Path.Combine(app,"AirspireBindings.bin");
            if (mode == 10) CheckRuntimeFacade(Log);
            if (mode == 11)
            {
#if AIRSPIRE_HARMONY_PROOF
                result = CodeProbe.ProbeHarmony(docs, Log);
#else
                result = "HARMONY PROOF REQUIRES MOD LAB";
#endif
            }
            else result = mode == 10 ? CodeProbe.FirstBoot(docs,sdk,Log) :
                mode == 9 ? CodeProbe.Unified(docs,sdk,Log) : CodeProbe.Run(docs,sdk,app,mode,Log);
        }
        catch (Exception ex)
        {
            Log(ex.ToString());
            var cause = ex.GetBaseException();
            result = cause is InvalidDataException ? cause.Message : cause.GetType().Name+"   See Airspire-Code.txt";
        }
        Log(result);
        return result + (failed ? "\nLOG FAILED" : "");
    }

    private static void Respond(NSNotification note)
    {
        if (note.Object is not NSMutableDictionary request) return;
        string message;
        int result = 0;
        try
        {
            int input = ((NSNumber)request[KeyInput]).Int32Value;
            int mode = ((NSNumber)request[KeyMode]).Int32Value;
            if (mode >= 2 && mode <= 11 && input == 8)
            {
                Trace("Code check "+mode);
                request[KeyText] = new NSString(InspectCode(mode));
                request[KeyValue] = NSNumber.FromInt32(1);
                return;
            }
            Trace($"Sample {input} / " + (mode == 1 ? "DLL" : "PCK"));
            string documents = Folder(NSSearchPathDirectory.DocumentDirectory);
            byte[] bytes = Sample.Read(documents, input, mode == 1);
            if (mode == 1)
            {
                string sdk = Path.Combine(NSBundle.MainBundle.BundlePath, "AirspireBindings.bin");
                bool failed = false;
                void Report(string text)
                {
                    if (failed) return;
                    try { File.AppendAllText(Path.Combine(documents, "Airspire-BCL.txt"), text + "\n"); }
                    catch (Exception) { failed = true; }
                }
                Report($"\n{DateTime.UtcNow:O} | {Lab.Label} | input={input}");
                try { Report($"HOST Unsafe.SizeOf<int>() = {HostSize()}"); }
                catch (Exception ex) { Report("HOST SizeOf " + ex); }
                string guards;
                try { Sample.CheckGuards(documents, input); guards = "GUARD 4/4"; }
                catch (Exception ex) { Report("GUARD " + ex); guards = "GUARD FAIL"; }
                message = PinnedLoader.CheckBindings(bytes, input, sdk, x => move!(x), Trace, out result, Report);
                message += "   " + guards;
                Report(message);
                if (failed) message = message.Replace("See Airspire-BCL.txt", "") + "\nLOG WRITE FAILED";
            }
            else
            {
                // Use a private, content-specific path. Never replace a file already mounted in Godot.
                string cache = Path.Combine(Folder(NSSearchPathDirectory.CachesDirectory), "Airspire", Lab.Hash);
                Directory.CreateDirectory(cache);
                string path = Path.Combine(cache, input == 8 ? "A.pck" : "B.pck");
                if (!File.Exists(path))
                {
                    string temporary = path + "." + Guid.NewGuid().ToString("N");
                    File.WriteAllBytes(temporary, bytes);
                    File.Move(temporary, path);
                }
                if (new FileInfo(path).Length != bytes.Length || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                    throw new InvalidDataException("CACHE");
                message = path;
                result = 1;
            }
        }
        catch (FileNotFoundException) { message = "COPY AirspireLab.zip TO THE APP FOLDER IN FILES"; }
        catch (InvalidDataException ex) { message = "REJECTED: " + ex.Message; }
        catch (Exception ex) { message = $"{ex.GetType().Name} 0x{ex.HResult:X8}"; }
        request[KeyText] = new NSString(message);
        request[KeyValue] = NSNumber.FromInt32(result);
    }
}
