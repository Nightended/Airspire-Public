using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Godot;
using File = System.IO.File;

// A bounded combat and menu experiment. Godot owns the shader cache. The marker
// records evidence of a finished draw, never shader binaries or game files.
internal static class MenuWarmup
{
    internal static string PathFor(int index) => $"res://airspire_warm_{index}.tscn";

    static Dictionary<string,long> Evidence(string root)
    {
        var entries = new Dictionary<string,long>();
        foreach (string family in new[]{"CanvasShaderRD","ParticlesShaderRD"})
        {
            string dir = Path.Combine(root,"shader_cache",family);
            if (!Directory.Exists(dir)) continue;
            var opts = new EnumerationOptions { RecurseSubdirectories=true, MaxRecursionDepth=1,
                AttributesToSkip=FileAttributes.ReparsePoint };
            foreach (var file in new DirectoryInfo(dir).EnumerateFiles("*.metal.cache",opts))
                if (file.Length>0) entries[Path.GetRelativePath(root,file.FullName)] = file.Length;
        }
        return entries;
    }

    internal static bool Cache(string root, string key, bool write)
    {
        string marker = Path.Combine(root,"airspire-warm-v1.txt");
        try
        {
            var files = Evidence(root);
            if (!files.Keys.Any(k=>k.Contains("CanvasShaderRD")) ||
                files.Keys.Count(k=>k.Contains("ParticlesShaderRD"))<2) return false;
            if (write)
            {
                File.WriteAllLines(marker+".tmp",new[]{key}.Concat(files.Select(pair=>pair.Key+"|"+pair.Value)));
                File.Move(marker+".tmp",marker,true);
                return true;
            }
            if (!File.Exists(marker) || new FileInfo(marker).Length>1048576) return false;
            string[] lines = File.ReadAllLines(marker);
            if (lines.Length<4 || lines[0]!=key) return false;
            var seen = new HashSet<string>();
            foreach (string line in lines.Skip(1))
            {
                string[] parts=line.Split('|');
                if (parts.Length!=2 || !long.TryParse(parts[1],out long size) || size<=0 ||
                    !files.TryGetValue(parts[0],out long actual) || actual<size || !seen.Add(parts[0])) return false;
            }
            return seen.Any(k=>k.Contains("CanvasShaderRD")) && seen.Count(k=>k.Contains("ParticlesShaderRD"))>=2;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static string[] Shaders=Array.Empty<string>();
    const int ParticleBatch=4, ShaderBatch=6;

    static void Geometry(Node root, Material material,Texture2D white)
    {
        root.AddChild(new ColorRect { Size=new Vector2(16,16), Material=material });
        root.AddChild(new Sprite2D { Texture=white, Position=new Vector2(24,24), Scale=new Vector2(8,8), Material=material });
        root.AddChild(new NinePatchRect { Texture=white, Position=new Vector2(34,0), Size=new Vector2(16,16), Material=material });
        root.AddChild(new Polygon2D { Texture=white, Material=material, Polygon=new Vector2[]{
            new(32,32), new(48,32), new(48,48), new(32,48) } });
    }

    static void Show(Node root,GpuParticles2D emitter,Texture2D white)
    {
        emitter.Texture=white;
        emitter.Position=new Vector2(32,32);
        emitter.Emitting=true;
        root.AddChild(emitter);
    }

    static void BuiltIns(Node root,Texture2D white)
    {
        Geometry(root,null!,white);
        foreach (var blend in Enum.GetValues<CanvasItemMaterial.BlendModeEnum>())
        {
            foreach (var light in Enum.GetValues<CanvasItemMaterial.LightModeEnum>())
                Geometry(root,new CanvasItemMaterial { BlendMode=blend, LightMode=light },white);
            Show(root,new GpuParticles2D { Amount=1, ProcessMaterial=new ParticleProcessMaterial(),
                Material=new CanvasItemMaterial { BlendMode=blend, ParticlesAnimation=true } },white);
        }
    }

    internal static string Stamp => "01150-inventory-v1 "+OS.GetVersion()+" "+RenderingServer.GetVideoAdapterName();

    internal static IEnumerable<string> Run(Node host, Func<bool> pressure, Action<string> log)
    {
        string root = ProjectSettings.GlobalizePath("user://");
        string key = Stamp;
        if (Cache(root,key,false)) { log("WARM cache verified"); yield break; }
        ulong began=Time.GetTicksMsec();
        var view = new SubViewport { Size=new Vector2I(64,64), Disable3D=true,
            RenderTargetUpdateMode=SubViewport.UpdateMode.Always };
        host.GetTree().Root.AddChild(view);
        int draws=0;
        void Drawn() => System.Threading.Interlocked.Increment(ref draws);
        RenderingServer.FramePostDraw += Drawn;
        try
        {
            using var image=Image.CreateEmpty(2,2,false,Image.Format.Rgba8);
            image.Fill(Colors.White);
            using var white=ImageTexture.CreateFromImage(image);
            int particles=(ParticlePlan.EffectCount+ParticleBatch-1)/ParticleBatch;
            int total=particles+(Shaders.Length+ShaderBatch-1)/ShaderBatch+1;
            if (Shaders.Length!=102) { log("WARM missing inventory"); yield break; }
            for (int i=0;i<total;i++)
            {
                if (pressure()) { log("WARM stopped memory warning"); yield break; }
                yield return $"Preparing effects {i+1}/{total}";
                ulong started=Time.GetTicksMsec();
                string kind=i<particles?"particles":i==total-1?"builtin":"shaders";
                log($"WARM start batch={i} kind={kind}");
                var batch=new Node2D();
                view.AddChild(batch);
                if (i<particles)
                {
                    int end=Math.Min((i+1)*ParticleBatch,ParticlePlan.EffectCount);
                    for (int j=i*ParticleBatch;j<end;j++)
                    {
                        var scene=ResourceLoader.Load<PackedScene>(PathFor(j+1));
                        if (scene==null) { log("WARM missing particle "+j); yield break; }
                        Show(batch,scene.Instantiate<GpuParticles2D>(),white);
                    }
                }
                else if (i==total-1) BuiltIns(batch,white);
                else
                {
                    int first=(i-particles)*ShaderBatch;
                    log($"WARM shaders batch={i} paths={string.Join(",",Shaders.Skip(first).Take(ShaderBatch))}");
                    for (int j=first;j<Math.Min(first+ShaderBatch,Shaders.Length);j++)
                    {
                        var shader=ResourceLoader.Load<Shader>(Shaders[j]);
                        if (shader==null) { log("WARM missing "+Shaders[j]); yield break; }
                        var material=new ShaderMaterial { Shader=shader };
                        if (shader.GetMode()==Shader.Mode.Particles)
                            Show(batch,new GpuParticles2D {Amount=1, ProcessMaterial=material},white);
                        else if (shader.GetMode()==Shader.Mode.CanvasItem) Geometry(batch,material,white);
                        else { log("WARM unsupported "+Shaders[j]); yield break; }
                    }
                }
                int start=System.Threading.Volatile.Read(ref draws);
                for (int f=0; f<3; f++) yield return $"Drawing effects {i+1}/{total}";
                batch.QueueFree();
                yield return "Releasing effects";
                if (System.Threading.Volatile.Read(ref draws)==start) { log("WARM no draw"); yield break; }
                log($"WARM complete batch={i} ms={Time.GetTicksMsec()-started} draws={System.Threading.Volatile.Read(ref draws)-start}");
            }
            if (pressure()) { log("WARM stopped memory warning"); yield break; }
            log(Cache(root,key,true) ? "WARM recorded" : "WARM done without marker");
            log($"WARM total ms={Time.GetTicksMsec()-began} batches={total}");
        }
        finally
        {
            RenderingServer.FramePostDraw -= Drawn;
            view.QueueFree();
        }
    }
}
