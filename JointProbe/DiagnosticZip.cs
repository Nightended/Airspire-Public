using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

internal static class DiagnosticZip
{
    // Return only bounded labels. Never put endpoints, room codes, player
    // names or chat content from the mod into a diagnostic export.
    internal static string? NetworkEvent(string line)
    {
        bool Has(string value) => line.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (!Has("sts2_lan_connect") && !Has("Sts2LanConnect.") && !Has("MegaCrit.Sts2.Core.Multiplayer.")) return null;
        if (Has("wire_cache startup_complete")) return "wire-ready";
        string phase = Has("server switch") ? "switch" : Has("join") ? "join" :
            Has("create room") || Has("host lobby") ? "host" : Has("serializ") ? "wire" : "request";
        string? reason = Has("App Transport Security") ? "ats" :
            Has("TLS error") || Has("SSL connection") || Has("certificate") ? "tls" :
            Has("timedout") || Has("timed out") || Has("timeoutException") ? "timeout" :
            Has("chat protocol version") ? "chat-protocol" :
            Has("version mismatch") || Has("versionmismatch") || Has("incompatible version") ? "version" :
            Has("mod mismatch") || Has("modmismatch") ? "mods" :
            Has("protocol_patch_conflict") || Has("wire patches incomplete") ? "protocol" :
            Has("connection refused") ? "refused" :
            Has("failed") || Has("exception:") || Has("rejected") || Has("disconnect") ? "other" : null;
        return reason == null ? null : phase + "-" + reason;
    }

