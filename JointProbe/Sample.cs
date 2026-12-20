using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

// The only input is one build-pinned lab archive in the app's own Documents folder.
internal static class Sample
{
    internal const string Name = "AirspireLab.zip";
    internal static byte[] Read(string documents, int input, bool pair)
    {
        if (input != 8 && input != 9) throw new InvalidDataException("INPUT");
        using var f = File.OpenRead(Path.Combine(documents, Name));
        return Decode(f, input, pair);
    }

    // Exercise the same decoder in memory. No changes to user files or the pinned digest.
    internal static void CheckGuards(string documents, int input)
    {
        using var source = File.OpenRead(Path.Combine(documents, Name));
        if (source.Length is < 3 or > 131072) throw new InvalidDataException("SIZE");
        byte[] good = new byte[(int)source.Length];
        source.ReadExactly(good);
        void Reject(byte[] test, string reason)
        {
            using var bad = new MemoryStream(test, false);
            try { Decode(bad, input, true); }
            catch (InvalidDataException ex) when (ex.Message == reason) { return; }
            throw new InvalidDataException("GUARD " + reason);
        }
        Reject(Array.Empty<byte>(), "SIZE");
        Reject(new byte[131073], "SIZE");
        Reject(good[..^1], "SHA256");
        good[0] ^= 1;
        Reject(good, "SHA256");
        good[0] ^= 1;
        using var restored = new MemoryStream(good, false);
        Decode(restored, input, true);
    }

    private static byte[] Decode(Stream f, int input, bool pair)
    {
        if (f.Length < 1 || f.Length > 131072) throw new InvalidDataException("SIZE");
        var data = new byte[(int)f.Length];
        f.ReadExactly(data);
        if (f.ReadByte() != -1 ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(data), Convert.FromHexString(Lab.Hash)))
            throw new InvalidDataException("SHA256");
        using var zip = new ZipArchive(new MemoryStream(data, false), ZipArchiveMode.Read);
        if (zip.Entries.Count != 3) throw new InvalidDataException("COUNT");
        var entry = zip.GetEntry(pair ? PinnedLoader.FileName : (input == 8 ? "A.pck" : "B.pck"));
        if (entry == null || entry.Length < 3 || entry.Length > 65536)
            throw new InvalidDataException("MEMBER");
        var bytes = new byte[(int)entry.Length];
        using var stream = entry.Open();
        stream.ReadExactly(bytes);
        return bytes;
    }
}
