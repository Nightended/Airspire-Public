using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

// A finished pack is usable only if its source/recipe marker, size, digest,
// directory and entry layouts agree. No cache path or metadata becomes a PCK
// mount path without validation.
internal static class OverlayCache
{
    internal static Dictionary<string,(long Offset,int Size)> Index(Stream pack, IReadOnlyCollection<string> expected)
    {
        using var reader = new BinaryReader(pack,Encoding.UTF8,leaveOpen:true);
        pack.Position=0;
        if (reader.ReadUInt32()!=0x43504447 || reader.ReadUInt32()!=3 ||
            reader.ReadUInt32()!=4 || reader.ReadUInt32()!=5 || reader.ReadUInt32()!=1 ||
            reader.ReadUInt32()!=2)
            throw new InvalidDataException("Overlay version");
        long start=reader.ReadInt64(), index=reader.ReadInt64();
        if (start<112 || start>index || index>pack.Length-4)
            throw new InvalidDataException("Overlay bounds");
        pack.Position=index;
        int count=reader.ReadInt32();
        if (count!=expected.Count) throw new InvalidDataException("Overlay entry count");
        var wanted=new HashSet<string>(expected,StringComparer.Ordinal);
        var entries=new Dictionary<string,(long Offset,int Size)>(StringComparer.Ordinal);
        var ranges=new List<(long Offset,int Size)>(count);
        for (int i=0;i<count;i++)
        {
            int length=reader.ReadInt32();
            if (length<1 || length>1024 || length%4!=0 || pack.Position+length+36>pack.Length)
                throw new InvalidDataException("Overlay path");
            var raw=reader.ReadBytes(length);
            string name="res://"+new UTF8Encoding(false,true).GetString(raw).TrimEnd('\0');
            long relative=reader.ReadInt64(), size=reader.ReadInt64();
            reader.ReadBytes(16); // per-entry MD5 is covered by the pack SHA-256
            if (reader.ReadUInt32()!=0 || relative<0 || relative>index-start ||
                size<=0 || size>int.MaxValue || size>index-start-relative || !wanted.Remove(name))
                throw new InvalidDataException("Overlay unexpected entry");
            var location=(start+relative,(int)size);
            entries.Add(name,location);
            ranges.Add(location);
        }
        if (pack.Position!=pack.Length || wanted.Count!=0) throw new InvalidDataException("Overlay directory");
        ranges.Sort((a,b)=>a.Offset.CompareTo(b.Offset));
        long last=start;
        foreach (var range in ranges)
        {
            if (range.Offset<last) throw new InvalidDataException("Overlay overlapping entries");
            last=range.Offset+range.Size;
        }
        return entries;
    }

    private static string Stamp(string key, long length, string digest) => key+"\n"+length+"\n"+digest+"\n";

    private static string Digest(Stream pack)
    {
        pack.Position=0;
        return Convert.ToHexString(SHA256.HashData(pack));
    }

    private static void Regular(string path)
    {
        if ((File.GetAttributes(path)&(FileAttributes.ReparsePoint|FileAttributes.Directory|FileAttributes.Device))!=0)
            throw new InvalidDataException("Overlay file type");
    }

    internal static void ClearTextures(string userRoot)
    {
        string directory = Path.Combine(userRoot, "airspire-overlay-cache");
        if (!Directory.Exists(directory)) return;
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Overlay cache link");
        string pack = Path.Combine(directory, "textures.pck");
        string[] files = { pack + ".stamp", pack, pack + ".partial", pack + ".stamp.partial" };
        foreach (string path in files)
            if (File.Exists(path) || Directory.Exists(path)) Regular(path);
        foreach (string path in files) RemovePartial(path);
    }

    internal static void RemovePartial(string path)
    {
        if (!File.Exists(path)) return;
        Regular(path);
        File.Delete(path);
    }

    internal static bool TryRead(string path, string key, Action<Stream> validate, out string reason)
    {
        string marker=path+".stamp";
        if (!File.Exists(path) || !File.Exists(marker))
        {
            reason="missing";
            return false;
        }
        try
        {
            Regular(path);
            Regular(marker);
            if (new FileInfo(marker).Length>4096) throw new InvalidDataException("Overlay marker size");
            using var pack=File.OpenRead(path);
            // Skip the expensive hash when the recipe or file size has changed.
            string[] lines=File.ReadAllLines(marker);
            if (lines.Length!=3 || lines[0]!=key || !long.TryParse(lines[1],out long length) || length!=pack.Length)
            {
                reason="recipe-or-size";
                return false;
            }
            if (lines[2]!=Digest(pack))
            {
                reason="digest";
                return false;
            }
            validate(pack);
            reason="verified";
            return true;
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException ||
            e is InvalidDataException || e is DecoderFallbackException)
        {
            reason=e.GetType().Name;
            return false;
        }
    }

    // The incomplete file and marker are siblings of their final names. Publish
    // the marker last so a stopped write always becomes a cache miss.
    internal static void Publish(string partial, string path, string key, Action<Stream> validate, bool cacheable)
    {
        string marker=path+".stamp", pending=marker+".partial";
        Regular(partial);
        string record;
        using (var pack=new FileStream(partial,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
        {
            pack.Flush(true);
            validate(pack);
            record=Stamp(key,pack.Length,Digest(pack));
        }
        if (File.Exists(path)) Regular(path);
        if (File.Exists(marker)) Regular(marker);
        if (File.Exists(pending)) Regular(pending);
        try
        {
            if (cacheable)
            {
                using var file=new FileStream(pending,FileMode.Create,FileAccess.Write,FileShare.None);
                file.Write(Encoding.UTF8.GetBytes(record));
                file.Flush(true);
            }
            File.Move(partial,path,true);
            if (cacheable) File.Move(pending,marker,true);
            else File.Delete(marker);
        }
        finally { File.Delete(pending); }
    }
}
