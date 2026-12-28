using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

// Only the launcher writes local presets. The archive name contains the manifest
// ID and verified SHA-256 of the whole package (including the assembly). No ZIP
// sidecar can declare an action. A local seal cannot sandbox an executing DLL.
internal static class ModCompatibility
{
    private const string Revision = "local-v1";
    private const string Report = "Airspire-mod-check.tsv";
    private static readonly string[] Actions = { "auto", "sync", "models", "scene" };
    private static readonly Regex Identifier = new(@"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,62}\z");

    private static string Read(string path, int limit)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return "";
        if (info.Length > limit || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Invalid local Mod data.");
        return File.ReadAllText(path);
    }

    private static void Save(string path, string text)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(tmp, text);
            File.Move(tmp, path, true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    // The launch journal records attempts, not edits (including an explicit
    // all-off). Import the old journal only until the first saved preference.
    internal static void SaveSelection(string root, IEnumerable<string> names) =>
        Save(Path.Combine(root, "Airspire-enabled-mods.txt"), string.Join("\n", names));

    internal static string[] LoadSelection(string root, bool allowPair)
    {
        string path = Path.Combine(root, "Airspire-enabled-mods.txt");
        if (!File.Exists(path)) path = Path.Combine(root, "Airspire-last-mod-start.txt.selection");
        var names = Read(path, 32768).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (names.Length == 0) return names;
        var installed = new HashSet<string>(LocalMods.Installed(root), StringComparer.Ordinal);
        installed.UnionWith(DllModAudit.PortableInstalled(root));
        if (allowPair && File.Exists(DllModAudit.PairPath(root)))
        {
            installed.Add("BaseLib");
            installed.Add(DllModAudit.PairName);
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in names)
        {
            string key = name is "BaseLib" or DllModAudit.PairName ? "BaseLib" :
                DllModAudit.IsPortable(name) ? DllModAudit.PortableId(name) : name;
            if (!installed.Contains(name) || !seen.Add(key))
                throw new InvalidDataException("Some Mods are missing.");
        }
        return names;
    }

    private static string RulePath(string root, string name)
    {
        if (!DllModAudit.IsPortable(name)) throw new InvalidDataException("Invalid rule target.");
        return Path.Combine(root, "Airspire-rule-" + name[^68..^4]);
    }

    private static string Seal(string root, string name, string action, bool create)
    {
        string path = Path.Combine(root, "Airspire-local-rule.key");
        if (create && !File.Exists(path)) Save(path, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        string key = Read(path, 64);
        if (!Regex.IsMatch(key, @"\A[A-F0-9]{64}\z")) throw new InvalidDataException("Local rule key unavailable.");
        string scope = $"{Revision}|{InputCheck.GameVersion}|{DllModAudit.HarmonySha}|{name}|{action}";
        return action + ":" + Convert.ToHexString(HMACSHA256.HashData(Convert.FromHexString(key), Encoding.UTF8.GetBytes(scope)));
    }

    private static string Verify(string root, string name, string line)
    {
        string action = line.Split(':')[0];
        if (!Actions.Contains(action) || line != Seal(root, name, action, false))
            throw new InvalidDataException("Invalid or outdated local rule.");
        return action;
    }

    internal static string Rule(string root, string name)
    {
        try
        {
            var path = RulePath(root, name);
            if (!File.Exists(path)) return "auto";
            return Verify(root, name, Read(path, 256).Split('\n')[0]);
        }
        catch (InvalidDataException) { return "invalid"; }
    }

    internal static void Change(string root, string name, string action)
    {
        string path = RulePath(root, name);
        using var file = LocalMods.Open(Path.Combine(LocalMods.Store(root), name));
        if (Convert.ToHexString(SHA256.HashData(file)) != name[^68..^4])
            throw new InvalidDataException("DLL package changed. Import it again.");
        string prior = Rule(root, name);
        if (action == "undo")
        {
            string[] lines = Read(path, 256).Split('\n');
            if (lines.Length != 2) throw new InvalidDataException("No previous local rule.");
            action = Verify(root, name, lines[1]);
        }
        if (!Actions.Contains(action)) throw new InvalidDataException("Unknown local rule.");
        if (prior == action) return;
        if (prior == "invalid") prior = "auto";
        // One atomic replacement keeps the preset and its previous value together.
        Save(path, Seal(root, name, action, true) + "\n" + Seal(root, name, prior, false));
    }

    private sealed record Row(string Id, string Stage, string Issue, string Rule, string Detail);
    private static readonly string[] Stages = { "selection", "dependencies", "ready", "startup", "models", "scene", "patches", "menu" };
    private static readonly string[] Issues = { "ok", "pending", "dependency", "conflict", "api", "file", "failed", "blocked", "harmony", "rollback" };

    private static Row[] Rows(string root)
    {
        var rows = new List<Row>();
        foreach (string line in Read(Path.Combine(root, Report), 65536).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = line.Split('\t');
            if (p.Length != 5 || !Identifier.IsMatch(p[0]) || !Stages.Contains(p[1]) ||
                !Issues.Contains(p[2]) || !(Actions.Contains(p[3]) || p[3] == "invalid") ||
                p[4].Length > 512 || rows.Count >= 42) throw new InvalidDataException("Invalid compatibility report.");
            rows.Add(new Row(p[0], p[1], p[2], p[3], p[4]));
        }
        return rows.ToArray();
    }

    // Diagnostic I/O must not change whether a launch succeeds.
    private static void Update(string root, Func<IEnumerable<Row>> make)
    {
        try
        {
            var rows = make().ToArray();
            Save(Path.Combine(root, Report), string.Join("\n", rows.Select(r =>
                $"{r.Id}\t{r.Stage}\t{r.Issue}\t{r.Rule}\t{r.Detail}")));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
    }

    internal static void Begin(string root, bool library, bool quick, string[] files, IEnumerable<string>? textures = null)
    {
        Update(root, () => {
            var list = new List<Row>();
            if (library) list.Add(new("BaseLib", "selection", "pending", "auto", ""));
            if (quick) list.Add(new("QuickRestart", "selection", "pending", "auto", ""));
            foreach (var file in files.Where(DllModAudit.IsPortable))
                list.Add(new(DllModAudit.PortableId(file), "selection", "pending", Rule(root, file), ""));
            if (textures != null)
                foreach (var texture in textures)
                    if (Regex.IsMatch(texture, @"\A[a-z0-9][a-z0-9_-]{0,39}-[0-9A-F]{16}\.zip\z"))
                        list.Add(new("png_" + texture[..^21], "selection", "pending", "auto", ""));
            return list;
        });
    }

    internal static void ProtocolRollback(string root, string id) =>
        Update(root, () => Rows(root).Select(r => r.Id == id
            ? r with { Stage = "patches", Issue = "rollback", Detail = "" } : r));

    internal static void Advance(string root, string stage)
    {
        if (!Stages.Contains(stage)) return;
        Update(root, () => Rows(root).Select(r => r.Issue is "pending" or "ok"
            ? r with { Stage = stage, Issue = stage is "ready" or "menu" ? "ok" : "pending" } : r));
    }

    // Exceptions can cross the host/game assembly-load boundary. Keep attribution
    // on the original exception without relying on a shared custom exception type.
    internal static T ForMod<T>(string id, Func<T> read)
    {
        try { return read(); }
        catch (Exception ex)
        {
            ex.GetBaseException().Data["Airspire.ModOwner"] = id;
            throw;
        }
    }

    // Some initializers catch reflection failures and only log them. Accept a
    // bounded target ID, never propagate arbitrary log text into the report.
    internal static string? FailedRegistration(string line)
    {
        const string marker = "AttributeRouter failed while scanning [";
        int at = line.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return null;
        int start = at + marker.Length;
        int end = line.IndexOf(']', start, Math.Min(128, line.Length - start));
        if (end <= start) return null;
        string id = line[start..end].Split(' ')[0];
        return Identifier.IsMatch(id) ? id : null;
    }

    internal static void Fail(string root, Exception error, string? owner = null)
    {
        Exception cause = error.GetBaseException();
        owner ??= cause.Data["Airspire.ModOwner"] as string;
        string message = cause.Message;
        Update(root, () => {
            var rows = Rows(root);
            bool Owns(Row r) => owner != null ? owner == r.Id :
                message.StartsWith(r.Id + " ", StringComparison.Ordinal) || message.StartsWith(r.Id + ":", StringComparison.Ordinal) ||
                message.Contains("\n" + r.Id + " → ", StringComparison.Ordinal) ||
                message.StartsWith("Cyclic Mod dependency: " + r.Id, StringComparison.Ordinal) ||
                message.EndsWith("DLL: " + r.Id, StringComparison.Ordinal) ||
                message == "Duplicate Mod: " + r.Id ||
                (message.StartsWith("Duplicate Mod resource: ", StringComparison.Ordinal) &&
                    message["Duplicate Mod resource: ".Length..].Split(" / ")[0].Split(" + ").Contains(r.Id));
            bool identified = rows.Any(Owns);
            return rows.Select(r => {
                if (r.Issue == "blocked" && !Owns(r)) return r;
                if (r.Issue is not ("pending" or "ok" or "blocked")) return r;
                if (identified && !Owns(r)) return r with { Issue = "blocked" };
                string[] gaps = message.Split('\n').Where(s => s.StartsWith(r.Id + " → ", StringComparison.Ordinal))
                    .Select(s => s[(r.Id.Length + 3)..]).ToArray();
                bool trimmed = gaps.Any(s => s.Contains("(missing type ", StringComparison.Ordinal));
                string issue = trimmed || cause is MissingMemberException or TypeLoadException ? "api" :
                    cause is FileNotFoundException or DirectoryNotFoundException || message.Contains(InputCheck.DependenciesFile) ? "file" :
                    message.Contains("Harmony", StringComparison.OrdinalIgnoreCase) ? "harmony" :
                    message.Contains("Duplicate") || message.Contains("conflict") || message.Contains("Cyclic") ? "conflict" :
                    message.Contains("requires ") || message.Contains("dependency") || message.Contains(" → ") ? "dependency" :
                    message.Contains("package changed") ? "file" : "failed";
                string detail = issue switch
                {
                    "api" or "dependency" when gaps.Length > 0 => string.Join(", ", gaps),
                    "file" when cause is FileNotFoundException missing => Path.GetFileName(missing.FileName) ?? "",
                    "file" when message.Contains(InputCheck.DependenciesFile) => InputCheck.DependenciesFile,
                    "harmony" => "Airspire-Harmony.bin",
                    "api" or "dependency" or "conflict" => message,
                    _ => cause.GetType().Name
                };
                if (rows.Length > 1 && !identified) detail = "[group] " + detail;
                detail = Regex.Replace(detail, @"[\p{C}]", " ");
                return r with { Issue = issue, Detail = detail[..Math.Min(512, detail.Length)] };
            });
        });
    }

    internal static string Describe(string root, bool zh)
    {
        string[] stages = { "选择", "依赖检查", "预检通过", "初始化", "模型", "场景", "补丁", "主菜单" };
        string[] tips = zh
            ? new[] { "通过", "尚未完成", "补齐或更新依赖", "停用冲突项或回退版本", "缺少 API，核对游戏与模组版本",
                "补齐文件或重新导入", "关闭模组后逐个重试", "受同组错误影响", "更新桥接文件并重新验证 Harmony", "协议补丁已回退，请勿联机，核对模组和游戏版本" }
            : new[] { "OK", "Pending", "Install or update dependency", "Disable conflict or roll back", "Missing API, check versions",
                "Restore file or reimport", "Disable Mods and retry individually", "Blocked by another Mod", "Replace bridge and verify Harmony", "Protocol rolled back. Stay offline and check Mod/game versions" };
        return string.Join("\n", Rows(root).Select(r => r.Id + " · " + (zh ? stages[Array.IndexOf(Stages, r.Stage)] : r.Stage)
            + " · " + (zh ? r.Rule switch {
                "auto" => "自动", "models" => "等待模型", "scene" => "等待主菜单", "sync" => "同步", _ => "规则失效，已回退同步"
            } : r.Rule) + " · " + tips[Array.IndexOf(Issues, r.Issue)] + (r.Detail == "" ? "" : "\n" + r.Detail)));
    }

    internal static string Anonymous(string root)
    {
        try
        {
            var rows = Rows(root);
            if (rows.Length == 0) return "";
            return "slot\tstage\tissue\trule\n" + string.Join("\n", rows.Select((r, i) =>
                $"{i + 1}\t{r.Stage}\t{r.Issue}\t{r.Rule}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return ""; }
    }
}
