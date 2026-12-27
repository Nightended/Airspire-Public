using Godot;
using System.IO;
using System.Threading;

public partial class BootLogger : Logger
{
    private const string TestQuitMarker = "Quitting game with exit code";
    public string LogFile = "";
    private int _startupFailed, _essentials, _saveError, _testQuit, _resumePreload;
    public bool EssentialsLoaded => Volatile.Read(ref _essentials) != 0;
    public bool SaveError => Volatile.Read(ref _saveError) != 0;
    private int _turnFailure;
    public bool TakeTurnFailure() => Interlocked.Exchange(ref _turnFailure, 0) != 0;

    private void CheckTurn(string line)
    {
        if (!RoomPolicy.TurnStopped(line) || Interlocked.Exchange(ref _turnFailure, 1) != 0) return;
        bool material = line.Contains("Godot.ShaderMaterial") && line.Contains("NCard.Reload");
        Milestone("COMBAT stopped cause=" + (material ? "card-material" : "other"));
    }

    private string _failedRegistration;
    public string FailedRegistration => Volatile.Read(ref _failedRegistration);
    private void CheckRegistration(string message)
    {
        if (_startupIndexReady || FailedRegistration != null) return;
        if (ModCompatibility.FailedRegistration(message) is string id)
            Interlocked.CompareExchange(ref _failedRegistration, id, null);
    }

    private int _patchFailures;
    public bool PatchAccessFailed => Volatile.Read(ref _patchFailures) != 0;

    private void CheckPatchAccess(string detail)
    {
        if (!detail.Contains("Exception:", System.StringComparison.Ordinal) ||
            !(detail.Contains("DMD<>", System.StringComparison.Ordinal) ||
              detail.Contains("_Patch", System.StringComparison.Ordinal))) return;
        bool method = detail.Contains("MethodAccessException:", System.StringComparison.Ordinal);
        if (!method && !detail.Contains("FieldAccessException:", System.StringComparison.Ordinal)) return;
        int count = Interlocked.Increment(ref _patchFailures);
        if (count > 8) return;
        string target = detail.Contains("DeepCloneFields", System.StringComparison.Ordinal) ? "clone" :
            detail.Contains("NSubmenu.ConnectSignals", System.StringComparison.Ordinal) ? "submenu" :
            detail.Contains("NMerchantRoom", System.StringComparison.Ordinal) ? "merchant" :
            detail.Contains("RunModel", System.StringComparison.Ordinal) ? "run" : "other";
        Milestone($"PATCH access kind={(method ? "method" : "field")} target={target}");
    }

    public bool StartupFailed => Volatile.Read(ref _startupFailed) != 0;
    public bool TakeTestQuitRequest() => Interlocked.Exchange(ref _testQuit,0) != 0;
    public bool TakeResumePreloadRequest() => Interlocked.Exchange(ref _resumePreload,0) != 0;
    private int _critical, _lines, _uidFallbacks, _engineLines;
    private readonly System.Collections.Generic.Dictionary<string,int> _repeats = new();
    private string _missing, _lastScene;
    private sealed record AssetMiss(string Message,long At);
    private AssetMiss _recentAssetMiss;
    public string MissingApi => Volatile.Read(ref _missing);
    private readonly object _gate = new();

    private volatile bool _startupIndexReady, _startupLocale;
    private int _playLines;
    private int _preloadLines;
    public void Preload(string line)
    {
        if (Interlocked.Increment(ref _preloadLines)<=4096) Append(line,false,true);
    }

    public void Play(string line)
    {
        if (Interlocked.Increment(ref _playLines)<=4096) Append(line,false,true);
    }

    public void Write(string line) => Append(line,false);
    public void Milestone(string line) => Append(line,false,true);
    public void WriteQuit(string line) => Milestone(line);
    public string RecentAssetMiss()
    {
        var miss=Volatile.Read(ref _recentAssetMiss);
        return miss==null ? "lastAssetMiss=none" :
            $"lastAssetMissAgeMs={System.Environment.TickCount64-miss.At} lastAssetMiss={miss.Message}";
    }

    private void Append(string line,bool critical,bool play=false)
    {
        if (!play && (critical ? Interlocked.Increment(ref _critical)>64 : Interlocked.Increment(ref _lines)>1500)) return;
        try
        {
            lock (_gate) File.AppendAllText(LogFile, System.DateTime.UtcNow.ToString("O") + " " +
                (line.Length > 4096 ? line.Substring(0,4096) : line) + "\n");
        }
        catch (System.Exception) { }
    }

    private int _networkLines, _packetGrowth, _missCount;
    public void ReportPressure()
    {
        int packets = Interlocked.Exchange(ref _packetGrowth, 0);
        int misses = Interlocked.Exchange(ref _missCount, 0);
        if (packets != 0 || misses != 0)
            Play($"LOAD misses={misses} packetGrowth={packets}");
    }
    private bool CaptureNetwork(string message)
    {
        string kind = DiagnosticZip.NetworkEvent(message);
        if (kind == null) return false;
        if (Interlocked.Increment(ref _networkLines) <= 128) Milestone("LAN event=" + kind);
        return true;
    }

