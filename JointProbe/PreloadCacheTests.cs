using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

internal static class PreloadCacheTests
{
    internal static void Run()
    {
        Cache();
        Queue();
        Priority();
        StartupPriority();
        Console.WriteLine("Overlay cache, preload queue and foreground priority controls passed");
    }

    private static void WritePack(string path,string name)
    {
        byte[] payload=Encoding.UTF8.GetBytes("fixture");
        byte[] raw=Encoding.UTF8.GetBytes(name);
        using var file=File.Create(path);
        using var writer=new BinaryWriter(file);
        foreach (int value in new[]{0x43504447,3,4,5,1,2}) writer.Write(value);
        writer.Write(128L);
        writer.Write(160L);
        file.Position=128;
        writer.Write(payload);
        file.Position=160;
        writer.Write(1);
        int length=(raw.Length+3)&~3;
        writer.Write(length);
        writer.Write(raw);
        writer.Write(new byte[length-raw.Length]);
        writer.Write(0L);
        writer.Write((long)payload.Length);
        writer.Write(MD5.HashData(payload));
        writer.Write(0);
    }

    private static void Cache()
    {
        var directory=Directory.CreateTempSubdirectory("airspire-overlay-test-");
        string path=Path.Combine(directory.FullName,"overlay.pck"), partial=path+".partial";
        string marker=path+".stamp";
        void Validate(Stream stream)
        {
            var data=OverlayCache.Index(stream,new[]{"res://scene.tscn"})["res://scene.tscn"];
            stream.Position=data.Offset;
            byte[] bytes=new byte[data.Size];
            stream.ReadExactly(bytes);
            if (Encoding.UTF8.GetString(bytes)!="fixture") throw new InvalidDataException("fixture changed");
        }
        bool Hit(string key) => OverlayCache.TryRead(path,key,Validate,out _);
        try
        {
            WritePack(partial,"scene.tscn");
            OverlayCache.Publish(partial,path,"recipe A",Validate,true);
            if (!Hit("recipe A") || Hit("recipe B") || File.Exists(partial)) throw new Exception("Overlay recipe");
            byte[] original=File.ReadAllBytes(path);
            byte[] altered=(byte[])original.Clone();
            altered[128]^=1;
            File.WriteAllBytes(path,altered);
            if (Hit("recipe A")) throw new Exception("Corrupt cached pack accepted");
            File.WriteAllBytes(path,original);
            File.Delete(marker);
            if (Hit("recipe A")) throw new Exception("Unmarked cached pack accepted");
            WritePack(partial,"unexpected.tscn");
            try
            {
                OverlayCache.Publish(partial,path,"recipe A",Validate,true);
                throw new Exception("Unexpected overlay entry published");
            }
            catch (InvalidDataException) { }
            if (!File.ReadAllBytes(path).SequenceEqual(original)) throw new Exception("Valid overlay replaced");
            File.Move(partial,path,true);
            using (var pack=File.OpenRead(path))
                File.WriteAllText(marker,"recipe A\n"+pack.Length+"\n"+Convert.ToHexString(SHA256.HashData(pack))+"\n");
            if (Hit("recipe A")) throw new Exception("Unauthorized overlay entry accepted despite digest");
            WritePack(partial,"scene.tscn");
            OverlayCache.Publish(partial,path,"recipe A",Validate,false);
            if (Hit("recipe A") || !File.Exists(path) || File.Exists(marker)) throw new Exception("Transient overlay marked cached");
            WritePack(partial,"scene.tscn");
            OverlayCache.Publish(partial,path,"recipe A",Validate,true);
            if (!Hit("recipe A")) throw new Exception("Overlay rebuild failed");
            var cache = directory.CreateSubdirectory("airspire-overlay-cache");
            string textures = Path.Combine(cache.FullName, "textures.pck");
            string scenes = Path.Combine(cache.FullName, "scenes.pck");
            File.WriteAllText(scenes, "keep");
            foreach (string suffix in new[] { "", ".stamp", ".partial", ".stamp.partial" })
                File.WriteAllText(textures + suffix, "generated");
            OverlayCache.ClearTextures(directory.FullName);
            OverlayCache.ClearTextures(directory.FullName);
            if (cache.GetFileSystemInfos().Length != 1 || File.ReadAllText(scenes) != "keep" || !Hit("recipe A"))
                throw new Exception("Texture cleanup scope");
        }
        finally { directory.Delete(true); }
    }