    private const int TailBytes = 4 * 1024 * 1024;
    private sealed record Sample(long TimeMs, string Event, string Measurements);
    private static readonly (string Event, Regex Pattern, string Fields)[] BootPatterns = {
        ("launch", new(@"^(M[0-9]+(?:\.[0-9]+){1,2}) \| Build ([0-9]+\.[0-9]+) \| ([0-9a-f]{8}) START$"),
            "milestone build revision"),
        ("verify", new(@"^VERIFY full SHA-256 background ms=([0-9]+)$"), "elapsedMs"),
        ("display", new(@"^DISPLAY phase=(launcher|menu) model=.+? os=.+? window=([0-9]+x[0-9]+) viewport=([0-9]+x[0-9]+) safeOrigin=-?[0-9]+,-?[0-9]+ safeSize=([0-9]+x[0-9]+)$"),
            "phase window viewport safeSize"),
        ("gameDisplay", new(@"^GAME DISPLAY layout=(Adaptive|Tablet4By3|Wide16By9) native=(True|False) touch=(True|False) readerScale=(100|120|140)$"),
            "layout native touch readerScale"),
        ("overlay", new(@"^OVERLAY (scenes|textures) (hit|miss) reason=.+ ms=([0-9]+)$"), "kind cache elapsedMs"),
        ("timing", new(@"^LAUNCH TIMING totalMs=([0-9]+) gameMs=([0-9]+)$"), "totalMs gameMs"),
        ("power", new(@"^POWER fps=([0-9]+) thermal=(-?[0-9]+)$"), "fps thermal"),
        ("network", new(@"^LAN event=(wire-ready|(?:switch|join|host|wire|request)-(?:ats|tls|timeout|chat-protocol|version|mods|protocol|refused|other))$"), "event"),
        ("release", new(@"^RELEASE source=(import|bundle) version=(v\d+\.\d+\.\d+) commit=([0-9a-f]{8})$"), "source version commit"),
        ("fontUse", new(@"^FONT shared=([012]) prepared=([012])$"), "shared prepared"),
        ("font", new(@"^FONT dynamic=([012]) before=(\d+) after=(\d+)$"), "dynamic before after"),
        ("targetSize", new(@"^TARGET base=(\d+)x(\d+) render=(\d+)x(\d+)$"), "baseX baseY renderX renderY"),
        ("entry", new(@"^ROOM entry=(menu|lobby|resume|peer|run|floor0|map|event|ancient|combat) footprint=(-?\d+) available=(-?\d+) managed=(\d+)$"), "stage footprint available managed"),
        ("allocation", new(@"^ROOM allocation act=(\d+) floor=(-?\d+) ms=(\d+) main=(\d+) observer=(\d+)$"), "act floor ms main observer"),
        ("gcRequest", new(@"^ROOM request=(menu|transition|cleanup|exit|map|combat|event|lobby|resume|peer|run|floor0) act=(-?\d+) floor=(-?\d+) available=(-?\d+) managed=(\d+) forced=(True|False) us=(\d+)$"), "reason act floor available managed forced us"),
        ("gcResult", new(@"^ROOM recovery=(menu|transition|cleanup|exit|map|combat|event|lobby|resume|peer|run|floor0) act=(-?\d+) floor=(-?\d+) majorDelta=(-?\d+) heapDelta=(-?\d+) availableDelta=(-?\d+)$"), "reason act floor majorDelta heapDelta availableDelta"),
        ("trim", new(@"^ROOM trim=(mods|menu|lobby|resume|peer|run|floor0|map|event|exit|transition|cleanup|quiet) before=(-?\d+) after=(-?\d+) available=(-?\d+) remaining=(-?\d+) reported=(-?\d+) us=(\d+)$"), "stage before after available remaining reported us"),
        ("menuPressure", new(@"^ROOM menu-demand available=(\d+)$"), "availableBytes"),
        ("runtime", new(@"^RUNTIME phase=(start|prepared|menu) version=([0-9]+\.[0-9]+\.[0-9]+) compiled=(True|False) updates=(True|False) mods=(\d+) ms=(\d+) managed=(\d+) footprint=(-?\d+) available=(-?\d+)$"),
            "phase version compiled updates mods elapsedMs managedBytes footprintBytes availableBytes"),
        ("startup", new(@"^STARTUP (locale|index-ready)$"), "phase"),
        ("harmony", new(@"^DLL MOD phase=(registered|scripts-staged|scripts-ready|metadata-ready|saved-scan|scene-instantiated|root-added|tree-ready|pre-menu|models-ready|verified|batch-start|batch-flush|batch-end|generating|initialized|registration-failed) ms=([0-9]+) generated=([0-9]+) generatedBytes=([0-9]+) pending=([0-9]+) redirects=([0-9]+) updates=([0-9]+) deltaBytes=([0-9]+) managedBytes=([0-9]+) footprintBytes=(-?[0-9]+) availableBytes=(-?[0-9]+)$"),
            "phase elapsedMs generated generatedBytes pending redirects updates deltaBytes managedBytes footprintBytes availableBytes"),
        ("loadPressure", new(@"^LOAD misses=(\d+) packetGrowth=(\d+)$"), "misses packetGrowth"),
        ("reserve", new(@"^LAN reserve=(replay|checksum) bytes=(32768)$"), "writer bytes"),
        ("framePeak", new(@"^FRAME peak floor=(-?\d+) combat=(True|False) us=(\d+) mainBytes=(\d+) gc0=(\d+)$"), "floor combat us mainBytes gc0"),
        ("roomWarm", new(@"^WARM room reason=(done|warning|menu|release|error) attempted=(\d+) retained=(\d+) available=(-?\d+)$"), "reason attempted retained available"),
        ("frames", new(@"^PERF mode=((?:pair|base|off)(?:\+dll)?(?:\+textures)?) combat=(True|False) frames=(\d+) elapsedUs=(\d+) fps=(\d+\.\d) p95Us=(\d+) p99Us=(\d+) maxUs=(\d+) slow50=(\d+) gc=(\d+),(\d+),(\d+) managed=(\d+) footprint=(-?\d+) available=(-?\d+)(?: mainAllocated=(\d+))?$"),
            "mode combat frames elapsedUs fps p95Us p99Us maxUs slow50 gc0 gc1 gc2 managedBytes footprintBytes availableBytes mainAllocated"),
        ("room", new(@"^ROOM phase=(entered|leaving|transition|pressure|settled|before-gc|before-cleanup|after-cleanup|completed) seq=(\d+) floor=(-?\d+) pressure=([0-4]) footprint=(-?\d+) available=(-?\d+) managed=(\d+) delta=(-?\d+) managedDelta=(-?\d+) priorAlive8=([0-8]) major=(\d+) nodes=(\d+) orphans=(-?\d+) resources=(-?\d+) textureBytes=(-?\d+)$"),
            "phase seq floor pressure footprint available managed delta managedDelta priorAlive8 major nodes orphans resources textureBytes"),
        ("collection", new(@"^ROOM gcRequestUs=(\d+)$"), "requestUs"),
        ("cards", new(@"^ROOM idleCards=(-?\d+) deadHandlersRemoved=(\d+)$"), "idle removed"),
        ("turn", new(@"^COMBAT stopped cause=(card-material|other)$"), "cause"),
        ("interrupted", new(@"^COMBAT interrupted available=(-?\d+)$"), "available"),
        ("map", new(@"^MAP open=(True|False) enabled=(True|False) traveling=(True|False) col=(-?\d+) row=(-?\d+) act=(-?\d+) floor=(-?\d+)$"), "open enabled traveling col row act floor"),
        ("sparks", new(@"^VFX spark stored=(\d+) reused=(\d+)$"), "stored reused"),
        ("modPreflight", new(@"^DLL MOD preflight xml=(verified) inferred=([0-9]+) overrides=([0-9]+)$"), "xml inferred overrides"),
        ("wrappers", new(@"^DLL MOD wrappers unresolved=([0-9]+) sceneSaved=([0-9]+) rollbackOwners=([0-9]+)$"), "unresolved sceneSaved rollbackOwners"),
        ("packets", new(@"^DLL MOD packet methods=([0-9]+) updates=(1)$"), "methods updates"),
        ("patchAccess", new(@"^PATCH access kind=(method|field) target=(clone|settings|submenu|merchant|run|other)$"), "kind target"),
        ("scenePatch", new(@"^PATCH BaseLib\.SceneConversion mainCalls=(\d+) totalUs=(\d+) maxUs=(\d+)$"), "mainCalls totalUs maxUs"),
        ("restart", new(@"^RESTART (built-in enabled|button ready|completed|failed (?:save|fade|reload) [a-zA-Z]+)$"), "phase"),
        ("mods", new(@"^MOD STAGE (Starting|Checking DLL selection|DLL selection staged|DLL selection verified|Checking DLL pair|DLL pair staged|BaseLib loaded|BaseLib not loaded|QuickRestart loaded|QuickRestart not loaded|Patches incomplete|DLL pair verified|Menu reached|Launch failed)$"), "phase"),
        ("textures", new(@"^MOD textures mounted id=[a-z0-9_-]+ images=([0-9]+)$"), "images"),
        ("failure", new(@"^(?:Observation stopped: game reported startup failure|BOOT FAILURE)$"), ""),
        ("warmCache", new(@"^WARM cache verified$"), ""),
        ("warmBatch", new(@"^WARM complete batch=([0-9]+) ms=([0-9]+) draws=([0-9]+)$"), "batch elapsedMs draws"),
        ("mount", new(@"^PACK mounted after file verification$"), ""),
        ("firstDraw", new(@"^DRAW first complete us=([0-9]+)$"), "elapsedUs"),
        ("render", new(@"^RENDER mode=(Viewport|CanvasItems) size=\(([0-9]+), ([0-9]+)\) window=\(([0-9]+), ([0-9]+)\) fpsLimit=([0-9]+) msaa=\w+/\w+ hdr=(True|False) textureBytes=(-?[0-9]+) bufferBytes=([0-9]+)$"),
            "mode baseWidth baseHeight windowWidth windowHeight fpsLimit hdr textureBytes bufferBytes"),
        ("menu", new(@"^POST MENU \+([0-9]+)ms footprint bytes=(-?[0-9]+) sampledHigh=([0-9]+) managedBytes=([0-9]+) saveError=(True|False)$"),
            "elapsedMs footprintBytes highBytes managedBytes saveError"),
        ("memoryWarning", new(@"^OS memory warning footprint bytes=(-?[0-9]+)$"), "footprintBytes"),
        ("play", new(@"^PLAY gapMs=([0-9]+) bytes=(-?[0-9]+)(?: |$)"), "gapMs footprintBytes"),
        ("queue", new("^PRELOAD QUEUE (queued|active|finished|progress) id=([0-9]+) name=\"[^\"]+\" waiting=([0-9]+) pending=(-?[0-9]+) inFlight=(-?[0-9]+) finalizing=(-?[0-9]+) vfxPending=(-?[0-9]+) vfxActive=(True|False) loaded=([0-9]+) activeObservedMs=(-?[0-9]+) waitObservedMs=(-?[0-9]+) completed=(True|False) footprintBytes=(-?[0-9]+) availableBytes=(-?[0-9]+)$"),
            "phase id waiting pending inFlight finalizing vfxPending vfxActive loaded activeMs waitMs completed footprintBytes availableBytes"),
        ("queueIdle", new(@"^PRELOAD QUEUE idle waiting=([0-9]+)$"), "waiting")
    };
    private static readonly Regex MemoryPattern = new(@"^([0-9]{1,11}\.[0-9]{3}) ([0-9]+) ([0-9]+)$");
    private static readonly Regex VmPattern = new(@"^VM ([0-9]{1,11}\.[0-9]{3}) (\d+) (\d+) (\d+) (\d+)$");
    private static readonly Regex EnginePattern = new(@"^ENGINE ([0-9]{1,11}\.[0-9]{3}) (-?[0-9]+) (-?[0-9]+) (-?[0-9]+)$");

