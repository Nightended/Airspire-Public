using System;
using System.IO;
using System.Runtime.InteropServices;
using Godot.Bridge;
using Godot.NativeInterop;

internal static class MonoEntry
{
    internal static bool Ready { get; private set; }
    static Action<string> trace = Console.WriteLine;
    static IntPtr relay;

    internal static unsafe void Install(string folder, Action<string> log)
    {
        trace = log;
        trace("MONO loading relay");
        relay = NativeLibrary.Load(Path.Combine(folder,
            "Frameworks/AirspireManagedProbe.framework/AirspireManagedProbe"));
        var install = (delegate* unmanaged<IntPtr, int>)NativeLibrary.GetExport(relay, "airspire_install_mono");
        delegate* unmanaged<IntPtr,IntPtr,IntPtr,int,byte> init = &Initialize;
        if (install((IntPtr)init) != 1) throw new InvalidOperationException("Duplicate runtime");
        trace("MONO relay installed");
    }

    // The exported game's four-argument Godot 4.5.1 ABI (not the editor ABI).
    [UnmanagedCallersOnly]
    private static byte Initialize(IntPtr handle, IntPtr managed, IntPtr native, int bytes)
    {
        try
        {
            trace($"MONO native callbacks bytes={bytes}");
            var api = typeof(Godot.Node).Assembly;
            NativeLibrary.SetDllImportResolver(api, new GodotDllImportResolver(handle).OnResolveDllImport);
            NativeFuncs.Initialize(native, bytes);
            trace("MONO create managed callbacks");
            ManagedCallbacks.Create(managed);
            trace("MONO register host");
            ScriptManagerBridge.LookupScriptsInAssembly(typeof(ManagedProbe).Assembly);
            Ready = true;
            trace("MONO initialized " + api.FullName);
            return 1;
        }
        catch (Exception ex) { trace("MONO initialization failed " + ex); return 0; }
    }
}
