using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

internal static class SaveZip
{
    internal const string ImportName = "Airspire-Save-Import.zip";
    private const int MaxEntries = 4096;
    private const long MaxBytes = 256L << 20;
    private const string Prefix = "default/";

    internal static string CreatePickerStaging(string root) =>
        Directory.CreateDirectory(Path.Combine(root, ".Airspire-save-picker-" + Guid.NewGuid().ToString("N"))).FullName;

    internal static string PrepareExport(string root, string? backup)
    {
        string directory = CreatePickerStaging(root);
        try { return Path.Combine(directory, Export(root, directory, backup)); }
        catch
        {
            Directory.Delete(directory);
            throw;
        }
    }

    internal static void RemoveTemporaryZip(string path)
    {
        try
        {
            File.Delete(path);
            Directory.Delete(Path.GetDirectoryName(path)!);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static string Export(string root, string documents, string? backup)
    {
        CheckDocuments(documents);
        if (backup == null && !LabProfile.HasDefault(root)) throw new InvalidDataException("No current save to export");
        if (backup != null && !LabProfile.IsBackup(backup)) throw new InvalidDataException("Invalid save backup");
        string id = Guid.NewGuid().ToString("N");
        string name = $"Airspire-Save-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{id[..8]}.zip";
        string staging = Path.Combine(documents, ".Airspire-save-" + id);
        var paths = new SavePaths();
        var source = new SaveBudget();
        try
        {
            using (var output = new FileStream(staging, FileMode.CreateNew))
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create))
                Write(archive, new DirectoryInfo(Path.Combine(root, backup ?? "default")), Prefix, paths, source);
            source.RequireFiles();
            File.Move(staging, Path.Combine(documents, name));
            return name;
        }
        finally { File.Delete(staging); }
    }

    internal static void Import(string root, string documents, string name = ImportName)
    {
        CheckDocuments(documents);
        if (name != Path.GetFileName(name) || name.Contains('\\') || name.Contains(':') ||
            !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose a ZIP from the app folder");
        string path = Path.Combine(documents, name);
        try { CheckType(File.GetAttributes(path), false); }
        catch (FileNotFoundException) { throw new InvalidDataException("Missing " + name); }
        string id = Guid.NewGuid().ToString("N");
        string staging = Path.Combine(root, "Airspire-save-import-" + id);
        var budget = new SaveBudget();
        try
        {
            var paths = new SavePaths();
            using (var input = File.OpenRead(path))
            {
                if (input.Length > MaxBytes + (16L << 20)) throw new InvalidDataException("Save ZIP is too large");
                using var archive = new ZipArchive(input, ZipArchiveMode.Read);
                if (archive.Entries.Count > MaxEntries) throw new InvalidDataException("Too many save ZIP entries");
                Directory.CreateDirectory(staging);
                foreach (var entry in archive.Entries)
                {
                    bool directory = entry.FullName.EndsWith("/", StringComparison.Ordinal);
                    int type = (entry.ExternalAttributes >> 16) & 0xf000;
                    if ((entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                        (type != 0 && type != (directory ? 0x4000 : 0x8000)) ||
                        (directory && entry.Length != 0)) throw new InvalidDataException("Invalid save ZIP entry type");
                    string relative = paths.Add(entry.FullName, directory);
                    string destination = Path.Combine(staging, relative);
                    if (directory) { Directory.CreateDirectory(destination); continue; }
                    budget.AddFile(entry.Length);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    using var source = entry.Open();
                    using var output = new FileStream(destination, FileMode.CreateNew);
                    budget.Copy(source, output, entry.Length);
                }
            }
            budget.RequireFiles();
            Directory.Move(staging, Path.Combine(root, LabProfile.BackupPrefix + id));
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
    }

    private static void Write(ZipArchive archive, DirectoryInfo directory, string path, SavePaths paths, SaveBudget budget)
    {
        CheckType(directory.Attributes, true);
        paths.Add(path, true);
        archive.CreateEntry(path);
        foreach (var item in directory.EnumerateFileSystemInfos())
        {
            string name = path + item.Name;
            if (item is DirectoryInfo child) { Write(archive, child, name + "/", paths, budget); continue; }
            CheckType(item.Attributes, false);
            paths.Add(name, false);
            using var input = File.OpenRead(item.FullName);
            long length = input.Length;
            budget.AddFile(length);
            using var entry = archive.CreateEntry(name, CompressionLevel.Fastest).Open();
            budget.Copy(input, entry, length);
        }
    }

    private static void CheckDocuments(string documents)
    {
        if (!Path.IsPathFullyQualified(documents) || !Directory.Exists(documents))
            throw new InvalidDataException("App folder unavailable");
    }

    private static void CheckType(FileAttributes flags, bool directory)
    {
        if ((flags & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Directory)) !=
            (directory ? FileAttributes.Directory : 0)) throw new InvalidDataException("Invalid save file type");
    }

    private sealed class SaveBudget
    {
        private readonly byte[] _buffer = new byte[65536];
        private long _remaining = MaxBytes;
        private bool _hasFiles;

        internal void AddFile(long bytes)
        {
            if (bytes < 0 || bytes > _remaining) throw new InvalidDataException("Save ZIP exceeds 256 MiB");
            _remaining -= bytes;
            _hasFiles = true;
        }

        internal void RequireFiles()
        {
            if (!_hasFiles) throw new InvalidDataException("Save folder is empty");
        }

        internal void Copy(Stream input, Stream output, long length)
        {
            while (length > 0)
            {
                int count = input.Read(_buffer, 0, (int)Math.Min(length, _buffer.Length));
                if (count == 0) throw new InvalidDataException("Truncated save file");
                output.Write(_buffer, 0, count);
                length -= count;
            }
            if (input.ReadByte() != -1) throw new InvalidDataException("Save file length changed");
        }
    }

    private sealed class SavePaths
    {
        private readonly HashSet<string> _entries = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string Name, bool Directory)> _paths = new(StringComparer.OrdinalIgnoreCase);

        internal string Add(string name, bool directory)
        {
            if (!name.StartsWith(Prefix, StringComparison.Ordinal) || name.Length > 512)
                throw new InvalidDataException("Save ZIP must contain a default folder");
            string relative = directory ? name[Prefix.Length..].TrimEnd('/') : name[Prefix.Length..];
            if (!_entries.Add(relative.Normalize()) || _entries.Count > MaxEntries ||
                (relative.Length == 0 && name != Prefix)) throw new InvalidDataException("Invalid or repeated save ZIP path");
            if (relative.Length == 0) return relative;
            string[] parts = relative.Split('/');
            if (parts.Length > 24) throw new InvalidDataException("Save folder nesting is too deep");
            string prefix = "";
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (part.Length == 0 || part.Length > 150 || part.EndsWith('.') || part.EndsWith(' ') ||
                    part.IndexOfAny(new[] { '\\', ':', '"', '<', '>', '|', '?', '*' }) >= 0 ||
                    Array.Exists(part.ToCharArray(), char.IsControl)) throw new InvalidDataException("Invalid save ZIP path");
                prefix = i == 0 ? part : prefix + "/" + part;
                bool isFolder = i < parts.Length - 1 || directory;
                string key = prefix.Normalize(NormalizationForm.FormC);
                if (_paths.TryGetValue(key, out var earlier) && earlier != (prefix, isFolder))
                    throw new InvalidDataException("Conflicting save ZIP paths");
                _paths[key] = (prefix, isFolder);
            }
            return relative;
        }
    }
}
