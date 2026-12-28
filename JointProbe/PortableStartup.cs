using System.Collections.Generic;
using System.IO;
using System.Text;
using System;
using System.Security.Cryptography;

// The hashes identify compatibility profiles, not a trust decision. All other
// versions remain eligible for the ordinary synchronous loader.
internal sealed class PortableStartup
{
    // Only the serialization scan is shared. Keep normal dependency checks,
    // processor observation and Harmony ordering for these versions.
    internal static bool SavedScanAllowed(string id, byte[] image)
    {
        string expected = id switch
        {
            "JmcModLib" => "2483A7E1D3CD32D00E1670C5C3F82EBD3D9D17F9DEB0436A18498FF67D78945F",
            "QuickSL" => "74165C2EFDB5495094164A1D2461E4C049A6C20492B13D8ADA1BA72EDFC120C2",
            "sts2_lan_connect" => "5711C28F0B4EFA938A8D585DD91EC419EB46817B444F6CD72BD9E10C3F461599",
            _ => ""
        };
        return expected.Length == 0 ? Audited(id, image) : Convert.ToHexString(SHA256.HashData(image)) == expected;
    }

    internal static bool GroupedProfile(string[] ids) => ids is
        ["JmcModLib", "QuickSL"] or ["JmcModLib", "QuickSL", "sts2_lan_connect"] or
        ["JmcModLib", "sts2_lan_connect", "QuickSL"];

    internal static bool Audited(string id, byte[] image)
    {
        string expected = id switch
        {
            "BonModConfig" => "700910C42384B1DF3158BD2901CB9FFDC400D6BC4FD89FE21A32A4B25B6D75D0",
            "FreeLoadout" => "A679574B16FD288D1AA1CCEF68DF4DAC829CB6B68C083E3E299FAFF19334CBDF",
            _ => ""
        };
        return expected.Length != 0 && Convert.ToHexString(SHA256.HashData(image)) == expected;
    }

    // Only unique contiguous targets in the verified v0.115.0 initialization
    // loop. Never merge repeated Damage, LoseHpInternal or NGame._Input hooks.
    private static readonly int[][] Runs =
    {
        new[] { 0x5f36, 0x5fde, 0x1a6b, 0x1a6c, 0x7433, 0x73e8, 0x7418, 0x7434,
            0x743a, 0x824c, 0x8254, 0x8251, 0x8f58, 0x8f59 },
        new[] { 0x56fc, 0x56f6, 0x56f5, 0x570a, 0x570b, 0x194e, 0x194d, 0x194f,
            0x168b, 0x1068, 0x10b4, 0x19ad, 0x0f23 },
        new[] { 0x5a4c, 0x662a, 0x8ade, 0x8b50, 0x0dd1, 0x7f5f, 0x97e0, 0x8b53,
            0x9687, 0x1a37, 0x1a91, 0x1a94, 0x7bdf, 0x7f75, 0x8c42, 0x0d32,
            0x1586, 0x0d62, 0x1584, 0x19d5, 0x1a9c, 0x1a9d, 0x098b, 0x5893,
            0x1d51, 0x589d, 0x0dbd, 0x5486, 0x184c, 0x1d5f, 0x8c69 }
    };
    internal enum Step { Immediate, Queue, Commit, Mismatch }
    private int run, index;
    internal bool Pending => index != 0;

    internal Step Accept(int token)
    {
        if (run == Runs.Length) return Step.Immediate;
        var targets = Runs[run];
        if (token != (0x06000000 | targets[index]))
            return Pending ? Step.Mismatch : Step.Immediate;
        if (++index < targets.Length) return Step.Queue;
        index = 0;
        run++;
        return Step.Commit;
    }

    internal bool Stop()
    {
        bool flush = Pending;
        index = 0;
        run = Runs.Length;
        return flush;
    }
}


// Cache discovery data only. Never share process pointers, Harmony owners,
// generated IL, or already-granted access bits across launches.
internal sealed class PatchPlanCache
{
    private readonly string folder, path;
    private readonly byte[] key;
    private const int Limit = 1024 * 1024;
    internal PatchPlanCache(string root, string game, IEnumerable<(string Name, byte[] Image)> inputs)
    {
        folder = Path.Combine(root, "AirspirePatchPlans-v1");
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data, Encoding.UTF8, true);
        writer.Write("access-v5");
        writer.Write(game);
        foreach (var item in inputs)
        {
            writer.Write(item.Name);
            writer.Write(SHA256.HashData(item.Image));
        }
        key = SHA256.HashData(data.ToArray());
        path = Path.Combine(folder, Convert.ToHexString(key) + ".plan");
    }

    internal bool Load(HashSet<int> targets, Dictionary<(Guid, string), string> runs, int fields, int methods)
    {
        if (targets.Count != 0 || runs.Count != 0 || !File.Exists(path)) return false;
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length is < 72 or > Limit) return false;
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            int size = bytes.Length - 32;
            if (!bytes.AsSpan(0, 32).SequenceEqual(key) ||
                !SHA256.HashData(bytes.AsSpan(0, size)).AsSpan().SequenceEqual(bytes.AsSpan(size))) return false;
            using var input = new MemoryStream(bytes, 32, size - 32, false);
            using var reader = new BinaryReader(input, new UTF8Encoding(false, true));
            int Count()
            {
                int n = reader.ReadInt32();
                return n is >= 0 and <= 8192 ? n : throw new InvalidDataException();
            }
            var found = new HashSet<int>();
            var scenes = new Dictionary<(Guid, string), string>();
            for (int i = Count(); i > 0; i--)
            {
                int token = reader.ReadInt32();
                int limit = (token >> 24) switch { 4 => fields, 6 => methods, _ => 0 };
                int row = token & 0xffffff;
                if (row == 0 || row > limit || !found.Add(token)) return false;
            }
            for (int i = Count(); i > 0; i--)
                scenes.Add((new Guid(reader.ReadBytes(16)), reader.ReadString()), reader.ReadString());
            if (input.Position != input.Length) return false;
            targets.UnionWith(found);
            foreach (var pair in scenes) runs.Add(pair.Key, pair.Value);
            return true;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or FormatException) { return false; }
    }

    internal void Store(HashSet<int> targets, Dictionary<(Guid, string), string> runs)
    {
        if (targets.Count > 8192 || runs.Count > 8192) return;
        try
        {
            using var data = new MemoryStream();
            using var writer = new BinaryWriter(data, Encoding.UTF8, true);
            writer.Write(key);
            writer.Write(targets.Count);
            foreach (int token in targets) writer.Write(token);
            writer.Write(runs.Count);
            foreach (var pair in runs)
            {
                writer.Write(pair.Key.Item1.ToByteArray());
                writer.Write(pair.Key.Item2);
                writer.Write(pair.Value);
            }
            if (data.Length + 32 > Limit) return;
            writer.Write(SHA256.HashData(data.GetBuffer().AsSpan(0, (int)data.Length)));
            Directory.CreateDirectory(folder);
            string temp = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllBytes(temp, data.ToArray());
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
            var files = new DirectoryInfo(folder).GetFiles("*.plan");
            Array.Sort(files, (a,b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            for (int i = 8; i < files.Length; i++)
                if (files[i].Name.Length == 69 && files[i].Name != Path.GetFileName(path)) files[i].Delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
