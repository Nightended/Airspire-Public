using Godot;
using System;
using System.Threading;

// Observe candidate paths only. Never claim a resource, touch its cache or
// request another load from this callback (which can run on a loader thread).
public partial class ResourceTrace : ResourceFormatLoader
{
    internal BootLogger Log;
    internal Func<long> Footprint;
    internal int Requests;
    internal string Last = "-";
    internal volatile bool Menu;
    private int _menuRequests;

    internal static string Caller()
    {
        // Only a synchronous game caller is meaningful. Do not log source
        // paths, arguments, exceptions or a full stack on an engine thread.
        try
        {
            foreach (var frame in new System.Diagnostics.StackTrace(false).GetFrames())
            {
                var method = frame.GetMethod();
                var owner = method?.DeclaringType;
                if (owner?.FullName?.StartsWith("MegaCrit.Sts2.",StringComparison.Ordinal) == true)
                    return owner.Name + "." + method.Name;
            }
        }
        catch (Exception) { }
        return "unknown";
    }

    public override bool _RecognizePath(string path, StringName type)
    {
        if (!path.StartsWith("res://",StringComparison.Ordinal) || path.Length > 320 ||
            path.Contains("..") || path.Contains('\n') || path.Contains('\r')) return false;
        int n = Interlocked.Increment(ref Requests);
        Volatile.Write(ref Last,path);
        int after = Menu ? Interlocked.Increment(ref _menuRequests) : 0;
        if (path == ParticlePlan.Rocks || n <= 24 || (n <= 8192 && n % 128 == 0) || (after > 0 && after <= 128))
        {
            string caller = after > 0 && after <= 12 ? Caller() : "unsampled";
            Log.Write($"RESOURCE request={n} bytes={Footprint()} caller={caller} path={path}");
        }
        return false;
    }
}
