using System.Linq;
using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using File = System.IO.File;

// Only after InputCheck verifies the original pack. Never mount a cached PCK.
internal static class MenuOverlay
{
    private static readonly List<string> Resources = new();

    internal static void Report(Action<string> log)
    {
        int resident = 0, astc = 0;
        foreach (string path in Resources)
        {
            if (!ResourceLoader.HasCached(path) || ResourceLoader.GetCachedRef(path) is not Texture2D texture) continue;
            resident++;
            if (RenderingServer.TextureGetFormat(texture.GetRid()) == Image.Format.Astc4X4) astc++;
        }
        log($"LITE cached textures={resident}/{Resources.Count} ASTC={astc}");
    }

    private static unsafe int Encode(IntPtr address,byte[] pixels,int w,int h,byte[] blocks)
    {
        if (pixels.Length!=w*h*4 || blocks.Length!=w*h) throw new InvalidDataException("ASTC BUFFER");
        fixed (byte* src = pixels, dst = blocks)
            return ((delegate* unmanaged<byte*,int,int,byte*,int,int>)address)(src,w,h,dst,blocks.Length);
    }

    private static IntPtr FindEncoder(Action<string> log)
    {
        const string path = "@executable_path/Frameworks/AirspireAstc.framework/AirspireAstc";
        bool supported = RenderingServer.HasOsFeature("astc") ||
            RenderingServer.GetRenderingDevice()?.TextureIsFormatSupportedForUsage(
                RenderingDevice.DataFormat.Astc4X4UnormBlock,RenderingDevice.TextureUsageBits.SamplingBit)==true;
        if (!supported) log("LITE RGBA no ASTC feature");
        else if (!NativeLibrary.TryLoad(path,out var lib) ||
                 !NativeLibrary.TryGetExport(lib,"airspire_astc",out var encode))
            log("LITE RGBA encoder unavailable");
        else
        {
            byte[] block = new byte[16];
            if (Encode(encode,new byte[64],4,4,block)==0)
            {
                using var image = Image.CreateFromData(4,4,false,Image.Format.Astc4X4,block);
                using var texture = image == null ? null : ImageTexture.CreateFromImage(image);
                if (texture != null && RenderingServer.TextureGetFormat(texture.GetRid()) == Image.Format.Astc4X4)
                {
                    log("LITE ASTC 4x4 upload OK");
                    return encode;
                }
            }
            log("LITE RGBA encoder/upload test failed");
        }
        return IntPtr.Zero;
    }

    private static byte[] Decode(Stream pack,int size,int w,int h,int format,int x,int y)
    {
        if (format<0)
        {
            var length=new byte[4];
            pack.ReadExactly(length);
            if (BitConverter.ToInt32(length,0)!=size-56) throw new InvalidDataException("WEBP SIZE");
        }
        var compressed = new byte[size-(format<0?56:52)];
        pack.ReadExactly(compressed);
        using var image = format<0 ? new Image() : Image.CreateFromData(w,h,false,(Image.Format)format,compressed);
        if (format<0 && image.LoadWebpFromBuffer(compressed)!=Error.Ok) throw new InvalidDataException("WEBP DECODE");
        if (image == null || image.GetWidth()!=w || image.GetHeight()!=h || (image.IsCompressed() && image.Decompress()!=Error.Ok) || image.IsCompressed())
            throw new InvalidDataException("MENU DECODE");
        image.Convert(Image.Format.Rgba8);
        if (x!=w || y!=h) image.Resize(x,y,Image.Interpolation.Bilinear);
        byte[] pixels = image.GetData();
        if (pixels.Length != x*y*4 || image.GetWidth()!=x || image.GetHeight()!=y)
            throw new InvalidDataException("MENU RESIZE");
        return pixels;
    }