    public override void _LogMessage(string message, bool error)
    {
        if (CaptureNetwork(message) && !error && !message.Contains("[ERROR]")) return;
        if (message.Contains("Failed to save", System.StringComparison.OrdinalIgnoreCase))
            Interlocked.Exchange(ref _saveError,1);
        if (!error && message.StartsWith(TestQuitMarker,System.StringComparison.Ordinal) &&
            message.TrimEnd() == TestQuitMarker)
        {
            // Only the pinned, patched final call emits this unformatted marker.
            WriteQuit("QUIT original save and cache cleanup calls returned");
            Interlocked.Exchange(ref _testQuit,1);
            return;
        }
        if (message.Contains("Quit button pressed") || message.Contains("Quit confirmed") ||
            message.Contains("Quit cancelled") || message.Contains("NGame.Quit called"))
        {
            WriteQuit(message.TrimEnd());
            return;
        }
        if (!error && !message.Contains("[ERROR]") && message.Contains("[WARN] Warning: Packet writer is growing from "))
        {
            if (Interlocked.Increment(ref _packetGrowth) > 1) return;
        }
        if (message.Contains("Asset not cached: res://") && message.Length<512)
        {
            int misses = Interlocked.Increment(ref _missCount);
            string detail=message.Trim();
            Volatile.Write(ref _recentAssetMiss,new AssetMiss(detail,System.Environment.TickCount64));
            if (message.Contains("Asset not cached: res://scenes/"))
            {
                Volatile.Write(ref _lastScene,detail);
                if (message.Contains("/rooms/") || message.Contains("/events/") || message.Contains("/encounters/"))
                {
                    Play(message);
                    return;
                }
            }
            // Preserve the most recent miss for long-frame diagnostics. Limit
            // synchronous file opens during a burst of on-demand scene loads.
            if (misses > 3 && !error && !message.Contains("[ERROR]")) return;
        }
        // A fixed label is sufficient here. Never copy localization paths or Mod text.
        if (!_startupIndexReady && message.Contains("ModelIdSerializationCache initialized.", System.StringComparison.Ordinal))
        {
            _startupIndexReady = true;
            Milestone("STARTUP index-ready");
        }
        if (!_startupLocale && message.Contains("Loading locale path=res://localization/", System.StringComparison.Ordinal))
        {
            _startupLocale = true;
            Milestone("STARTUP locale");
        }
        // Log callbacks may run on a worker. Change preload policy only on the main thread.
        if (message.Contains("Preloading 'MainMenuEssentials' Complete:", System.StringComparison.Ordinal))
            Interlocked.Exchange(ref _essentials,1);
        if (!error && message.Contains("Continuing ",System.StringComparison.Ordinal) &&
            message.Contains(" run with character:",System.StringComparison.Ordinal))
        {
            Interlocked.Exchange(ref _resumePreload,1);
            Preload("PRELOAD PRIORITY continue requested");
            return;
        }
        if (message.Contains("Encountered error on game startup!", System.StringComparison.Ordinal))
            Interlocked.Exchange(ref _startupFailed,1);
        if (message.Contains("Preloading"))
        {
            Preload(message);
            return;
        }
        if (error || message.Contains("[ERROR]"))
        {
            CheckTurn(message);
            CheckRegistration(message);
            CheckPatchAccess(message);
            Play(message);
            return;
        }
        if (message.Contains("Steam") || message.Contains("startup", System.StringComparison.OrdinalIgnoreCase) ||
            message.Contains("[WARN]")) Write(message);
    }

    public override void _LogError(string function, string file, int line, string code, string rationale,
        bool editorNotify, int errorType, Godot.Collections.Array<ScriptBacktrace> scriptBacktraces)
    {
        string detail = code + " " + rationale;
        CaptureNetwork(detail);
        CheckTurn(detail);
        CheckRegistration(detail);
        CheckPatchAccess(detail);
        // Flush the original fatal first, even after long runs exhaust ordinary quotas.
        if (detail.Contains("FATAL:", System.StringComparison.Ordinal))
        {
            Append($"ENGINE {errorType} {file}:{line} {function} {detail}",true);
            try
            {
                Append($"FATAL last uncached scene={Volatile.Read(ref _lastScene)} caller={ResourceTrace.Caller()}",true);
            }
            catch (System.Exception) { }
            return;
        }
        int missing = detail.IndexOf("MissingMethodException:", System.StringComparison.Ordinal);
        if (missing >= 0)
        {
            string first = detail.Substring(missing).Split('\n')[0].Trim();
            Interlocked.CompareExchange(ref _missing,first,null);
        }
        if (detail.Contains("invalid UID") && detail.Contains("using text path instead"))
        {
            int n = Interlocked.Increment(ref _uidFallbacks);
            if (n > 3 && n % 500 != 0) return;
            detail = $"UID fallback #{n} " + detail;
        }
        // Preserve the first stack for each failure and reserve room for milestones.
        lock (_gate)
        {
            if (_engineLines >= 600 && missing < 0) return;
            if (!_repeats.TryGetValue(detail,out int count) && _repeats.Count >= 650) return;
            _repeats[detail] = ++count;
            if (count > 1 && count != 10 && count != 100 && count != 1000) return;
            _engineLines++;
            Write($"ENGINE {errorType} {file}:{line} {function} x{count} {detail}");
        }
    }
}
