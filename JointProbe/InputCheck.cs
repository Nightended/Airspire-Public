using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

// Read-only compatibility check. Never accept paths or expected hashes from the drop folder.
internal static class InputCheck
{
    internal const string GameVersion = "v0.115.0";
    internal const string Profile = "Windows " + GameVersion;
    internal const string ImportFolder = "Game Import";
    internal const string PickedImportPrefix = ".Airspire-import-";
    internal const string DependenciesFile = "AirspireDeps.zip";
    internal static string RuntimeFolder(string documents) =>
        Environment.GetEnvironmentVariable("AIRSPIRE_RUNTIME") ?? documents;
    private const string ActiveFolder = "Game";
    internal const string GameBackupPrefix = "Game Backup ";
    internal const string PackDigest = "ece1c4fc499c23d9cec69daa54d91be70392bdb3508aaebdb4585e1a8b2d6b8c";
    internal const string Data = "data_sts2_windows_x86_64";
    internal static readonly string[] Names = { "release_info.json", Data + "/sts2.dll", "SlayTheSpire2.pck" };
    private static readonly (long Size, string Digest)[] Windows = {
        (149, "6f51c48db6707250fccc0f7021dbd9b8175e2a4e80f298cb21b98f6549f08cf9"),
        (10914816, "395dc11003ea6abed934d9ce13cec62c151715b30399a0d7805978a4e3bdbbf0"),
        (2163073192L, PackDigest)
    };

    internal static IEnumerator<string> Start(string documents) => Scan(documents, Windows).GetEnumerator();

