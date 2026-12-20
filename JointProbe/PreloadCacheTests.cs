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
        Console.WriteLine("Overlay cache and preload queue controls passed");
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
        }
        finally { directory.Delete(true); }
    }

    private static void Queue()
    {
        var loader=MegaCrit.Sts2.Core.Nodes.NAssetLoader.Create();
        var common=new MegaCrit.Sts2.Core.Assets.AssetLoadingSession("Common",727,96);
        var player=new MegaCrit.Sts2.Core.Assets.AssetLoadingSession("characters=IRONCLAD",513,106);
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