    private static void Queue()
    {
        var loader=MegaCrit.Sts2.Core.Nodes.NAssetLoader.Create();
        var common=new MegaCrit.Sts2.Core.Assets.AssetLoadingSession("Common",727,96);
        var player=new MegaCrit.Sts2.Core.Assets.AssetLoadingSession("Act",513,106);
        var shortSession=new MegaCrit.Sts2.Core.Assets.AssetLoadingSession("Short",1,0);
        var lines=new List<string>();
        long clock=0;
        var trace=PreloadTrace.Bind(typeof(PreloadCacheTests).Assembly,lines.Add,()=>1000,()=>2000,()=>clock);
        loader.Enqueue(common);
        loader.Enqueue(player);
        trace.Sample();
        clock=100;
        loader.Activate();
        trace.Sample();
        common.StartTwo();
        clock=1200;
        trace.Sample();
        common.Finish();
        loader.Activate();
        clock=1300;
        trace.Sample();
        loader.Enqueue(shortSession);
        clock=1400;
        trace.Sample();
        loader.RemoveWaiting();
        shortSession.Finish();
        clock=1500;
        trace.Sample();
        player.Finish();
        clock=1600;
        trace.Sample();
        clock=2700;
        trace.Sample();
        if (!lines.Any(l=>l.Contains("queued id=1 name=\"Common\"")) ||
            !lines.Any(l=>l.Contains("active id=1") && l.Contains("waitObservedMs=100")) ||
            !lines.Any(l=>l.Contains("progress id=1") && l.Contains("inFlight=2") && l.Contains("availableBytes=2000")) ||
            !lines.Any(l=>l.Contains("finished id=1") && l.Contains("completed=True")) ||
            !lines.Any(l=>l.Contains("active id=2") && l.Contains("waitObservedMs=1300")) ||
            !lines.Any(l=>l.Contains("finished-between-samples id=3") && l.Contains("activeObservedMs=-1")) ||
            lines.Count(l=>l.Contains("finished id=2"))!=1)
            throw new Exception("Unexpected queue trace: "+string.Join("\n",lines));
    }

    private static void Priority()
    {
        var loader=MegaCrit.Sts2.Core.Nodes.NAssetLoader.Create();
        var active=new MegaCrit.Sts2.Core.Assets.AssetLoadingSession("Common",6,3);
        var unrelated=new MegaCrit.Sts2.Core.Assets.AssetLoadingSession("MainMenuEssentials",2,1);
        var lines=new List<string>();
        long clock=0;
        bool resume=false;
        var trace=PreloadTrace.Bind(typeof(PreloadCacheTests).Assembly,lines.Add,()=>1000,()=>2000,()=>clock,
            ()=> { bool requested=resume; resume=false; return requested; });
        loader.Enqueue(active);
        loader.Activate();
        active.StartTwo();
        active.FinalizeOne();
        loader.Enqueue(unrelated);
        trace.Sample();
        if (active.Pending!=4 || active.VfxPending!=3 || unrelated.Pending!=2)
            throw new Exception("Background work changed without a foreground request");
        resume=true;
        clock=100;
        trace.Sample();
        if (active.Pending!=0 || active.VfxPending!=0 || active.InFlight!=1 || active.Finalizing!=1 ||
            active.IsCompleted || unrelated.Pending!=2 || unrelated.VfxPending!=1 ||
            !lines.Any(l=>l.Contains("Common yielded reason=continue ordinary=4 vfx=3 inFlight=1 finalizing=1")))
            throw new Exception("Resume did not yield only unissued Common requests");
        active.Finish();
        loader.Activate();
        unrelated.Finish();
        var vfxCommon=new MegaCrit.Sts2.Core.Assets.AssetLoadingSession("Common",0,4);
        var waitingCommon=new MegaCrit.Sts2.Core.Assets.AssetLoadingSession("Common",5,2);
        var player=new MegaCrit.Sts2.Core.Assets.AssetLoadingSession("characters=IRONCLAD",8,6);
        var laterCommon=new MegaCrit.Sts2.Core.Assets.AssetLoadingSession("Common",3,1);
        loader.Enqueue(vfxCommon);
        loader.Activate();
        vfxCommon.StartVfx();
        loader.Enqueue(waitingCommon);
        loader.Enqueue(player);
        loader.Enqueue(laterCommon);
        clock=200;
        trace.Sample();
        if (!vfxCommon.VfxActive || vfxCommon.VfxPending!=0 || vfxCommon.IsCompleted ||
            waitingCommon.Pending!=0 || waitingCommon.VfxPending!=0 || waitingCommon.IsCompleted ||
            player.Pending!=8 || player.VfxPending!=6 || laterCommon.Pending!=3 || laterCommon.VfxPending!=1 ||
            !lines.Any(l=>l.Contains("reason=foreground queued ordinary=0 vfx=3") && l.Contains("vfxActive=True")) ||
            !lines.Any(l=>l.Contains("reason=foreground queued ordinary=5 vfx=2")))
            throw new Exception("Queued foreground did not preserve requests and queue order");
        clock=300;
        trace.Sample();
        if (lines.Count(l=>l.Contains("Common yielded"))!=3) throw new Exception("Repeated priority mutation");
    }