    // The desktop game searches next to its executable. iOS keeps the verified
    // input under Documents/Game, outside the immutable application bundle.
    internal static string RestoreRelease(string documents, System.Reflection.Assembly game)
    {
        string root = Path.Combine(documents, ActiveFolder);
        var (size, digest) = Windows[0];
        InspectFile(root, Names[0], size);
        byte[] bytes = File.ReadAllBytes(Path.Combine(root, Names[0]));
        if (bytes.Length != size || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Release metadata verification failed.");
        using var doc = System.Text.Json.JsonDocument.Parse(bytes);
        var json = doc.RootElement;
        string version = json.GetProperty("version").GetString()!;
        string commit = json.GetProperty("commit").GetString()!;
        const string ns = "MegaCrit.Sts2.Core.Debug.";
        var manager = game.GetType(ns + "ReleaseInfoManager", true)!;
        var instance = manager.GetProperty("Instance")!.GetValue(null)!;
        var release = manager.GetProperty("ReleaseInfo")!;
        var semver = manager.GetProperty("SemVer")!;
        var current = release.GetValue(instance);
        const System.Reflection.BindingFlags fields = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        if (current == null)
        {
            object value = Activator.CreateInstance(release.PropertyType)!;
            void Set(string key, object item) => release.PropertyType.GetProperty(key)!.SetValue(value, item);
            Set("Version", version);
            Set("Commit", commit);
            Set("Branch", json.GetProperty("branch").GetString()!);
            Set("Date", json.GetProperty("date").GetDateTime());
            Set("MainAssemblyHash", json.GetProperty("main_assembly_hash").GetInt32());
            object?[] args = { version, null };
            if (semver.PropertyType.GetMethod("TryFromString")!.Invoke(null, args) is not true || args[1] == null)
                throw new InvalidDataException("Invalid game semantic version.");
            manager.GetField("<SemVer>k__BackingField", fields)!.SetValue(instance, args[1]);
            manager.GetField("<ReleaseInfo>k__BackingField", fields)!.SetValue(instance, value);
        }
        var loaded = release.GetValue(instance);
        if (semver.GetValue(instance) == null || loaded == null ||
            !Equals(release.PropertyType.GetProperty("Version")!.GetValue(loaded), version) ||
            !Equals(release.PropertyType.GetProperty("Commit")!.GetValue(loaded), commit) ||
            !Equals(release.PropertyType.GetProperty("MainAssemblyHash")!.GetValue(loaded), json.GetProperty("main_assembly_hash").GetInt32()))
            throw new InvalidDataException("Game release metadata mismatch.");
        return $"RELEASE source={(current == null ? "import" : "bundle")} version={version} commit={commit}";
    }

    internal static FileStream OpenPinnedGameAssembly(string documents)
    {
        string root = Path.Combine(documents, ActiveFolder);
        var (size, digest) = Windows[1];
        InspectFile(root, Names[1], size);
        var input = File.OpenRead(Path.Combine(root, Names[1]));
        try
        {
            if (input.Length != size || !Convert.ToHexString(SHA256.HashData(input)).Equals(digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Game assembly verification failed.");
            input.Position = 0;
            return input;
        }
        catch { input.Dispose(); throw; }
    }
    internal static BackgroundInputScan StartBackground(string documents, string? replacement = null) =>
        new(Scan(documents, Windows, replacement));

    internal static List<string> InputIssues(string documents)
    {
        var issues = new List<string>();
        if (!Path.IsPathFullyQualified(documents))
        {
            issues.Add("App folder unavailable");
            return issues;
        }
        foreach (string name in Names)
            Check(Path.Combine(documents, ActiveFolder), name);
        Check(RuntimeFolder(documents), DependenciesFile);
        return issues;

        void Check(string root, string name)
        {
            try { InspectFile(root, name); }
            catch (InvalidDataException ex) when (ex.Message.StartsWith("MISSING ", StringComparison.Ordinal))
            {
                issues.Add("Missing " + name);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                issues.Add("Cannot read " + name);
            }
        }
    }

    internal static string CurrentVersion(string documents)
    {
        if (!Path.IsPathFullyQualified(documents)) return "App folder unavailable";
        return VersionInFolder(Path.Combine(documents, ActiveFolder));
    }

    internal static string BackupVersion(string documents, string name)
    {
        if (!IsGameBackup(name)) throw new InvalidDataException("Invalid game backup");
        return VersionInFolder(Path.Combine(documents, name));
    }

    private static string VersionInFolder(string root)
    {
        if (!Directory.Exists(root)) return "No active game folder";
        try
        {
            InspectFile(root, Names[0], Windows[0].Size);
            using var metadata = File.OpenRead(Path.Combine(root, Names[0]));
            var bytes = new byte[(int)Windows[0].Size];
            metadata.ReadExactly(bytes);
            if (metadata.ReadByte() == -1 && SHA256.HashData(bytes).AsSpan().SequenceEqual(Convert.FromHexString(Windows[0].Digest)))
                return Profile;
        }
        catch (InvalidDataException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return "Unknown game version";
    }

    internal static List<DirectoryInfo> GameBackups(string documents)
    {
        var list = new List<DirectoryInfo>();
        if (!Path.IsPathFullyQualified(documents) || !Directory.Exists(documents)) return list;
        foreach (var folder in new DirectoryInfo(documents).EnumerateDirectories(GameBackupPrefix + "*"))
            if (IsGameBackup(folder.Name) &&
                (folder.Attributes & FileAttributes.ReparsePoint) == 0) list.Add(folder);
        list.Sort((a,b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
        return list;
    }

    private static bool IsGameBackup(string name) => name.StartsWith(GameBackupPrefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(name[GameBackupPrefix.Length..], "N", out _);

    internal static bool IsPickedImport(string? name) => name != null &&
        name.StartsWith(PickedImportPrefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(name[PickedImportPrefix.Length..], "N", out _);

    private static string GameFolder(string? replacement) => replacement switch
    {
        null => ActiveFolder,
        ImportFolder => ImportFolder,
        _ when IsGameBackup(replacement) || IsPickedImport(replacement) => replacement,
        _ => throw new InvalidDataException("Invalid game backup")
    };

    private static FileAttributes Attributes(string path, string name)
    {
        FileAttributes flags;
        try { flags = File.GetAttributes(path); }
        catch (FileNotFoundException) { throw new InvalidDataException("MISSING " + name); }
        catch (DirectoryNotFoundException) { throw new InvalidDataException("MISSING " + name); }
        if ((flags & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new InvalidDataException("LINK OR DEVICE " + name);
        return flags;
    }

    private static DateTime InspectFile(string root, string name, long? size = null)
    {
        if ((Attributes(root, Path.GetFileName(root)) & FileAttributes.Directory) == 0)
            throw new InvalidDataException("WRONG TYPE " + Path.GetFileName(root));
        string path = root;
        foreach (string part in name.Split('/'))
        {
            path = Path.Combine(path, part);
            bool directory = (Attributes(path, part) & FileAttributes.Directory) != 0;
            if (directory != (part == Data))
                throw new InvalidDataException("WRONG TYPE " + part);
        }
        var file = new FileInfo(path);
        if (size.HasValue && file.Length != size.Value)
            throw new InvalidDataException($"SIZE {name}\nExpected {size.Value}, found {file.Length}");
        return file.LastWriteTimeUtc;
    }

    // Each yield is a progress/cancellation boundary. Disposal closes a partially read pack.
    internal static IEnumerable<string> Scan(string documents, (long Size, string Digest)[] pins, string? replacement = null)
    {
        if (string.IsNullOrEmpty(documents) || !Path.IsPathFullyQualified(documents))
            throw new InvalidDataException("Documents unavailable");
        string root = Path.Combine(documents, GameFolder(replacement));
        var stamps = new DateTime[Names.Length];
        for (int i = 0; i < Names.Length; i++)
            stamps[i] = InspectFile(root, Names[i], pins[i].Size);
        var buffer = new byte[1 << 20];
        for (int i = 0; i < Names.Length; i++)
        {
            var (size, digest) = pins[i];
            string name = Names[i];
            yield return $"{i+1}/3   {name}   0%";
            using var file = new FileStream(Path.Combine(root, name), FileMode.Open,
                FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long done = 0;
            while (done < size)
            {
                int n = file.Read(buffer, 0, (int)Math.Min(buffer.Length, size - done));
                if (n == 0) throw new InvalidDataException("TRUNCATED " + name);
                hash.AppendData(buffer, 0, n);
                done += n;
                yield return $"{i+1}/3   {name}   {done * 100 / size}%";
            }
            if (file.ReadByte() != -1 || file.Length != size)
                throw new InvalidDataException("CHANGED " + name);
            if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(digest)))
                throw new InvalidDataException("SHA256 MISMATCH " + name);
        }
        for (int i = 0; i < Names.Length; i++)
            if (InspectFile(root, Names[i], pins[i].Size) != stamps[i])
                throw new InvalidDataException("CHANGED " + Names[i]);
    }

    // Called on the launcher thread only after the selected folder passes the full scan.
    internal static string? ActivateVerifiedGame(string documents, string replacement)
    {
        string folder = GameFolder(replacement);
        string incoming = Path.Combine(documents, folder);
        string active = Path.Combine(documents, ActiveFolder);
        if ((Attributes(incoming, folder) & FileAttributes.Directory) == 0)
            throw new InvalidDataException("WRONG TYPE " + folder);

        FileAttributes? activeFlags;
        try { activeFlags = File.GetAttributes(active); }
        catch (FileNotFoundException) { activeFlags = null; }
        catch (DirectoryNotFoundException) { activeFlags = null; }

        string? backup = null;
        if (activeFlags is FileAttributes flags)
        {
            if ((flags & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) !=
                FileAttributes.Directory)
                throw new InvalidDataException("WRONG TYPE " + ActiveFolder);
            backup = GameBackupPrefix + Guid.NewGuid().ToString("N");
            Directory.Move(active, Path.Combine(documents, backup));
        }

        try { Directory.Move(incoming, active); }
        catch
        {
            if (backup != null && !Directory.Exists(active) && !File.Exists(active))
                Directory.Move(Path.Combine(documents, backup), active);
            throw;
        }
        if (backup != null) LabProfile.StampBackup(Path.Combine(documents, backup));
        return backup;
    }

    internal static void CleanPickedImport(string documents, string? folder)
    {
        if (!Path.IsPathFullyQualified(documents) || !IsPickedImport(folder)) return;
        string path = Path.Combine(documents, folder!);
        try
        {
            if (Directory.Exists(path) &&
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

// The worker only reads files and publishes progress. The main thread alone
// handles success, failure, cancellation and mounting the verified pack.
internal sealed class BackgroundInputScan : IDisposable
{
    private readonly Task _worker;
    private readonly long _started=Environment.TickCount64;
    private long _finished=-1;
    private int _cancelled;
    private string _progress="Checking folder...";
    private ExceptionDispatchInfo? _failure;

    internal BackgroundInputScan(IEnumerable<string> steps)
    {
        _worker=Task.Run(() => {
            try
            {
                using var scan=steps.GetEnumerator();
                while (Volatile.Read(ref _cancelled)==0 && scan.MoveNext())
                    Volatile.Write(ref _progress,scan.Current);
            }
            catch (Exception error) { _failure=ExceptionDispatchInfo.Capture(error); }
            finally { Volatile.Write(ref _finished,Environment.TickCount64); }
        });
    }

    internal string Current => Volatile.Read(ref _progress);
    internal bool IsCompleted => _worker.IsCompleted;
    internal Task Completion => _worker;
    internal long ElapsedMs
    {
        get
        {
            long finished=Volatile.Read(ref _finished);
            return (finished<0 ? Environment.TickCount64 : finished)-_started;
        }
    }

    internal void Complete()
    {
        if (!IsCompleted) throw new InvalidOperationException("Verification still running");
        _worker.GetAwaiter().GetResult();
        if (Volatile.Read(ref _cancelled)!=0) throw new OperationCanceledException();
        _failure?.Throw();
    }

    public void Dispose() => Interlocked.Exchange(ref _cancelled,1);
}

// Only the lab's default directory can be archived, and only after explicit consent.
// Keep the rename on the same volume. Never merge, overwrite, follow a link or delete.
internal static class LabProfile
{
    internal const string BackupPrefix = "Airspire-backup-";
    internal static bool HasDefault(string root)
    {
        if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root))
            throw new InvalidDataException("Invalid lab data directory");
        bool found = false;
        foreach (string name in new[] { "steam", "default", "editor", "saves", "replays", "modded",
                 "settings.save", "progress.save", "profile.save", "console_history.log", "mods" })
        {
            FileAttributes flags;
            try { flags = File.GetAttributes(Path.Combine(root,name)); }
            catch (FileNotFoundException) { continue; }
            // Mods may create user://mods for their own data. Never traverse it,
            // include it in a profile operation, or treat it as a selection.
            bool directory = (flags & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == FileAttributes.Directory;
            if (name == "mods" && directory) continue;
            if (name != "default" || !directory)
                throw new InvalidDataException("Existing profile protected: " + name);
            found = true;
        }
        return found;
    }

    internal const string SnapshotPrefix = "Airspire-auto-v-";
    internal enum SnapshotKind { Launch, Exit, Manual }
    internal static bool IsBackup(string name)
    {
        bool snapshot = name.StartsWith(SnapshotPrefix, StringComparison.Ordinal);
        if (!snapshot && !name.StartsWith(BackupPrefix, StringComparison.Ordinal)) return false;
        string id = name[BackupPrefix.Length..];
        if (snapshot && id.Length > 32 && id[32..] is "-exit" or "-manual") id = id[..32];
        return id.Length == 32 && Guid.TryParseExact(id, "N", out _);
    }

    // Only the previous active profile is parked here, never the newly staged copy.
    internal static void RecoverRestore(string root)
    {
        string previous = Path.Combine(root, "Airspire-pending-previous");
        if (!Directory.Exists(previous)) return;
        if ((File.GetAttributes(previous) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Profile link");
        string target = HasDefault(root) ? BackupPrefix + Guid.NewGuid().ToString("N") : "default";
        Directory.Move(previous, Path.Combine(root, target));
        if (target != "default") StampBackup(Path.Combine(root, target));
    }

    private static byte[] Fingerprint(DirectoryInfo folder)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Walk(DirectoryInfo dir)
        {
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Profile link");
            var items = dir.GetFileSystemInfos();
            Array.Sort(items, (a, b) => string.CompareOrdinal(a.Name, b.Name));
            foreach (var item in items)
            {
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Profile link");
                string relative = Path.GetRelativePath(folder.FullName, item.FullName);
                hash.AppendData(System.Text.Encoding.UTF8.GetBytes((item is DirectoryInfo ? "D" : "F") + relative + "\0"));
                if (item is DirectoryInfo child) Walk(child);
                else
                {
                    using var file = File.OpenRead(item.FullName);
                    hash.AppendData(SHA256.HashData(file));
                }
            }
        }
        Walk(folder);
        return hash.GetHashAndReset();
    }

    internal static bool Snapshot(string root, SnapshotKind kind = SnapshotKind.Launch)
    {
        if (!HasDefault(root))
        {
            if (kind == SnapshotKind.Manual) throw new InvalidDataException("No current save to back up");
            return false;
        }
        var previous = Backups(root).FindAll(x => x.Name.StartsWith(SnapshotPrefix, StringComparison.Ordinal));
        var current = new DirectoryInfo(Path.Combine(root, "default"));
        var digest = Fingerprint(current);
        if (previous.Count != 0 && CryptographicOperations.FixedTimeEquals(digest, Fingerprint(previous[0]))) return false;
        string id = Guid.NewGuid().ToString("N");
        string stage = Path.Combine(root, "Airspire-snapshot-copy-" + id);
        try
        {
            CopyTree(current, stage);
            if (!CryptographicOperations.FixedTimeEquals(digest, Fingerprint(new DirectoryInfo(stage))))
                throw new InvalidDataException("Snapshot verification failed");
            string suffix = kind switch { SnapshotKind.Exit => "-exit", SnapshotKind.Manual => "-manual", _ => "" };
            Directory.Move(stage, Path.Combine(root, SnapshotPrefix + id + suffix));
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
        for (int i = 4; i < previous.Count; i++) previous[i].Delete(true);
        return true;
    }

    internal static List<DirectoryInfo> Backups(string root)
    {
        var list = new List<DirectoryInfo>();
        foreach (var folder in new DirectoryInfo(root).EnumerateDirectories("Airspire-*"))
            if (IsBackup(folder.Name) && (folder.Attributes & FileAttributes.ReparsePoint)==0) list.Add(folder);
        list.Sort((a,b)=>b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
        return list;
    }

    internal static long BackupSize(DirectoryInfo folder) => BackupSize(folder, out _);

    internal static long BackupSize(DirectoryInfo folder, out int count)
    {
        count = 0;
        long bytes = 0;
        var options = new EnumerationOptions {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Device
        };
        foreach (var file in folder.EnumerateFiles("*", options)) { bytes += file.Length; count++; }
        return bytes;
    }

    internal static void StampBackup(string path)
    {
        try { Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    static void CopyTree(DirectoryInfo source, string target)
    {
        if ((source.Attributes & FileAttributes.ReparsePoint)!=0) throw new InvalidDataException("Profile link");
        Directory.CreateDirectory(target);
        foreach (var item in source.EnumerateFileSystemInfos())
        {
            if ((item.Attributes & FileAttributes.ReparsePoint)!=0) throw new InvalidDataException("Profile link");
            string path=Path.Combine(target,item.Name);
            if (item is DirectoryInfo dir) CopyTree(dir,path);
            else File.Copy(item.FullName,path,false);
        }
    }

    // Stage a copy before rotating the active profile. Never consume the original backup.
    internal static void Restore(string root,string name)
    {
        if (!IsBackup(name)) throw new InvalidDataException("Invalid backup");
        RecoverRestore(root);
        bool current=HasDefault(root);
        string staging=Path.Combine(root,"Airspire-restore-"+Guid.NewGuid().ToString("N"));
        CopyTree(new DirectoryInfo(Path.Combine(root,name)),staging);
        PublishProfile(root, staging, current);
    }

    private static void PublishProfile(string root, string staging, bool current)
    {
        string active = Path.Combine(root, "default");
        if (current) Directory.Move(active, Path.Combine(root, "Airspire-pending-previous"));
        try { Directory.Move(staging,active); }
        finally { RecoverRestore(root); }
    }

    // The iOS game uses local account 1. Only profileN slots move between its two buckets.
    // Build the entire replacement next to default so an interrupted rename uses Restore's recovery.
    internal static int TransferSlots(string root, bool fromModded)
    {
        RecoverRestore(root);
        if (!HasDefault(root)) throw new InvalidDataException("No source profiles");
        var active = new DirectoryInfo(Path.Combine(root, "default"));
        string stage = Path.Combine(root, "Airspire-transfer-" + Guid.NewGuid().ToString("N"));
        try
        {
            var before = Fingerprint(active);
            CopyTree(active, stage);
            if (!CryptographicOperations.FixedTimeEquals(before, Fingerprint(new DirectoryInfo(stage))))
                throw new InvalidDataException("Profile changed");
            string account = Path.Combine(stage, "1");
            string modded = Path.Combine(account, "modded");
            string source = fromModded ? modded : account;
            string target = fromModded ? account : modded;
            int copied = 0;
            if (!Directory.Exists(source)) throw new InvalidDataException("No source profiles");
            foreach (var slot in new DirectoryInfo(source).GetDirectories("profile*"))
            {
                if (!slot.Name.StartsWith("profile", StringComparison.Ordinal) || slot.Name.Length == 7 ||
                    !Array.TrueForAll(slot.Name[7..].ToCharArray(), char.IsAsciiDigit)) continue;
                if (BackupSize(slot) == 0) throw new InvalidDataException("Empty source profile");
                string destination = Path.Combine(target, slot.Name);
                // Only replace the staged copy. Keep unrelated slots and account settings.
                if (Directory.Exists(destination)) Directory.Delete(destination, true);
                CopyTree(slot, destination);
                if (!CryptographicOperations.FixedTimeEquals(Fingerprint(slot), Fingerprint(new DirectoryInfo(destination))))
                    throw new InvalidDataException("Profile copy verification failed");
                copied++;
            }
            if (copied == 0) throw new InvalidDataException("No source profiles");
            if (!CryptographicOperations.FixedTimeEquals(before, Fingerprint(active)))
                throw new InvalidDataException("Profile changed");
            PublishProfile(root, stage, true);
            return copied;
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
    }

    internal static string ArchiveDefault(string root)
    {
        if (!HasDefault(root)) throw new InvalidDataException("Profile changed");
        string name = BackupPrefix + Guid.NewGuid().ToString("N");
        string backup = Path.Combine(root, name);
        Directory.Move(Path.Combine(root, "default"), backup);
        StampBackup(backup);
        return name;
    }

    internal static void BackupDefault(string root)
    {
        if (!HasDefault(root)) throw new InvalidDataException("No current save to back up");
        string id = Guid.NewGuid().ToString("N");
        string staging = Path.Combine(root, "Airspire-save-copy-" + id);
        try
        {
            CopyTree(new DirectoryInfo(Path.Combine(root, "default")), staging);
            Directory.Move(staging, Path.Combine(root, BackupPrefix + id));
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
        }
    }
}

// Resolve exact texture paths from the verified PCK directory.
internal static class MenuTexturePlan
{
    internal const int Total = 291;
    internal const int ExtraCount = 76;
    internal const long ExtraPixels = 34731232;
    internal static bool Extra(string path, int w, int h, int mip)
    {
        // Full-size, block-aligned images only. Leave atlases, masks and mip chains intact.
        if (path is "res://animations/backgrounds/mainmenu/logo/main_menu_logo.png" or
            "res://images/vfx/vignette_cloud2.png") return false;
        if (mip != 0 || (w | h) % 4 != 0 || w > 3000 || h > 3000 ||
            (long)w*h is < 262144 or >= 1048576) return false;
        return path.StartsWith("res://images/vfx/", StringComparison.Ordinal) ||
            path.StartsWith("res://animations/vfx/", StringComparison.Ordinal) ||
            path.StartsWith("res://images/rooms/", StringComparison.Ordinal) ||
            path.StartsWith("res://animations/monsters/", StringComparison.Ordinal) ||
            path.StartsWith("res://images/monsters/", StringComparison.Ordinal) ||
            path.StartsWith("res://animations/backgrounds/", StringComparison.Ordinal);
    }
    internal const long SourcePixels = 1070608014;
    internal const long AstcBytes = 269878864;

    // Keep small interface graphics sharp. The six character selection pages
    // use the existing half-size plan while retaining logical dimensions.
    // Ancient card masks calculate UVs from pixel coordinates and the physical
    // size of compressed_atlas. That atlas must retain its original surface.
    internal static bool FullSize(string path) => path is
        "res://images/atlases/compressed_atlas.png" or
        "res://images/atlases/controller_atlas.png" or "res://images/atlases/era_atlas.png" or
        "res://images/atlases/stats_screen_atlas.png";
    internal static IEnumerable<(string Name,long Offset,int Size,string Resource)> Read(Stream pack, bool extended = false)
    {
        var entries = Index(pack);
        var wanted = new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (string name in new[] {
            "controller_atlas","era_atlas","stats_screen_atlas",
            "character_select_fool_bg","characterselect_defect","characterselect_ironclad",
            "characterselect_necrobinder","characterselect_regent","characterselect_silent",
            "card_atlas_0","card_atlas_1","compressed_atlas","epoch_atlas","fog_sheet_1",
            "intent_atlas","logo_megacrit_animate","main_menu_bottom","main_menu_logo","main_menu_top",
            "power_atlas","relic_atlas","relic_outline_atlas","ui_atlas","vignette_cloud2"
        })
        {
            string dir = name switch {
                "character_select_fool_bg" => "animations/character_select/fool/",
                _ when name.StartsWith("characterselect_",StringComparison.Ordinal) =>
                    "animations/character_select/"+name.Substring("characterselect_".Length)+"/",
                "fog_sheet_1" or "vignette_cloud2" => "images/vfx/",
                "logo_megacrit_animate" => "animations/ui/logo/",
                "main_menu_bottom" or "main_menu_logo" or "main_menu_top" =>
                    "animations/backgrounds/mainmenu/"+name.Substring("main_menu_".Length)+"/",
                _ => "images/atlases/"
            };
            string resource = dir+name+".png";
            if (!entries.ContainsKey(resource+".import"))
                throw new InvalidDataException("TEXTURE IMPORT");
            wanted.Add(name,"res://"+resource);
        }
        // Resolve actual import destinations, including duplicate basenames.
        var imports = new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var pair in entries)
        {
            if (!pair.Key.EndsWith(".png.import",StringComparison.Ordinal)) continue;
            string text=ReadText(pack,pair.Value);
            int start=text.IndexOf("res://.godot/imported/",StringComparison.Ordinal);
            if (start<0) continue;
            int end=text.IndexOf('"',start);
            if (end>start) imports[text.Substring(start+6,end-start-6)]="res://"+pair.Key[..^7];
        }
        byte[] header=new byte[52];
        foreach (var pair in entries)
        {
            if (!imports.TryGetValue(pair.Key,out string? resource)) continue;
            var (offset,size)=pair.Value;
            pack.Position=offset;
            pack.ReadExactly(header);
            int w=BitConverter.ToUInt16(header,40), h=BitConverter.ToUInt16(header,42);
            int kind=BitConverter.ToInt32(header,36), format=BitConverter.ToInt32(header,48);
            string name=Path.GetFileNameWithoutExtension(resource);
            bool original=wanted.TryGetValue(name,out var expected) && expected==resource;
            if (original) wanted.Remove(name);
            if (!original && kind!=2 && format!=19 && format!=22) continue;
            if (!original && (long)w*h<1048576 &&
                !(extended && Extra(resource,w,h,BitConverter.ToInt32(header,44)))) continue;
            Check(header,size);
            yield return ("res://"+pair.Key,offset,size,resource);
        }
        if (wanted.Count!=0) throw new InvalidDataException("TEXTURE SELECTION");
    }

    internal static string ReadText(Stream pack,(long Offset,int Size) entry)
    {
        pack.Position=entry.Offset;
        byte[] data=new byte[entry.Size];
        pack.ReadExactly(data);
        return System.Text.Encoding.UTF8.GetString(data);
    }

    internal static Dictionary<string,(long Offset,int Size)> Index(Stream pack)
    {
        if (pack.Length != 2163073192L) throw new InvalidDataException("TEXTURE PCK SIZE");
        pack.Position = 2161708968L;
        var bytes = new byte[1364224];
        pack.ReadExactly(bytes);
        if (Convert.ToHexString(SHA256.HashData(bytes)) !=
            "BC9A8086D43CECFF3150E08CD6E985B1C076A7F859594AE119C48342CD5A1445")
            throw new InvalidDataException("TEXTURE INDEX");
        using var r = new BinaryReader(new MemoryStream(bytes,false));
        int count = r.ReadInt32();
        var entries=new Dictionary<string,(long,int)>(StringComparer.Ordinal);
        for (int i=0; i<count; i++)
        {
            string path = System.Text.Encoding.UTF8.GetString(r.ReadBytes(r.ReadInt32())).TrimEnd((char)0);
            long offset = r.ReadInt64()+112;
            int size = checked((int)r.ReadInt64());
            r.BaseStream.Position += 20;
            entries.Add(path,(offset,size));
        }
        return entries;
    }

    internal static (int W,int H,int Format) Check(byte[] header,int size)
    {
        int w = BitConverter.ToUInt16(header,40), h = BitConverter.ToUInt16(header,42);
        int format = BitConverter.ToInt32(header,48);
        bool webp=BitConverter.ToInt32(header,36)==2;
        if (BitConverter.ToUInt32(header,0)!=0x32545347 || BitConverter.ToInt32(header,4)!=1 ||
            (!webp && BitConverter.ToInt32(header,36)!=0) || BitConverter.ToInt32(header,44)!=0 ||
            w<4 || h<4 || w>6000 || h>6000 ||
            (webp ? size<=56 : ((format!=19 && format!=22) || w%4!=0 || h%4!=0 || size!=52+w*h)))
            throw new InvalidDataException("TEXTURE FORMAT");
        return (w,h,webp ? -1 : format);
    }

    internal static int BlockSide(int original) => ((original / 2) + 3) & ~3;

    internal static void SetSurface(byte[] header,int width,int height,int format)
    {
        Array.Clear(header,36,4); // raw pixel/block data, including converted WebP sources
        BitConverter.GetBytes(checked((ushort)width)).CopyTo(header,40);
        BitConverter.GetBytes(checked((ushort)height)).CopyTo(header,42);
        BitConverter.GetBytes(format).CopyTo(header,48);
    }

    internal static bool ValidBlockCache(byte[] bytes,int expected) =>
        bytes.Length == expected + 32 &&
        SHA256.HashData(bytes.AsSpan(0,expected)).AsSpan().SequenceEqual(bytes.AsSpan(expected));

    internal static void HalfHeader(byte[] header,int w,int h)
    {
        // Preserve the logical dimensions used by Control, AtlasTexture and Spine.
        SetSurface(header,w/2,h/2,5); // Godot Image.FORMAT_RGBA8
    }
}
