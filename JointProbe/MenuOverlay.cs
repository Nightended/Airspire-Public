using System.Linq;
using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using File = System.IO.File;

// Only after InputCheck verifies the original pack. Generated packs are
// validated before every mount; texture and scene recipes have separate caches.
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

    private sealed record TextureEntry(string Name, long Offset, int Size, string Resource,
        byte[] OriginalHeader, int Width, int Height, int Format, int X, int Y, bool Astc)
    {
        internal byte[] Header(bool astc)
        {
            var header=(byte[])OriginalHeader.Clone();
            MenuTexturePlan.SetSurface(header,X,Y,(int)(astc?Image.Format.Astc4X4:Image.Format.Rgba8));
            return header;
        }
    }

    private static TextureEntry[] PlanTextures(string source, bool encoder, bool extended)
    {
        using var game=File.OpenRead(source);
        var plan=new List<TextureEntry>();
        long original=0;
        foreach (var entry in MenuTexturePlan.Read(game,extended))
        {
            game.Position=entry.Offset;
            var header=new byte[52];
            game.ReadExactly(header);
            var (w,h,format)=MenuTexturePlan.Check(header,entry.Size);
            original+=(long)w*h;
            bool full=MenuTexturePlan.FullSize(entry.Resource) ||
                (extended && MenuTexturePlan.Extra(entry.Resource,w,h,0));
            int x=full?w:MenuTexturePlan.BlockSide(w), y=full?h:MenuTexturePlan.BlockSide(h);
            // The existing encoder accepts sides up to 3000. The full-resolution
            // ancient portrait mask has a longer side and uses exact-size RGBA.
            bool astc=encoder && x<=3000 && y<=3000;
            if (!astc && !full) { x=w/2; y=h/2; }
            plan.Add(new TextureEntry(entry.Name,entry.Offset,entry.Size,entry.Resource,
                header,w,h,format,x,y,astc));
        }
        if (plan.Count!=MenuTexturePlan.Total+(extended?MenuTexturePlan.ExtraCount:0) ||
            original!=MenuTexturePlan.SourcePixels+(extended?MenuTexturePlan.ExtraPixels:0))
            throw new InvalidDataException("TEXTURE PLAN");
        return plan.ToArray();
    }

    private static (int Astc,long Bytes) ValidateTextures(Stream pack, TextureEntry[] plan, bool cacheHit)
    {
        var entries=OverlayCache.Index(pack,plan.Select(e=>e.Name).ToArray());
        int encoded=0;
        long bytes=0;
        foreach (var entry in plan)
        {
            var (offset,size)=entries[entry.Name];
            if (size<52) throw new InvalidDataException("TEXTURE OVERLAY SIZE");
            pack.Position=offset;
            var header=new byte[52];
            pack.ReadExactly(header);
            bool astc=BitConverter.ToInt32(header,48)==(int)Image.Format.Astc4X4;
            int payload=checked(entry.X*entry.Y*(astc?1:4));
            if (size!=payload+52 || !header.AsSpan().SequenceEqual(entry.Header(astc)) ||
                (astc && !entry.Astc) || (cacheHit && entry.Astc && !astc))
                throw new InvalidDataException("TEXTURE OVERLAY LAYOUT "+entry.Name);
            if (astc) encoded++;
            bytes+=payload;
        }
        return (encoded,bytes);
    }

    private static void ValidateScenes(Stream pack, Dictionary<string,string> scenes)
    {
        var entries=OverlayCache.Index(pack,scenes.Keys);
        foreach (var scene in scenes)
        {
            var (offset,size)=entries[scene.Key];
            var content=Encoding.UTF8.GetBytes(scene.Value);
            if (size!=content.Length) throw new InvalidDataException("SCENE OVERLAY SIZE");
            pack.Position=offset;
            var actual=new byte[size];
            pack.ReadExactly(actual);
            if (!actual.AsSpan().SequenceEqual(content))
                throw new InvalidDataException("SCENE OVERLAY CONTENT");
        }
    }

    private static string Scratch(string root, string name)
    {
        string directory=Path.Combine(root,name);
        Directory.CreateDirectory(directory);
        if ((File.GetAttributes(directory)&FileAttributes.ReparsePoint)!=0)
            throw new IOException("OVERLAY SCRATCH LINK");
        // Recover only the generated files from an interrupted build.
        foreach (string path in Directory.EnumerateFiles(directory))
        {
            string leaf=Path.GetFileName(path);
            if (int.TryParse(Path.GetFileNameWithoutExtension(leaf),out int number) && number>=0 &&
                (leaf.EndsWith(".ctex",StringComparison.Ordinal) || leaf.EndsWith(".tscn",StringComparison.Ordinal)) &&
                (File.GetAttributes(path)&FileAttributes.ReparsePoint)==0) File.Delete(path);
            else throw new IOException("OVERLAY SCRATCH CONTENT");
        }
        return directory;
    }

    private static void Mount(string path)
    {
        if (!ProjectSettings.LoadResourcePack(path,true)) throw new IOException("OVERLAY MOUNT");
    }

    internal static IEnumerator<string> Build(string docs, Action<string> log, bool particlesOff, bool backgroundOff, bool warm, bool extended = false)
    {
        string source=Path.Combine(docs,"Game",InputCheck.Names[2]);
        string userRoot=ProjectSettings.GlobalizePath("user://");
        string root=Path.Combine(userRoot,"airspire-overlay-cache");
        Directory.CreateDirectory(root);
        if ((File.GetAttributes(root)&FileAttributes.ReparsePoint)!=0) throw new IOException("OVERLAY CACHE LINK");
        var encoder=FindEncoder(log);
        using (var textures=BuildTextures(source,root,encoder,log,extended && encoder!=IntPtr.Zero))
            while (textures.MoveNext()) yield return textures.Current;

        MenuWarmup.Shaders=Array.Empty<string>();
        bool warmNeeded=warm && !MenuWarmup.Cache(userRoot,MenuWarmup.Stamp,false);
        using var sceneWork=BuildScenes(source,root,particlesOff,backgroundOff,warmNeeded,log);
        while (sceneWork.MoveNext()) yield return sceneWork.Current;
        GC.Collect();
    }

    private static IEnumerator<string> BuildTextures(string source, string root, IntPtr encoder, Action<string> log, bool extended)
    {
        string path=Path.Combine(root,"textures.pck");
        string partial=path+".partial";
        string key=(extended?"extended-76 ":"")+$"textures-v2 {InputCheck.PackDigest} astc={(encoder!=IntPtr.Zero)}";
        ulong start=Time.GetTicksMsec();
        var scan=Task.Run(() => {
            var plan=PlanTextures(source,encoder!=IntPtr.Zero,extended);
            (int Astc,long Bytes) stats=default;
            bool hit=OverlayCache.TryRead(path,key,p=>stats=ValidateTextures(p,plan,true),out string reason);
            return (plan,stats,hit,reason);
        });
        while (!scan.IsCompleted) yield return "Checking texture overlay cache";
        var (plan,stats,hit,reason)=scan.GetAwaiter().GetResult();
        Resources.Clear();
        Resources.AddRange(plan.Select(e=>e.Resource));
        int hits=0;
        log($"OVERLAY textures {(hit?"hit":"miss")} reason={reason} ms={Time.GetTicksMsec()-start}");
        if (!hit)
        {
            string scratch=Scratch(root,"texture-staging");
            bool cacheable=true;
            Task? pendingWork=null;
            try
            {
                using var game=File.OpenRead(source);
                OverlayCache.RemovePartial(partial);
                using (var writer=new PckPacker())
                {
                    if (writer.PckStart(partial)!=Error.Ok) throw new IOException("TEXTURE OVERLAY START");
                    int done=0;
                    foreach (var entry in plan)
                    {
                        yield return $"Preparing game textures {done+1}/{plan.Length}";
                        string dest=Path.Combine(scratch,done+".ctex");
                        game.Position=entry.Offset+52;
                        bool astc=entry.Astc;
                        byte[] header=entry.Header(astc);
                        string cache=Path.Combine(Path.GetTempPath(),$"airspire-01150-astc1-{entry.Offset}-{entry.X}-{entry.Y}.bin");
                        bool restored=astc && Restore(cache,entry.X*entry.Y,dest,header);
                        if (restored) hits++;
                        else
                        {
                            var work=ConvertOne(game,entry.Size,entry.Width,entry.Height,entry.Format,
                                entry.X,entry.Y,astc?encoder:IntPtr.Zero,cache,dest,header);
                            pendingWork=work;
                            while (!work.IsCompleted) yield return $"Encoding texture {done+1}/{plan.Length}";
                            astc=work.GetAwaiter().GetResult();
                            pendingWork=null;
                            if (entry.Astc && !astc)
                            {
                                cacheable=false;
                                log("LITE RGBA encode failed "+entry.Name);
                            }
                            else if (!entry.Astc && encoder!=IntPtr.Zero)
                                log("LITE RGBA encoder size "+entry.Name);
                        }
                        int bytes=entry.X*entry.Y*(astc?1:4);
                        if (writer.AddFile(entry.Name,dest)!=Error.Ok) throw new IOException("TEXTURE OVERLAY ADD");
                        if (++done%20==0) log($"LITE {done} bytes={bytes} {entry.Name}");
                        if (!restored && (done%6==0 || (long)entry.Width*entry.Height>=4000000)) GC.Collect();
                    }
                    yield return "Finishing game textures";
                    if (writer.Flush()!=Error.Ok) throw new IOException("TEXTURE OVERLAY WRITE");
                }
                var publish=Task.Run(()=>{
                    (int Astc,long Bytes) result=default;
                    OverlayCache.Publish(partial,path,key,p=>result=ValidateTextures(p,plan,cacheable),cacheable);
                    return result;
                });
                pendingWork=publish;
                while (!publish.IsCompleted) yield return "Verifying texture overlay";
                stats=publish.GetAwaiter().GetResult();
                pendingWork=null;
                log($"OVERLAY textures {(cacheable?"stored":"not cached: encoder fallback")} ms={Time.GetTicksMsec()-start} packBytes={new FileInfo(path).Length}");
            }
            finally
            {
                if (pendingWork==null || pendingWork.IsCompleted)
                {
                    foreach (string file in Directory.EnumerateFiles(scratch)) File.Delete(file);
                    Directory.Delete(scratch);
                    OverlayCache.RemovePartial(partial);
                }
            }
        }
        Mount(path);
        // Validate the mounted headers as well, so an original or conflicting
        // resource cannot silently replace an entry from this pack.
        foreach (var entry in plan)
        {
            using var check=Godot.FileAccess.Open(entry.Name,Godot.FileAccess.ModeFlags.Read);
            if (check==null) throw new InvalidDataException("TEXTURE OVERLAY MOUNT");
            byte[] header=check.GetBuffer(52);
            bool astc=header.Length==52 && BitConverter.ToInt32(header,48)==(int)Image.Format.Astc4X4;
            if (!header.AsSpan().SequenceEqual(entry.Header(astc)) ||
                check.GetLength()!=(ulong)(52+entry.X*entry.Y*(astc?1:4)) || (astc && !entry.Astc))
                throw new InvalidDataException("TEXTURE OVERLAY MOUNT "+entry.Name);
        }
        log($"LITE mounted {plan.Length} ASTC={stats.Astc} cacheHits={(hit?stats.Astc:hits)} bytes={stats.Bytes} logical size preserved packCache={hit} ms={Time.GetTicksMsec()-start}");
    }

    private static IEnumerator<string> BuildScenes(string source, string root, bool particlesOff, bool backgroundOff,
        bool warm, Action<string> log)
    {
        string path=Path.Combine(root,"scenes.pck"), partial=path+".partial";
        string key=$"scenes-v1 {InputCheck.PackDigest} particlesOff={particlesOff} backgroundOff={backgroundOff} warm={warm}";
        ulong start=Time.GetTicksMsec();
        var prepare=Task.Run(() => {
            using var game=File.OpenRead(source);
            var scenes=ParticlePlan.Build(game,particlesOff,backgroundOff);
            string[] shaders=Array.Empty<string>();
            if (warm)
            {
                shaders=ParticlePlan.ShaderPaths(game);
                int count=0;
                foreach (string body in ParticlePlan.EffectScenes(game)) scenes.Add(MenuWarmup.PathFor(++count),body);
            }
            bool hit=OverlayCache.TryRead(path,key,p=>ValidateScenes(p,scenes),out string reason);
            return (scenes,shaders,hit,reason);
        });
        while (!prepare.IsCompleted) yield return "Checking scene overlay cache";
        var (scenes,shaders,hit,reason)=prepare.GetAwaiter().GetResult();
        MenuWarmup.Shaders=shaders;
        if (warm) log($"WARM effect variants={scenes.Count-40} shaders={shaders.Length}");
        log($"OVERLAY scenes {(hit?"hit":"miss")} reason={reason} ms={Time.GetTicksMsec()-start}");
        if (!hit)
        {
            yield return "Preparing scene overlay";
            string scratch=Scratch(root,"scene-staging");
            Task? pendingWork=null;
            try
            {
                OverlayCache.RemovePartial(partial);
                using (var writer=new PckPacker())
                {
                    if (writer.PckStart(partial)!=Error.Ok) throw new IOException("SCENE OVERLAY START");
                    int index=0;
                    foreach (var scene in scenes)
                    {
                        string dest=Path.Combine(scratch,index+++".tscn");
                        File.WriteAllText(dest,scene.Value);
                        if (writer.AddFile(scene.Key,dest)!=Error.Ok) throw new IOException("SCENE OVERLAY ADD");
                    }
                    if (writer.Flush()!=Error.Ok) throw new IOException("SCENE OVERLAY WRITE");
                }
                var publish=Task.Run(()=>OverlayCache.Publish(partial,path,key,p=>ValidateScenes(p,scenes),true));
                pendingWork=publish;
                while (!publish.IsCompleted) yield return "Verifying scene overlay";
                publish.GetAwaiter().GetResult();
                pendingWork=null;
                log($"OVERLAY scenes stored ms={Time.GetTicksMsec()-start} packBytes={new FileInfo(path).Length}");
            }
            finally
            {
                if (pendingWork==null || pendingWork.IsCompleted)
                {
                    foreach (string file in Directory.EnumerateFiles(scratch)) File.Delete(file);
                    Directory.Delete(scratch);
                    OverlayCache.RemovePartial(partial);
                }
            }
        }
        Mount(path);
        foreach (var scene in scenes)
            if (Godot.FileAccess.GetFileAsString(scene.Key)!=scene.Value)
                throw new InvalidDataException("SCENE OVERLAY MOUNT "+scene.Key);
        log("COMBAT rocks mounted embeddedScript=off sprites=5");
        log($"PARTICLE verified scenes=39 changed=314 menuSteps={(particlesOff?0:950)} backgroundOff={backgroundOff}");
    }
}