    private static void StartupPriority()
    {
        var loader=MegaCrit.Sts2.Core.Nodes.NAssetLoader.Create();
        var initial=new MegaCrit.Sts2.Core.Assets.AssetLoadingSession("Common",6,3);
        var later=new MegaCrit.Sts2.Core.Assets.AssetLoadingSession("Common",5,2);
        var lines=new List<string>();
        long clock=0;
        var trace=PreloadTrace.Bind(typeof(PreloadCacheTests).Assembly,lines.Add,()=>1000,()=>2000,()=>clock);
        trace.DeferStartupCommon();
        loader.Enqueue(initial);
        loader.Activate();
        initial.StartTwo();
        trace.Sample();
        if (initial.Pending!=0 || initial.VfxPending!=0 || initial.InFlight!=2 || initial.IsCompleted ||
            !lines.Any(l=>l.Contains("Common yielded reason=startup saved run ordinary=4 vfx=3 inFlight=2")))
            throw new Exception("Startup Common did not yield safely");
        initial.Finish();
        loader.Enqueue(later);
        loader.Activate();
        clock=100;
        trace.Sample();
        if (later.Pending!=5 || later.VfxPending!=2 || lines.Count(l=>l.Contains("Common yielded"))!=1)
            throw new Exception("Startup deferral repeated on a later Common session");
    }
}

namespace MegaCrit.Sts2.Core.Assets
{
    internal sealed class AssetLoadingSession
    {
        private readonly string _name;
        private readonly Queue<string> _toLoad=new(), _loading=new(), _finalizing=new(), _vfxScenes=new();
        private bool _vfxLoading;
        private int _totalLoaded;
        public bool IsCompleted { get; private set; }
        internal int Pending=>_toLoad.Count;
        internal int InFlight=>_loading.Count;
        internal int Finalizing=>_finalizing.Count;
        internal int VfxPending=>_vfxScenes.Count;
        internal bool VfxActive=>_vfxLoading;
        internal AssetLoadingSession(string name,int count,int vfx)
        {
            _name=name;
            for (int i=0;i<count;i++) _toLoad.Enqueue(name);
            for (int i=0;i<vfx;i++) _vfxScenes.Enqueue(name);
        }
        internal void StartTwo()
        {
            _loading.Enqueue(_toLoad.Dequeue());
            _loading.Enqueue(_toLoad.Dequeue());
            _vfxLoading=false;
        }
        internal void FinalizeOne() => _finalizing.Enqueue(_loading.Dequeue());
        internal void StartVfx()
        {
            _vfxScenes.Dequeue();
            _vfxLoading=true;
        }
        internal void Finish()
        {
            _totalLoaded=_toLoad.Count+_loading.Count+_finalizing.Count+_vfxScenes.Count+(_vfxLoading?1:0);
            _toLoad.Clear(); _loading.Clear(); _finalizing.Clear(); _vfxScenes.Clear();
            IsCompleted=true;
        }
    }
}

namespace MegaCrit.Sts2.Core.Nodes
{
    internal sealed class NAssetLoader
    {
        private static NAssetLoader? _instance;
        private readonly ConcurrentQueue<Assets.AssetLoadingSession> _sessions=new();
        private Assets.AssetLoadingSession? _currentSession;
        internal static NAssetLoader Create() => _instance=new();
        internal void Enqueue(Assets.AssetLoadingSession session) => _sessions.Enqueue(session);
        internal void Activate() => _sessions.TryDequeue(out _currentSession);
        internal void RemoveWaiting() => _sessions.TryDequeue(out _);
    }
}