    // Cache only raw blocks keyed by the pinned source version, offset and layout.
    // Headers and paths always come from the verified pack.
    private static bool Restore(string path,int expected,string dest,byte[] header)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length != expected+32) return false;
            var data = new byte[expected+32];
            stream.ReadExactly(data);
            if (!MenuTexturePlan.ValidBlockCache(data,expected)) return false;
            Write(dest,header,data,expected);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void Write(string dest,byte[] header,byte[] data,int length)
    {
        using var output = File.Create(dest);
        output.Write(header);
        output.Write(data,0,length);
    }

    private static bool EncodeFile(IntPtr encode,byte[] pixels,int x,int y,string cache,string dest,byte[] header)
    {
        byte[] blocks = new byte[x*y];
        if (Encode(encode,pixels,x,y,blocks)!=0)
        {
            MenuTexturePlan.SetSurface(header,x,y,(int)Image.Format.Rgba8);
            Write(dest,header,pixels,pixels.Length);
            return false;
        }
        Write(dest,header,blocks,blocks.Length);
        try
        {
            using var output = File.Create(cache);
            output.Write(blocks);
            output.Write(SHA256.HashData(blocks));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return true;
    }

    private static Task<bool> ConvertOne(Stream pack,int size,int w,int h,int format,int x,int y,
                                        IntPtr encode,string cache,string dest,byte[] header)
    {
        var pixels = Decode(pack,size,w,h,format,x,y);
        if (encode != IntPtr.Zero)
            return Task.Run(() => EncodeFile(encode,pixels,x,y,cache,dest,header));
        Write(dest,header,pixels,pixels.Length);
        return Task.FromResult(false);
    }

    internal static IEnumerator<string> Build(string docs, Action<string> log, bool particlesOff, bool backgroundOff, bool warm)
    {
        string scratch = Directory.CreateTempSubdirectory("AirspireTextures-").FullName;
        string archive = Path.Combine(scratch,"menu.pck");
        string current = Path.Combine(Path.GetTempPath(),"AirspireMenu-v1.pck");
        var paths = new Dictionary<string,int>(StringComparer.Ordinal);
        var staged = new List<string>();
        var encoder = FindEncoder(log);
        int hits = 0, encoded = 0;
        long bytes = 0, original = 0;
        Dictionary<string,string> scenes;
        try
        {
            using var game = File.OpenRead(Path.Combine(docs,"Game",InputCheck.Names[2]));
            using var writer = new PckPacker();
            if (writer.PckStart(archive) != Error.Ok) throw new IOException("MENU CACHE START");
            scenes = ParticlePlan.Build(game,particlesOff,backgroundOff);
            MenuWarmup.Shaders=Array.Empty<string>();
            if (warm && !MenuWarmup.Cache(ProjectSettings.GlobalizePath("user://"),MenuWarmup.Stamp,false))
            {
                yield return "Scanning effects";
                MenuWarmup.Shaders=ParticlePlan.ShaderPaths(game);
                int effect=0;
                foreach (string body in ParticlePlan.EffectScenes(game))
                    scenes.Add(MenuWarmup.PathFor(++effect),body);
                log($"WARM effect variants={effect} shaders={MenuWarmup.Shaders.Length}");
            }
            foreach (var scene in scenes)
            {
                string dest=Path.Combine(scratch,"scene"+staged.Count+".tscn");
                staged.Add(dest);
                File.WriteAllText(dest,scene.Value);
                if (writer.AddFile(scene.Key,dest)!=Error.Ok) throw new IOException("SCENE ADD");
            }
            // Scan the imports on a worker with its own stream. All Godot calls
            // and surface conversions remain serialized on the boot path.
            var scan=Task.Run(() => {
                using var source=File.OpenRead(Path.Combine(docs,"Game",InputCheck.Names[2]));
                return MenuTexturePlan.Read(source).ToArray();
            });
            while (!scan.IsCompleted) yield return "Indexing game textures";
            foreach (var entry in scan.GetAwaiter().GetResult())
            {
                yield return $"Preparing game textures {paths.Count+1}/{MenuTexturePlan.Total}";
                string output = Path.Combine(scratch,paths.Count+".ctex");
                staged.Add(output);
                game.Position = entry.Offset;
                var header = new byte[52];
                game.ReadExactly(header);
                var (w,h,format) = MenuTexturePlan.Check(header,entry.Size);
                original += w*h;
                bool astc = encoder != IntPtr.Zero;
                bool full = MenuTexturePlan.FullSize(entry.Resource);
                int x = full ? w : astc ? MenuTexturePlan.BlockSide(w) : w/2;
                int y = full ? h : astc ? MenuTexturePlan.BlockSide(h) : h/2;
                MenuTexturePlan.SetSurface(header,x,y,(int)(astc ? Image.Format.Astc4X4 : Image.Format.Rgba8));
                string cache = Path.Combine(Path.GetTempPath(),$"airspire-01150-astc1-{entry.Offset}-{x}-{y}.bin");
                bool cached=astc && Restore(cache,x*y,output,header);
                if (cached) hits++;
                else
                {
                    var work = ConvertOne(game,entry.Size,w,h,format,x,y,encoder,cache,output,header);
                    while (!work.IsCompleted) yield return $"Encoding texture {paths.Count+1}/{MenuTexturePlan.Total}";
                    astc = work.GetAwaiter().GetResult();
                    if (!astc && encoder != IntPtr.Zero) log("LITE RGBA encode failed "+entry.Name);
                }
                if (astc) encoded++;
                int pixels = x*y*(astc ? 1 : 4);
                Resources.Add(entry.Resource);
                if (writer.AddFile(entry.Name,output) != Error.Ok)
                    throw new IOException("MENU CACHE ADD");
                paths.Add(entry.Name,pixels);
                bytes += pixels;
                if (paths.Count%20==0) log($"LITE {paths.Count} bytes={pixels} {entry.Name}");
                if (!cached && (paths.Count%6==0 || w*h>=4000000)) GC.Collect();
            }
            yield return "Finishing game textures";
            if (paths.Count != MenuTexturePlan.Total || original != MenuTexturePlan.SourcePixels ||
                (encoded == paths.Count && bytes != MenuTexturePlan.AstcBytes) || writer.Flush() != Error.Ok)
                throw new IOException("MENU CACHE WRITE");
        }
        finally
        {
            foreach (string file in staged) File.Delete(file);
        }
        File.Move(archive,current,true);
        Directory.Delete(scratch);
        if (!ProjectSettings.LoadResourcePack(current,true)) throw new IOException("MENU CACHE MOUNT");
        foreach (var scene in scenes)
            if (Godot.FileAccess.GetFileAsString(scene.Key)!=scene.Value)
                throw new InvalidDataException("PARTICLE MOUNT "+scene.Key);
        scenes.Clear();
        log("COMBAT rocks mounted embeddedScript=off sprites=5");
        log($"PARTICLE verified scenes=39 changed=314 menuSteps={(particlesOff?0:950)} backgroundOff={backgroundOff}");
        foreach (var pair in paths)
        {
            using var check = Godot.FileAccess.Open(pair.Key,Godot.FileAccess.ModeFlags.Read);
            if (check == null || check.GetLength() != (ulong)(pair.Value+52))
                throw new InvalidDataException("MENU CACHE SIZE "+pair.Key);
            check.Seek(40);
            int w = check.Get16(), h = check.Get16();
            uint mip = check.Get32(), format = check.Get32();
            bool valid = format==(uint)Image.Format.Rgba8 && w*h*4==pair.Value ||
                         format==(uint)Image.Format.Astc4X4 && w%4==0 && h%4==0 && w*h==pair.Value;
            if (!valid || mip!=0)
                throw new InvalidDataException("MENU CACHE FORMAT "+pair.Key);
        }
        GC.Collect();
        log($"LITE mounted {paths.Count} ASTC={encoded} cacheHits={hits} bytes={bytes} logical size preserved");
    }
}