    internal static string Preview(string documents, int filter)
    {
        if (string.IsNullOrEmpty(documents) || !Directory.Exists(documents)) return "";
        var lines = new Queue<string>();
        foreach (var line in Tail(documents, "Airspire-Boot.txt", 256 * 1024))
        {
            int space = line.IndexOf(' ');
            if (space < 0 || !DateTimeOffset.TryParseExact(line[..space], "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var stamp)) continue;
            var message = line[(space + 1)..];
            foreach (var (name, pattern, fields) in BootPatterns)
            {
                if (filter == 5 && name is not ("allocation" or "gcRequest" or "gcResult" or "fontUse" or "font" or "targetSize" or "entry" or "trim" or "menuPressure" or "loadPressure" or "reserve" or "roomWarm" or "framePeak" or "frames" or "room" or "collection" or "cards" or "sparks" or "scenePatch" or "map" or "interrupted")) continue;
                if (filter == 4 && name is not ("runtime" or "launch" or "timing" or "verify" or "mount" or "firstDraw" or "power")) continue;
                if (filter == 1 && name is not ("overlay" or "mount" or "queue" or "queueIdle" or "warmBatch" or "warmCache")) continue;
                if (filter == 2 && name is not ("network" or "release" or "runtime" or "harmony" or "mods" or "textures" or "restart" or "patchAccess" or "modPreflight" or "wrappers" or "packets")) continue;
                if (filter == 3 && name is not ("network" or "failure" or "memoryWarning" or "patchAccess" or "turn" or "interrupted")) continue;
                var match = pattern.Match(message);
                if (!match.Success) continue;
                var text = new StringBuilder(stamp.ToLocalTime().ToString("MM-dd HH:mm:ss") + "  " + name);
                int i = 1;
                foreach (string field in fields.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    var group = match.Groups[i++];
                    if (group.Success) text.Append(' ').Append(field).Append('=').Append(group.Value);
                }
                lines.Enqueue(text.ToString());
                if (lines.Count > 60) lines.Dequeue();
                break;
            }
        }
        var recent = lines.ToArray();
        Array.Reverse(recent);
        return string.Join("\n", recent);
    }

    internal static string Export(string documents, string stagingRoot, bool forPicker)
    {
        if (string.IsNullOrEmpty(documents) || !Directory.Exists(documents))
            throw new InvalidDataException("App folder unavailable");
        var boot = new List<Sample>();
        var memory = new List<Sample>();
        long origin = long.MaxValue;
        foreach (string line in Tail(documents, "Airspire-Boot.txt"))
        {
            int space = line.IndexOf(' ');
            if (space < 0 || !DateTimeOffset.TryParseExact(line[..space], "O", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var stamp)) continue;
            string message = line[(space + 1)..];
            foreach (var (name, pattern, fields) in BootPatterns)
            {
                var match = pattern.Match(message);
                if (!match.Success) continue;
                Add(boot, stamp.ToUnixTimeMilliseconds(), name, fields, match, 1);
                break;
            }
        }
        foreach (string line in Tail(documents, "Airspire-Memory.txt"))
        {
            bool engine = line.StartsWith("ENGINE ", StringComparison.Ordinal);
            bool vm = line.StartsWith("VM ", StringComparison.Ordinal);
            var match = (vm ? VmPattern : engine ? EnginePattern : MemoryPattern).Match(line);
            if (!match.Success || !decimal.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out decimal seconds)) continue;
            Add(memory, (long)(seconds * 1000), vm ? "vm" : engine ? "engine" : "process",
                vm ? "residentBytes internalBytes externalBytes compressedBytes" :
                engine ? "metalBytes audioBytes audioHighBytes" : "footprintBytes availableBytes", match, 2);
        }
        string compatibility = ModCompatibility.Anonymous(stagingRoot);
        if (origin == long.MaxValue && compatibility.Length == 0) throw new InvalidDataException("No diagnostic samples to export.");

        string stage = SaveZip.CreatePickerStaging(stagingRoot);
        string nameInZip = $"Airspire-Diagnostics-{Guid.NewGuid():N}.zip";
        string path = Path.Combine(stage, nameInZip);
        bool retain = false;
        try
        {
            using (var output = new FileStream(path, FileMode.CreateNew))
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
            {
                Report(zip, "boot.tsv", boot, origin);
                Report(zip, "memory.tsv", memory, origin);
                if (compatibility.Length > 0)
                {
                    using var writer = new StreamWriter(zip.CreateEntry("mods.tsv").Open());
                    writer.Write(compatibility);
                }
            }
            if (forPicker)
            {
                retain = true;
                return path;
            }
            File.Move(path, Path.Combine(documents, nameInZip));
            return nameInZip;
        }
        finally { if (!retain) SaveZip.RemoveTemporaryZip(path); }

        void Add(List<Sample> records, long stamp, string kind, string fields, Match match, int firstGroup)
        {
            var keys = fields.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var values = new StringBuilder();
            for (int i = 0; i < keys.Length; i++)
            {
                if (!match.Groups[i + firstGroup].Success) continue;
                if (i > 0) values.Append(' ');
                values.Append(keys[i]).Append('=').Append(match.Groups[i + firstGroup].Value);
            }
            origin = Math.Min(origin, stamp);
            records.Add(new Sample(stamp, kind, values.ToString()));
        }
    }

    private static void Report(ZipArchive zip, string file, List<Sample> samples, long origin)
    {
        var entry = zip.CreateEntry(file);
        // Use relative times in the data and a fixed ZIP entry date.
        entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.WriteLine("relative_ms\tevent\tmeasurements");
        foreach (var sample in samples)
            writer.WriteLine($"{(sample.TimeMs - origin).ToString(CultureInfo.InvariantCulture)}\t{sample.Event}\t{sample.Measurements}");
    }

    private static IEnumerable<string> Tail(string folder, string file, int limit = TailBytes)
    {
        string path = Path.Combine(folder, file);
        var info = new FileInfo(path);
        if (!info.Exists || (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) yield break;
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long end = input.Length;
        input.Position = Math.Max(0, end - limit);
        bool partial = input.Position != 0;
        var snapshot = new byte[(int)(end - input.Position)];
        input.ReadExactly(snapshot);
        using var reader = new StringReader(Encoding.UTF8.GetString(snapshot));
        if (partial) reader.ReadLine();
        while (reader.ReadLine() is { } line)
            if (line.Length <= 4096) yield return line;
    }
}
