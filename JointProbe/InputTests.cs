using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

internal static class InputTests
{
    [AttributeUsage(AttributeTargets.Property)]
    private sealed class IndexMarker : Attribute { }

    private class IndexBase
    {
        [IndexMarker] public virtual int Inherited => 1;
        [IndexMarker] private int Hidden => 2;
        public int Unmarked => 3;
    }

    private sealed class IndexChild : IndexBase
    {
        public override int Inherited => 4;
        [IndexMarker] private int Hidden => 5;
    }

    private abstract class FixtureModel { }
    private sealed class SyntheticCard : FixtureModel
    {
        static SyntheticCard() => throw new Exception("Early static constructor");
    }
    private sealed class SyntheticPower : FixtureModel { }
    private sealed class InvalidModel : FixtureModel { public InvalidModel(int value) { } }

    private static Type[]? fixtureCache;

    private static void CheckModelRefresh()
    {
        var source = new[] { typeof(SyntheticCard), typeof(SyntheticPower) };
        var original = source.ToArray();
        var plan = new[] { typeof(SyntheticPower), typeof(SyntheticCard), typeof(string) };
        var field = typeof(InputTests).GetField(nameof(fixtureCache),
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var entries = new Dictionary<int, object>();
        ModelOrder.Registration Begin() => new(source, plan, field, entries, _ => { }, true);
        using (var session = Begin())
        {
            for (int i = 0; i < 3; i++)
            {
                fixtureCache = null;
                session.Check(false);
                fixtureCache = source.Concat(new[] { typeof(int), typeof(string) }).ToArray();
                if (!fixtureCache.Take(2).SequenceEqual(plan.Take(2))) throw new Exception("refresh order");
            }
            // Avoid running the synthetic card's throwing static constructor.
            if (source.Length != 2) throw new Exception("mod leaked into manifest");
        }
        if (!original.SequenceEqual(source) || fixtureCache != null) throw new Exception("model abort");
        source = new[] { typeof(string), typeof(int) };
        plan = new[] { typeof(int), typeof(string), typeof(SyntheticPower) };
        entries.Add(1, 1);
        entries.Add(2, "two");
        entries.Add(3, new SyntheticPower());
        using (var session = Begin())
        {
            fixtureCache = source.Concat(new[] { typeof(double), typeof(SyntheticPower) }).ToArray();
            session.Check(false);
            entries.Add(4, 4.0);
            session.Check(true);
            session.Check(true);
        }
        using (var session = Begin())
        {
            fixtureCache = null;
            session.Check(true);
        }
        entries.Remove(4);
        using (var session = Begin())
        {
            fixtureCache![0] = typeof(double);
            try { session.Check(true); throw new Exception("mutated plan accepted"); }
            catch (InvalidDataException) { }
        }
        foreach (var invalid in new[] { new[] { typeof(string), typeof(int), typeof(SyntheticPower) },
            new[] { typeof(int), typeof(string), typeof(int) }, new[] { typeof(int), typeof(string) } })
        {
            using var session = Begin();
            fixtureCache = invalid;
            try { session.Check(true); throw new Exception("bad cache accepted"); }
            catch (InvalidDataException) { }
            if (source[0] != typeof(string) || fixtureCache != null) throw new Exception("failed restore");
        }
    }

    private static void CheckModelDiscovery()
    {
        var candidates = new[] { typeof(string), typeof(FixtureModel), typeof(SyntheticPower),
            typeof(SyntheticCard), typeof(SyntheticPower) };
        var found = ModelOrder.Discover(typeof(FixtureModel), candidates);
        if (!found.SequenceEqual(new[] { typeof(SyntheticPower), typeof(SyntheticCard) }))
            throw new Exception("Unexpected model discovery order");
        try { ModelOrder.Discover(typeof(FixtureModel), new[] { typeof(InvalidModel) }); throw new Exception("Invalid constructor"); }
        catch (InvalidDataException) { }
        var db = new Dictionary<int, object> { [1] = new SyntheticPower() };
        ModelOrder.CheckRegistration(new[] { typeof(SyntheticPower) }, db);
        db[2] = new SyntheticPower();
        try { ModelOrder.CheckRegistration(found, db); throw new Exception("Unnoticed model collision"); }
        catch (InvalidDataException) { }
    }

    private static void CheckPlans(string root)
    {
        var a = ("a", new byte[] { 1 });
        var b = ("b", new byte[] { 2 });
        var plan = new PatchPlanCache(root, "game", new[] { a, b });
        var targets = new HashSet<int> { 0x06000001, 0x04000002 };
        var runs = new Dictionary<(Guid,string),string> { [(Guid.Empty,"Test")] = "Scene" };
        plan.Store(targets, runs);
        targets.Clear();
        runs.Clear();
        if (plan.Load(targets, runs, 1, 1) || targets.Count != 0 || runs.Count != 0)
            throw new Exception("Access plan row outside game metadata");
        if (new PatchPlanCache(root, "game", new[] { b, a }).Load(targets, runs, 2, 1) ||
            new PatchPlanCache(root, "changed", new[] { a, b }).Load(targets, runs, 2, 1) ||
            new PatchPlanCache(root, "game", new[] { a, ("b", new byte[] { 3 }) }).Load(targets, runs, 2, 1) ||
            !plan.Load(targets, runs, 2, 1) || !targets.SetEquals(new[] { 0x06000001, 0x04000002 }) || runs[(Guid.Empty,"Test")] != "Scene")
            throw new Exception("Patch cache isolation");
        var path = Directory.GetFiles(Path.Combine(root,"AirspirePatchPlans-v1"), "*.plan").Single();
        var bytes = File.ReadAllBytes(path);
        bytes[40] ^= 1;
        File.WriteAllBytes(path, bytes);
        targets.Clear();
        runs.Clear();
        if (plan.Load(targets, runs, 2, 1) || targets.Count != 0 || runs.Count != 0)
            throw new Exception("Corrupt patch plan");
        plan.Store(targets, runs);
        if (!plan.Load(targets, runs, 2, 1)) throw new Exception("Empty plan recovery");
    }

    private static void CheckPortableStartup()
    {
        if (PortableStartup.Audited("BonModConfig", Array.Empty<byte>()) ||
            PortableStartup.Audited("FreeLoadout", new byte[32]) ||
            PortableStartup.Audited("ThirdParty", new byte[32]))
            throw new Exception("Unknown payload eligible for compact startup");
        var order = new PortableStartup();
        if (order.Accept(0x06007af5) != PortableStartup.Step.Immediate ||
            order.Accept(0x06005f36) != PortableStartup.Step.Queue ||
            order.Accept(0x06005f36) != PortableStartup.Step.Mismatch ||
            !order.Stop() || order.Stop() || order.Accept(0x06005f36) != PortableStartup.Step.Immediate)
            throw new Exception("Unexpected patch must flush once and stay synchronous");
        order = new PortableStartup();
        foreach (int row in new[] { 0x5f36, 0x5fde, 0x1a6b, 0x1a6c, 0x7433, 0x73e8, 0x7418,
            0x7434, 0x743a, 0x824c, 0x8254, 0x8251, 0x8f58, 0x8f59 })
        {
            var step = order.Accept(0x06000000 | row);
            if (step != (row == 0x8f59 ? PortableStartup.Step.Commit : PortableStartup.Step.Queue))
                throw new Exception("Incorrect patch loop boundary");
        }
        if (order.Pending || order.Accept(0x06005f36) != PortableStartup.Step.Immediate ||
            order.Accept(0x060056fc) != PortableStartup.Step.Queue || !order.Stop())
            throw new Exception("Repeated patch or interrupted startup");
    }

    private static void CheckRooms()
    {
        if (DiagnosticZip.NetworkEvent("sts2_lan_connect server switch failed: App Transport Security") != "switch-ats" ||
            DiagnosticZip.NetworkEvent("sts2_lan_connect server switch failed: net_http_request_timedout, 10") != "switch-timeout" ||
            DiagnosticZip.NetworkEvent("sts2_lan_connect server switch failed: A TLS error") != "switch-tls" ||
            DiagnosticZip.NetworkEvent("sts2_lan_connect server switch failed: chat protocol version 1") != "switch-chat-protocol" ||
            DiagnosticZip.NetworkEvent("sts2_lan_connect join failed: version mismatch PRIVATE") != "join-version" ||
            DiagnosticZip.NetworkEvent("other join failed: version mismatch") != null)
            throw new Exception("LAN classification");
        var policy = new RoomPolicy();
        const long mb = RoomPolicy.MiB;
        foreach (var id in new[] { "JmcModLib", "QuickSL", "sts2_lan_connect", "unknown" })
            if (PortableStartup.SavedScanAllowed(id, new byte[32]))
                throw new Exception("Unverified saved scan");
        if (!PortableStartup.GroupedProfile(new[] { "JmcModLib", "QuickSL", "sts2_lan_connect" }) ||
            PortableStartup.GroupedProfile(new[] { "JmcModLib", "Other" }) ||
            PortableStartup.GroupedProfile(new[] { "QuickSL", "JmcModLib" }))
            throw new Exception("Wrong patch batch profile");
        if (!RoomPolicy.Constrained(3, 350*mb, 1500*mb) || RoomPolicy.Constrained(0, 350*mb, 1500*mb) || !RoomPolicy.Constrained(1, 350*mb, 1500*mb) ||
            RoomPolicy.Constrained(3, 350*mb, -1) || RoomPolicy.Constrained(3, 350*mb, 3000*mb) ||
            RoomPolicy.RenderTarget(1920,1440) != (1440,1080) ||
            RoomPolicy.RenderTarget(1920,1080) != (1440,810) ||
            RoomPolicy.RenderTarget(1280,720) != (1280,720)) throw new Exception("Render budget");
        if (RoomPolicy.TextureBytes(ulong.MaxValue) != -1 || RoomPolicy.TextureBytes(1024) != 1024 ||
            !policy.ScaleDown(1, 180*mb, true, false) || policy.ScaleDown(1, 90*mb, true, false) || policy.ScaleDown(2, 20*mb, true, false) ||
            !policy.ScaleDown(2, 310*mb, true, false) || policy.ScaleDown(2, 384*mb, true, false) ||
            RoomPolicy.RenderTarget(1920,1080,true) != (1152,648))
            throw new Exception("Late act render guard");
        var adaptive = new RoomPolicy();
        for (ulong i = 1; i <= 130; i++) adaptive.Frame(i*34000, true);
        adaptive.Frame(16000000, true);
        if (adaptive.SlowCombat || adaptive.ScaleDown(2, 300*mb, false, false)) throw new Exception("Transient slowdown");
        for (ulong i = 1; i <= 90; i++) adaptive.Frame(16000000+i*75000, true);
        if (!adaptive.ScaleDown(1, 450*mb, false, true) || adaptive.ScaleDown(1, 450*mb, false, false) ||
            adaptive.ScaleDown(2, -1, true, true)) throw new Exception("Idle scale decision");
        adaptive.ResetRun();
        if (adaptive.SlowCombat || !RoomPolicy.MayWarm(400*mb,-1,50,50) ||
            RoomPolicy.MayWarm(400*mb,424*mb,50,50) || RoomPolicy.MayWarm(500*mb,-1,49,50) ||
            RoomPolicy.MayWarm(-1,-1,50,50)) throw new Exception("Warm budget or reset");
        var sustained = new RoomPolicy();
        for (ulong i = 1; i <= 110; i++) sustained.Frame(i * 40000, true);
        if (sustained.SlowCombat) throw new Exception("Short combat dip");
        for (ulong i = 111; i <= 160; i++) sustained.Frame(i * 40000, true);
        if (!sustained.SlowCombat || sustained.ScaleDown(1, 400*mb, false, false))
            throw new Exception("Sustained combat budget");
        var travel = new RoomPolicy();
        travel.Observe(100, 112*mb, 126*mb, 2, true, false, false);
        travel.RoomExited(4000);
        if (travel.BetweenRooms(4050, 80*mb, 130*mb, false, false) != null ||
            travel.BetweenRooms(4200, 80*mb, 130*mb, true, false) != "exit" ||
            travel.BetweenRooms(4300, 80*mb, 130*mb, false, true) != null)
            throw new Exception("Missed exit or repeated collection");
        travel.Observe(6000, 90*mb, 122*mb, 3, true, false, false);
        travel.RoomExited(6200);
        if (travel.ExitPending(9900) || travel.BetweenRooms(15000, 70*mb, 130*mb, true, false) != null ||
            travel.BetweenRooms(15000, 70*mb, 130*mb, false, true) != "map")
            throw new Exception("Stale room signal or lost map fallback");
        travel.ResetRun();
        travel.Observe(1, 83*mb, 125*mb, 90, true, false, false);
        if (travel.CombatPressure(5000, 80*mb, 130*mb, true) ||
            travel.CombatPressure(35000, 62*mb, 141*mb, true) || !travel.ConfirmingIdle ||
            travel.CombatPressure(35160, 61*mb, 142*mb, false) || travel.ConfirmingIdle ||
            travel.CombatPressure(40000, 47*mb, 146*mb, true) ||
            !travel.CombatPressure(40160, 47*mb, 146*mb, true) ||
            travel.CombatPressure(40200, 30*mb, 158*mb, true) || travel.ConfirmingIdle)
            throw new Exception("Combat growth, idle confirmation or cooldown");
        travel.CombatPressure(52000, 22*mb, 161*mb, true);
        travel.Observe(52100, 23*mb, 123*mb, 91, false, false, false);
        if (travel.CombatPressure(52160, 23*mb, 143*mb, true) || travel.ConfirmingIdle ||
            travel.CombatPressure(60000, -1, 175*mb, true) || travel.ConfirmingIdle ||
            travel.CombatPressure(61000, 20*mb, 174*mb, true) ||
            travel.CombatPressure(63000, 15*mb, 175*mb, true))
            throw new Exception("Stale combat window");
        var events = new RoomPolicy();
        events.Observe(1, 25*mb, 120*mb, 3, true, false, false);
        if (events.EventPressure(2, 25*mb, 132*mb, false) || events.EventPressure(3, 100*mb, 132*mb, true) ||
            events.EventPressure(4, 25*mb, 122*mb, true) || !events.EventPressure(5, 25*mb, 132*mb, true) ||
            events.EventPressure(6, 25*mb, 148*mb, true)) throw new Exception("Event guard");
        var entry = new RoomPolicy();
        entry.QueueBoundary(10);
        if (entry.TakeBoundary(11, 30*mb, false) != RoomPolicy.EntryAction.None ||
            entry.TakeBoundary(12, 30*mb, true) != RoomPolicy.EntryAction.Collect ||
            entry.AfterCleanup(13, 20*mb)) throw new Exception("Entry safety");
        entry.QueueBoundary(20);
        if (entry.TakeBoundary(21, 30*mb, true) != RoomPolicy.EntryAction.Trim ||
            entry.TakeBoundary(22, 30*mb, true) != RoomPolicy.EntryAction.None) throw new Exception("Entry cooldown");
        entry.QueueBoundary(12000);
        if (entry.TakeBoundary(14001, 30*mb, true) != RoomPolicy.EntryAction.None) throw new Exception("Expired entry");
        foreach (long budget in new[] { -1, 200*mb })
        {
            entry.QueueBoundary(15000);
            if (entry.TakeBoundary(15001, budget, true) != RoomPolicy.EntryAction.None ||
                entry.TakeBoundary(15002, mb, true) != RoomPolicy.EntryAction.None)
                throw new Exception("Invalid entry budget");
        }
        var multi = new RoomPolicy();
        if (RoomPolicy.DeferAtlases(0, 1) || RoomPolicy.DeferAtlases(1, -1) ||
            RoomPolicy.DeferAtlases(2, 512*mb) || !RoomPolicy.DeferAtlases(1, 511*mb) ||
            new RoomPolicy().AtMenu(0, 1, 400*mb)) throw new Exception("Mod startup pressure");
        if (!new RoomPolicy().AtMenu(0, 1, 100*mb) || multi.AtMenu(0, 0, 100*mb) || multi.AtMenu(0, 3, -1) || multi.AtMenu(0, 3, 256*mb) ||
            !multi.AtMenu(1, 3, 180*mb) || multi.Observe(100, 180*mb, 0, 0, false, true, true, true) ||
            multi.Observe(11000, 180*mb, 0, 0, false, true, false, true) ||
            !multi.Observe(11001, 180*mb, 0, 0, false, true, true, true) ||
            multi.Observe(11002, 180*mb, 0, 0, false, true, true, true))
            throw new Exception("Multi-mod cleanup outside safe transition or cooldown");
        var restart = new RoomPolicy();
        if (restart.AfterCleanup(1, -1) || restart.AfterCleanup(2, 100*mb) ||
            !restart.AfterCleanup(3, 99*mb) || restart.AfterCleanup(100, 30*mb) ||
            restart.Observe(200, 10*mb, mb, 0, false, true, true) || !restart.AfterCleanup(30003, 40*mb))
            throw new Exception("Restart pressure or shared cooldown");
        if (!RoomPolicy.TurnStopped("[ERROR] Combat #11 turn loop died while its combat is in progress;") ||
            RoomPolicy.TurnStopped("ObjectDisposedException Godot.ShaderMaterial NTransition.FadeIn"))
            throw new Exception("Combat failure detection");
        if (policy.Observe(0, -1, mb, 0, false, false, false) || policy.Level != 0)
            throw new Exception("Unknown headroom");
        foreach (var (left, level) in new[] { (349,1), (199,2), (99,3), (49,4), (80,4), (82,3), (400,0) })
            if (policy.Observe(100, left*mb, mb, 0, false, true, false) || policy.Level != level)
                throw new Exception("Unsafe GC or pressure hysteresis");
        for (int i = 0; i < 4; i++) policy.Observe(200, 400*mb, mb, 0, true, false, false);
        if (!policy.Observe(300, 400*mb, mb, 0, false, true, true) ||
            policy.Observe(400, 20*mb, mb, 0, false, true, true))
            throw new Exception("Room interval or repeated collection");
        policy.Observe(500, 40*mb, mb, 0, true, false, false);
        if (policy.Observe(600, 40*mb, mb, 0, false, true, true) ||
            !policy.Observe(41000, 400*mb, 29*mb, 0, false, true, true))
            throw new Exception("GC cooldown or growth");
        policy.Observe(42000, 400*mb, 29*mb, 0, true, false, false);
        if (policy.Observe(80000, 400*mb, 60*mb, 1, false, true, true))
            throw new Exception("Redundant major collection");
    }

    private static void CheckSavedProperties()
    {
        using var stream = File.OpenRead(typeof(InputTests).Assembly.Location);
        using var pe = new PEReader(stream, PEStreamOptions.PrefetchMetadata);
        var reader = pe.GetMetadataReader();
        var names = SavedPropertyFilter.Names(reader, typeof(IndexMarker).MetadataToken, out int count);
        if (count != 3 || !names.SetEquals(new[] { "Inherited", "Hidden" }) ||
            !Attribute.IsDefined(typeof(IndexChild).GetProperty("Inherited")!, typeof(IndexMarker), true))
            throw new Exception("Saved property names must preserve inherited and non-public candidates");
        if (SavedPropertyFilter.Install(typeof(InputTests).Assembly, reader, _ => { }) != null)
            throw new Exception("Unknown game metadata enabled the saved property filter");
    }

    private static void CheckPortable(string documents)
    {
        string root = Directory.CreateDirectory(Path.Combine(documents, "dll-test")).FullName;
        BlobBuilder FakeDll(string id, Machine machine, params string[] references)
        {
            // Metadata only. Never execute a test package.
            var md = new MetadataBuilder();
            var name = md.GetOrAddString(id);
            var version = new Version(1, 0, 0, 0);
            md.AddModule(0, name, md.GetOrAddGuid(Guid.NewGuid()), default, default);
            md.AddAssembly(name, version, default, default, 0, 0);
            foreach (string dependency in references)
            {
                var reference = md.AddAssemblyReference(md.GetOrAddString(dependency), version, default, default, 0, default);
                if (dependency == "System.ObjectModel")
                    md.AddTypeReference(reference, md.GetOrAddString("System.Collections.Specialized"),
                        md.GetOrAddString("INotifyCollectionChanged"));
            }
            var pe = new ManagedPEBuilder(new PEHeaderBuilder(machine: machine,
                imageCharacteristics: Characteristics.Dll | Characteristics.ExecutableImage),
                new MetadataRootBuilder(md), new BlobBuilder(), strongNameSignatureSize: 0);
            var blob = new BlobBuilder();
            pe.Serialize(blob);
            return blob;
        }
        string Install(string id, string requires = "", Machine machine = Machine.I386)
        {
            var blob = FakeDll(id, machine, "sts2");
            string source = Path.Combine(root, id + ".zip");
            using (var zip = ZipFile.Open(source, ZipArchiveMode.Create))
            {
                using (var dll = zip.CreateEntry(id + "/" + id + ".dll").Open()) blob.WriteContentTo(dll);
                using var json = zip.CreateEntry(id + "/" + id + ".json").Open();
                System.Text.Json.JsonSerializer.Serialize(json, new { id, version = "1.0.0", has_dll = true,
                    has_pck = false, dependencies = requires.Split(',', StringSplitOptions.RemoveEmptyEntries) });
            }
            DllModAudit.InstallPortable(root, source);
            return DllModAudit.PortableInstalled(root).Single(n => DllModAudit.PortableId(n) == id);
        }
        void Reject(Action check)
        {
            try { check(); }
            catch (InvalidDataException) { return; }
            throw new Exception("Invalid DLL package or dependency accepted");
        }
        // Synthetic assembly metadata only. Never load user code to test import.
        string helperRoot = Directory.CreateDirectory(Path.Combine(root, "helpers")).FullName;
        string Helper(string id, string api = "PrivateApi", string actual = "PrivateApi", string? contract = null)
        {
            string path = Path.Combine(helperRoot, id + ".zip");
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                void Dll(string entry, BlobBuilder image)
                {
                    using var output = archive.CreateEntry(entry).Open();
                    image.WriteContentTo(output);
                }
                Dll(id + ".dll", FakeDll(id, Machine.I386, "sts2", api));
                Dll("libs/" + api + ".dll", FakeDll(actual, Machine.I386, "Support"));
                Dll("lib/Support.dll", FakeDll("Support", Machine.I386,
                    contract == null ? Array.Empty<string>() : new[] { contract }));
                using var json = archive.CreateEntry(id + ".json").Open();
                System.Text.Json.JsonSerializer.Serialize(json, new { id, version = "1.0", has_dll = true });
            }
            DllModAudit.InstallPortable(helperRoot, path);
            return DllModAudit.PortableInstalled(helperRoot).Single(n => DllModAudit.PortableId(n) == id);
        }
        var helpers = Helper("WithHelpers");
        var isolated = DllModAudit.ResolvePortable(helperRoot, new[] { helpers }, false, false, true);
        if (isolated.Single().Libraries?.Count != 2) throw new Exception("Private library chain lost");
        var gameOnly = new Dictionary<string, Version> { ["sts2"] = new Version(1,0,0,0) };
        var capabilities = new List<string>();
        DllModAudit.CheckRuntime(isolated, gameOnly, helperRoot, capabilities.Add);
        if (!capabilities.Any(line => line.Contains("id=WithHelpers helpers=2")))
            throw new Exception("Dependency capabilities missing");
        var module = isolated.Single();
        var tree = new DllModAudit.WorkingTree(helperRoot, module);
        if (!module.Libraries!.Keys.SequenceEqual(new[] { "Support", "PrivateApi" }))
            throw new Exception("Private DLL order");
        foreach (var (name, bytes) in module.Libraries)
        {
            string expected = Path.Combine(tree.Folder, name == "Support" ? "lib" : "libs", name + ".dll");
            if (tree.StageLibrary(module, name) != expected || !File.ReadAllBytes(expected).SequenceEqual(bytes))
                throw new Exception("Private DLL layout lost");
        }
        foreach (string bad in new[] { "../Support.dll", "lib/../Support.dll", "lib/Other.dll", @"lib\Support.dll" })
            Reject(() => tree.StageLibrary(module with { LibraryPaths = new() { ["Support"] = bad } }, "Support"));
        tree.Publish();
        if (gameOnly.Count != 1) throw new Exception("Private libraries escaped into the game inventory");
        Reject(() => Helper("Shadow", "System.Linq", "System.Linq"));
        Reject(() => Helper("Mismatch", "Alias"));
        var collision = Helper("Conflict");
        Reject(() => DllModAudit.ResolvePortable(helperRoot, new[] { helpers, collision }, false, false, true));
        Reject(() => DllModAudit.ResolvePortable(helperRoot, new[] { helpers }, false, false, true,
            new Dictionary<string, byte[]> { ["Support"] = Array.Empty<byte>() }));
        Reject(() => DllModAudit.ResolvePortable(helperRoot, new[] { "dll-QuickSL-" + new string('A',64) + ".zip" }, true, true, true));
        string dependentMod = Helper("Consumer", contract: "Provider");
        string provider = Install("Provider");
        DllModAudit.InstallPortable(helperRoot, Path.Combine(root, "Provider.zip"));
        DllModAudit.RemoveVersion(root, provider);
        var chain = DllModAudit.ResolvePortable(helperRoot, new[] { dependentMod, provider }, false, false, true);
        if (chain[0].Id != "Provider" || chain[1].Id != "Consumer") throw new Exception("Transitive Mod order");
        DllModAudit.CheckRuntime(chain, gameOnly, helperRoot);
        var sample = Install("Sample");
        ModCompatibility.SaveSelection(root, new[] { sample });
        if (!ModCompatibility.LoadSelection(root, false).SequenceEqual(new[] { sample }))
            throw new Exception("DLL selection lost");
        string source = Path.Combine(root, "Sample.zip");
        string variant = Path.Combine(root, "variant.zip");
        void Variant(params string[] paths)
        {
            File.Copy(source, variant, true);
            using var zip = ZipFile.Open(variant, ZipArchiveMode.Update);
            zip.GetEntry("Sample/Sample.json")!.Delete();
            void Add(string path, string value)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open());
                writer.Write(value);
            }
            const string manifest = "{\"id\":\"Sample\",\"name\":\"Sample title\",\"author\":\"Test author\",\"version\":\"1.0\",\"hasDll\":true,\"hasPck\":false}";
            Add("Sample/manifest.json", manifest);
            foreach (string path in paths) Add(path, path.EndsWith("other.json") ? manifest : "{\"id\":\"setting\"}");
        }
        Variant("Sample/BUILD_INFO.json", "Sample/config/en/menu.json", "Sample/LICENSE", "Sample/defaults.json");
        DllModAudit.InstallPortable(root, variant);
        var alternate = DllModAudit.PortableInstalled(root).Single(x => x != sample);
        if (DllModAudit.VersionLabel(root, alternate, out _, out _, out var title, out var author) != "1.0" ||
            title != "Sample title" || author != "Test author") throw new Exception("Mod card metadata");
        var runtime = DllModAudit.ResolvePortable(root, new[] { alternate }, false, false, true).Single();
        if (ModCompatibility.FailedRegistration("[ERROR] [JmcModLib v1.10.0] AttributeRouter failed while scanning [JmcModLib v1.10.0]") != "JmcModLib" ||
            ModCompatibility.FailedRegistration("AttributeRouter failed while scanning [../bad]") != null ||
            ModCompatibility.FailedRegistration("AttributeRouter failed while scanning [") != null ||
            ModCompatibility.FailedRegistration("ordinary reflection fallback") != null)
            throw new Exception("Mod registration failure attribution");
        DllModAudit.ProbeNotifications();
        string contractDir = Directory.CreateDirectory(Path.Combine(root, "contracts")).FullName;
        string contract = Path.Combine(contractDir, "System.ObjectModel.dll");
        File.WriteAllBytes(contract, FakeDll("System.ObjectModel", Machine.I386).ToArray());
        var consumer = runtime with { Image = FakeDll("Sample", Machine.I386, "System.ObjectModel").ToArray() };
        try
        {
            DllModAudit.CheckRuntime(new[] { consumer }, new Dictionary<string, Version>(), contractDir);
            throw new Exception("Trimmed collection contract accepted");
        }
        catch (InvalidDataException e) when (e.Message.Contains("Sample → System.ObjectModel (missing type System.Collections.Specialized.INotifyCollectionChanged)"))
        {
            ModCompatibility.Begin(root, true, false, new[] { alternate });
            ModCompatibility.Fail(root, e);
            ModCompatibility.Advance(root, "menu");
            string problem = ModCompatibility.Describe(root, false);
            if (!problem.Contains("Sample · selection · auto · Missing API") ||
                !problem.Contains("BaseLib · selection · auto · Blocked")) throw new Exception(problem);
        }
        File.Copy(typeof(System.Collections.Specialized.INotifyCollectionChanged).Assembly.Location, contract, true);
        DllModAudit.CheckRuntime(new[] { consumer }, new Dictionary<string, Version>(), contractDir);
        if (runtime.Sidecars?.Count != 4 || !runtime.Sidecars.ContainsKey("config/en/menu.json") ||
            !System.Text.Encoding.UTF8.GetString(runtime.Manifest).Contains("has_dll"))
            throw new Exception("Lost Mod metadata or sidecars");
        var emptyBundle = Directory.CreateDirectory(Path.Combine(root, "empty-bundle")).FullName;
        Reject(() => DllModAudit.CheckRuntime(new[] { runtime }, new Dictionary<string, Version>(), emptyBundle));
        Reject(() => DllModAudit.CheckRuntime(new[] { runtime },
            new Dictionary<string, Version> { ["sts2"] = new Version(0,9) }, emptyBundle));
        DllModAudit.CheckRuntime(new[] { runtime },
            new Dictionary<string, Version> { ["sts2"] = new Version(1,0,0,0) }, emptyBundle);
        Reject(() => DllModAudit.CheckRuntime(new[] { runtime, runtime },
            new Dictionary<string, Version> { ["sts2"] = new Version(1,0,0,0) }, emptyBundle));
        // Rules are local, version-bound and reversible. An interrupted write
        // and a copied or modified preset must never enable a manual phase.
        ModCompatibility.Change(root, alternate, "models");
        ModCompatibility.Change(root, alternate, "scene");
        if (DllModAudit.ResolvePortable(root, new[] { alternate }, false, false, true).Single().Rule != "scene" ||
            ModCompatibility.Rule(root, sample) != "auto") throw new Exception("Rule version isolation");
        ModCompatibility.Begin(root, true, false, new[] { alternate });
        ModCompatibility.ProtocolRollback(root, "Sample");
        ModCompatibility.Advance(root, "menu");
        string states = ModCompatibility.Anonymous(root);
        if (!states.Contains("1\tmenu\tok") || !states.Contains("2\tpatches\trollback"))
            throw new Exception("Menu obscured a protocol rollback or marked unrelated Mods failed");
        string sealedFile = Path.Combine(root, "Airspire-rule-" + alternate[^68..^4]);
        File.WriteAllText(sealedFile + ".partial", "sync");
        ModCompatibility.Change(root, alternate, "undo");
        if (ModCompatibility.Rule(root, alternate) != "models") throw new Exception("Rule rollback");
        Reject(() => ModCompatibility.Change(root, sample, "execute"));
        File.Copy(sealedFile, Path.Combine(root, "Airspire-rule-" + sample[^68..^4]));
        if (ModCompatibility.Rule(root, sample) != "invalid") throw new Exception("Transplanted rule");
        File.WriteAllText(sealedFile, File.ReadAllText(sealedFile).Replace("models:", "sync:"));
        if (ModCompatibility.Rule(root, alternate) != "invalid") throw new Exception("Tampered rule");
        ModCompatibility.Change(root, alternate, "undo");
        if (ModCompatibility.Rule(root, alternate) != "scene") throw new Exception("Recovery after corruption");
        ModCompatibility.Change(root, alternate, "auto");

        ModCompatibility.Begin(root, true, false, new[] { alternate });
        ModCompatibility.Advance(root, "dependencies");
        try { DllModAudit.CheckRuntime(new[] { runtime }, new Dictionary<string, Version>(), emptyBundle); }
        catch (InvalidDataException ex) { ModCompatibility.Fail(root, ex); }
        string summary = ModCompatibility.Describe(root, false);
        if (!summary.Contains("Sample · dependencies · auto · Install") || !summary.Contains("sts2 >=") ||
            !summary.Contains("BaseLib · dependencies · auto · Blocked")) throw new Exception("Failure attribution: " + summary);
        ModCompatibility.Begin(root, true, false, new[] { alternate });
        try { ModCompatibility.ForMod<int>("Sample", () => throw new FileNotFoundException("missing", "missing-api.dll")); }
        catch (FileNotFoundException e) { ModCompatibility.Fail(root, e); }
        if (!ModCompatibility.Describe(root, false).Contains("missing-api.dll") ||
            !ModCompatibility.Anonymous(root).Contains("blocked")) throw new Exception("Missing file attribution");
        ModCompatibility.Begin(root, false, false, new[] { alternate });
        ModCompatibility.Advance(root, "scene");
        ModCompatibility.Fail(root, new MissingMethodException("Missing PRIVATE_API token=PRIVATE"));
        if (!ModCompatibility.Describe(root, true).Contains("PRIVATE_API")) throw new Exception("Missing API detail");
        string diagnostic = DiagnosticZip.Export(emptyBundle, root, true);
        try
        {
            using var archive = ZipFile.OpenRead(diagnostic);
            using var reader = new StreamReader(archive.GetEntry("mods.tsv")!.Open());
            if (reader.ReadToEnd() != "slot\tstage\tissue\trule\n1\tscene\tapi\tauto")
                throw new Exception("Report exposed identity, free text or credentials");
        }
        finally { SaveZip.RemoveTemporaryZip(diagnostic); }
        File.WriteAllText(Path.Combine(root, "Airspire-mod-check.tsv"), "Sample\tPRIVATE\tok\tauto\t");
        if (ModCompatibility.Anonymous(root) != "") throw new Exception("Unknown diagnostic stage exported");

        var first = new DllModAudit.WorkingTree(root, runtime);
        first.Publish();
        File.WriteAllText(Path.Combine(first.Folder, "defaults.json"), "user");
        File.WriteAllText(Path.Combine(first.Folder, "local.cfg"), "generated");
        var interrupted = new DllModAudit.WorkingTree(root, runtime);
        File.WriteAllText(Path.Combine(interrupted.Folder, "defaults.json"), "partial");
        var update = DllModAudit.ResolvePortable(root, new[] { alternate }, false, false, true).Single();
        update.Sidecars!["defaults.json"] = "new"u8.ToArray();
        update.Sidecars["BUILD_INFO.json"] = "updated"u8.ToArray();
        var restored = new DllModAudit.WorkingTree(root, update);
        restored.Publish();
        if (File.ReadAllText(Path.Combine(restored.Folder, "defaults.json")) != "user" ||
            File.ReadAllText(Path.Combine(restored.Folder, "BUILD_INFO.json")) != "updated" ||
            File.ReadAllText(Path.Combine(restored.Folder, "local.cfg")) != "generated" ||
            DllModAudit.ResolvePortable(root, new[] { sample }, false, false, true).Length != 1)
            throw new Exception("Mod config migration or rollback failed");
        foreach (var path in new[] { "Sample/other.json", "Sample/../secret", "Sample/evil.dll",
            "Sample/data/evil.dylib", "Sample/AUX.txt", "Sample/Sample.json", "out.txt", "Sample/config/a.json" })
        {
            Variant("Sample/config/A.json", path);
            Reject(() => DllModAudit.InstallPortable(root, variant));
        }
        if (DllModAudit.PortableInstalled(root).Count() != 2) throw new Exception("Invalid import published");
        Reject(() => DllModAudit.RemoveVersion(root, "../" + sample));
        DllModAudit.RemoveVersion(root, alternate);
        if (DllModAudit.PortableInstalled(root).Single() != sample ||
            !File.Exists(Path.Combine(restored.Folder, "local.cfg"))) throw new Exception("Removal escaped selected version");
        var a = Install("Tools", "Library");
        var b = Install("Library", "BaseLib", Machine.Amd64);
        string batch = Path.Combine(root, "collection.zip");
        string batchRoot = Directory.CreateDirectory(Path.Combine(root, "collection")).FullName;
        void Collection(bool broken = false, bool duplicate = false)
        {
            File.Delete(batch);
            using var zip = ZipFile.Open(batch, ZipArchiveMode.Create);
            foreach (var id in new[] { "Tools", "Library" })
            {
                using var from = ZipFile.OpenRead(Path.Combine(root, (duplicate ? "Tools" : id) + ".zip"));
                foreach (var entry in from.Entries)
                {
                    if (broken && id == "Library" && entry.Name.EndsWith(".dll")) continue;
                    using var input = entry.Open();
                    using var output = zip.CreateEntry("组合/" + id + "/" + entry.Name).Open();
                    input.CopyTo(output);
                }
            }
        }
        string candidate = Path.Combine(batchRoot, "renamed.zip");
        Directory.CreateDirectory(batchRoot);
        using (var zip = ZipFile.Open(candidate, ZipArchiveMode.Create))
        {
            zip.CreateEntry("Card.json");
            zip.CreateEntry("Card.pck");
        }
        if (DllModAudit.DetectPackage(candidate) != DllModAudit.PackageKind.Texture) throw new Exception("Texture classification");
        using (var zip = ZipFile.Open(candidate, ZipArchiveMode.Update))
        {
            zip.CreateEntry("lib/BaseLib.json");
            zip.CreateEntry("lib/BaseLib.dll");
            zip.CreateEntry("quick/QuickRestart.json");
        }
        if (DllModAudit.DetectPackage(candidate) != DllModAudit.PackageKind.Pair) throw new Exception("Pair classification");
        Reject(() => DllModAudit.InstallPair(batchRoot, candidate));
        if (File.Exists(DllModAudit.PairPath(batchRoot))) throw new Exception("Invalid pair published");
        string mixed = Path.Combine(batchRoot, "mixed.zip");
        using (var zip = ZipFile.Open(mixed, ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(Path.Combine(root, "Tools.zip"), "AirspireMods-v1/Tools.zip");
            zip.CreateEntryFromFile(Path.Combine(root, "Library.zip"), "AirspireMods-v1/../Library.zip");
        }
        if (DllModAudit.DetectPackage(mixed) != DllModAudit.PackageKind.Bundle) throw new Exception("Mixed bundle detection");
        Reject(() => DllModAudit.InstallBundle(batchRoot, batchRoot, mixed, _ => { }));
        if (DllModAudit.PortableInstalled(batchRoot).Any() || Directory.EnumerateDirectories(batchRoot, ".bundle-*").Any())
            throw new Exception("Partial mixed bundle published");
        string wrapperRoot = Path.Combine(batchRoot, "wrapper-test");
        void Wrap(params (string Inner, string Path)[] members)
        {
            File.Delete(mixed);
            using var zip = ZipFile.Open(mixed, ZipArchiveMode.Create);
            foreach (var (inner, path) in members)
                if (inner.Length == 0) zip.CreateEntry(path);
                else zip.CreateEntryFromFile(Path.Combine(root, inner + ".zip"), path);
        }
        int ImportWrapper()
        {
            if (DllModAudit.DetectPackage(mixed) != DllModAudit.PackageKind.Bundle)
                throw new Exception("Wrapper routed to texture installer");
            return DllModAudit.InstallBundle(wrapperRoot, batchRoot, mixed, _ => { });
        }
        Wrap(("Sample", "Mod/Sample.zip"), ("Sample", "renamed.zip"));
        Reject(() => ImportWrapper());
        Wrap(("Sample", "Mod/Sample.zip"), ("Provider", "other/unknown.bin"));
        Reject(() => ImportWrapper());
        Wrap(("Sample", "Mod/Sample.zip"), ("Provider", "other/tool.exe"));
        Reject(() => ImportWrapper());
        if (DllModAudit.PortableInstalled(wrapperRoot).Any()) throw new Exception("Failed wrapper leaked files");
        Wrap(("Sample", "single.ZIP"));
        if (ImportWrapper() != 1) throw new Exception("Single wrapped package failed");
        foreach (var prefix in new[] { "", "Mod/", "AirspireMods-v1/", "我的 模组/组合包/" })
        {
            Wrap(("", "Mod/"), ("Sample", prefix + "包.ZIP"), ("Provider", prefix + "前置/包.zip"),
                ("Sample", "__MACOSX/._sample.zip"), ("", ".DS_Store"), ("", "使用说明.txt"));
            if (ImportWrapper() != 2 || DllModAudit.PortableInstalled(wrapperRoot).Count() != 2)
                throw new Exception("Wrapper layout or repeat import failed: " + prefix);
        }
        Collection(broken: true);
        Reject(() => DllModAudit.InstallPortable(batchRoot, batch));
        Collection(duplicate: true);
        Reject(() => DllModAudit.InstallPortable(batchRoot, batch));
        if (DllModAudit.PortableInstalled(batchRoot).Any()) throw new Exception("Partial bundle installed");
        Collection();
        if (DllModAudit.DetectPackage(batch) != DllModAudit.PackageKind.Portable) throw new Exception("DLL collection not detected");
        DllModAudit.InstallPortable(batchRoot, batch);
        DllModAudit.InstallPortable(batchRoot, batch);
        var imported = DllModAudit.PortableInstalled(batchRoot).Reverse().ToArray();
        var selected = DllModAudit.ResolvePortable(batchRoot, imported, true, false, true);
        if (imported.Length != 2 || selected[0].Id != "Library" || selected[1].Id != "Tools")
            throw new Exception("Bundle ordering or repeat import failed");
        Collection(broken: true);
        Reject(() => DllModAudit.InstallPortable(batchRoot, batch));
        if (!imported.SequenceEqual(DllModAudit.PortableInstalled(batchRoot).Reverse()) ||
            Directory.EnumerateFiles(LocalMods.Store(batchRoot), "*.tmp").Any())
            throw new Exception("Bundle failure changed prior installations");
        var pair = new[] { a, b };
        Reject(() => DllModAudit.ResolvePortable(root, pair, false, false, true));
        Reject(() => DllModAudit.ResolvePortable(root, new[] { a }, true, false, true));
        var sorted = DllModAudit.ResolvePortable(root, pair, true, false, true);
        using var image = new PEReader(new MemoryStream(sorted[0].Image));
        if (sorted[0].Id != "Library" || sorted[1].Id != "Tools" || sorted[0].Pack.Length != 0 ||
            image.PEHeaders.CoffHeader.Machine != Machine.Arm64 || LocalMods.Installed(root).Any())
            throw new Exception("DLL ordering, ARM64 launch copy or texture isolation");
        Reject(() => Install("0Harmony"));
        Reject(() => DllModAudit.ResolvePortable(root, Array.Empty<string>(), false, true, true));
        Reject(() => DllModAudit.ResolvePortable(root, pair, true, false, true,
            new Dictionary<string, byte[]> { ["library"] = Array.Empty<byte>() }));
        Reject(() => DllModAudit.ResolvePortable(root, new string[9], false, false, true));
        Reject(() => DllModAudit.ResolvePortable(root, new[] { a, a }, true, false, true));
        var cycle = new[] { Install("Left", "Right"), Install("Right", "Left") };
        Reject(() => DllModAudit.ResolvePortable(root, cycle, false, false, true));
        File.AppendAllText(Path.Combine(LocalMods.Store(root), b), "changed");
        Reject(() => ModCompatibility.Change(root, b, "sync"));
        Reject(() => DllModAudit.ResolvePortable(root, pair, true, false, true));
    }

    private static void CheckWorkshop(string documents)
    {
        var game = new Version(0, 115, 0);
        if (DllModAudit.SelectVariant(new[] { new Version(0,116,0), new Version(0,114,0), new Version(0,107,1) }, game)
            != new Version(0,114,0)) throw new Exception("Wrong compatibility target");
        void Reject(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new Exception("Invalid workshop package accepted");
        }
        Reject(() => DllModAudit.SelectVariant(new[] { new Version(0,116,0) }, game));
        string root = Directory.CreateDirectory(Path.Combine(documents, "workshop")).FullName;
        string source = Path.Combine(documents, "visual.zip");
        void Make(string resource, bool executable = false)
        {
            using var zip = ZipFile.Open(source, ZipArchiveMode.Create);
            using (var manifest = zip.CreateEntry("bundle/mod_manifest.json").Open())
                System.Text.Json.JsonSerializer.Serialize(manifest, new { id = "Theme", version = "1.0", has_dll = executable, has_pck = true });
            using var writer = new BinaryWriter(zip.CreateEntry("bundle/Theme.pck").Open());
            writer.Write(0x43504447);
            writer.Write(3); writer.Write(4); writer.Write(5); writer.Write(1); writer.Write(2);
            writer.Write(112L); writer.Write(116L); writer.Write(new byte[76]);
            string[] names = { "project.binary", "scenes/helper.gdc", "scenes/helper.gd.remap", resource };
            writer.Write(names.Length);
            foreach (string name in names)
            {
                var path = System.Text.Encoding.UTF8.GetBytes(name);
                int padded = (path.Length + 3) & ~3;
                writer.Write(padded); writer.Write(path); writer.Write(new byte[padded-path.Length]);
                writer.Write(0L); writer.Write(4L); writer.Write(new byte[20]);
            }
        }
        Make("images/card.png.import");
        var installed = LocalMods.Install(root, source, _ => { });
        LocalMods.CheckSelection(root, new() { installed });
        using (var zip = ZipFile.OpenRead(source))
        using (var output = new MemoryStream())
        {
            var mod = LocalMods.Read(zip, output);
            if (mod.Id != "theme" || mod.Paths is not ["images/card.png.import"] ||
                BitConverter.ToInt32(output.ToArray(), 116) != 1 || output.Length >= mod.PackLength)
                throw new Exception("Visual PCK index was not compacted");
        }
        foreach (string name in new[] { "../card.png", "mod.dll", "mod.gdextension", "script.cs.remap", "project.binary" })
        {
            File.Delete(source);
            Make(name);
            Reject(() => LocalMods.Install(root, source, _ => { }));
        }
        File.Delete(source);
        Make("images/card.png.import", true);
        Reject(() => LocalMods.Install(root, source, _ => { }));
        File.Delete(source);
        using (var zip = ZipFile.Open(source, ZipArchiveMode.Create))
        {
            using (var meta = zip.CreateEntry("mod_manifest.json").Open())
                meta.Write("{\"id\":\"STS2-RitsuLib\",\"has_dll\":true}"u8);
            using var descriptor = zip.CreateEntry("ritsulib-variants.manifest").Open();
            descriptor.Write("{}"u8);
        }
        Reject(() => DllModAudit.InstallPortable(root, source));
        if (DllModAudit.PortableInstalled(root).Any() || LocalMods.Installed(root).Count() != 1)
            throw new Exception("Failed import published an incomplete Mod");
    }

    private static void CheckLocalMods(string documents)
    {
        string root = Directory.CreateDirectory(Path.Combine(documents, "mod-test")).FullName;
        string source = Path.Combine(documents, "test-texture-mod.zip");
        const string manifest = "{\"schema\":1,\"id\":\"sample\",\"name\":\"Synthetic texture\",\"gameVersion\":\"v0.115.0\",\"requires\":[]}";
        const string target = "images/test.png";
        byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jG8sAAAAASUVORK5CYII=");
        void Make(string json, params string[] entries)
        {
            File.Delete(source);
            using var zip = ZipFile.Open(source, ZipArchiveMode.Create);
            using (var writer = new StreamWriter(zip.CreateEntry("mod.json").Open())) writer.Write(json);
            foreach (string entry in entries)
                using (var stream = zip.CreateEntry(entry).Open()) stream.Write(png);
        }
        void Validate(LocalMods.Manifest mod)
        {
            var texture = mod.Textures[0];
            if (mod.Id != "sample" || texture.File.FullName != target || texture.Width != 1 || texture.Height != 1)
                throw new InvalidDataException("Unexpected Mod fixture");
        }
        Make(manifest, target);
        string installed = LocalMods.Install(root, source, Validate);
        if (LocalMods.Install(root, source, Validate) != installed || !File.Exists(source))
            throw new Exception("Mod import did not preserve or deduplicate the source");
        string installedPath = LocalMods.InstalledPath(root, installed);
        string initial = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(installedPath)));

        void Reject(string json, params string[] entries)
        {
            Make(json, entries);
            try { LocalMods.Install(root, source, Validate); }
            catch (InvalidDataException)
            {
                var published = new List<string>(LocalMods.Installed(root));
                if (published.Count != 1 || published[0] != installed ||
                    Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(installedPath))) != initial ||
                    Directory.GetFiles(LocalMods.Store(root), ".import-*").Length != 0)
                    throw new Exception("Rejected Mod changed the installed packages");
                return;
            }
            throw new Exception("Invalid Mod imported");
        }
        Reject(manifest, "../images/test.png");
        Reject(manifest, target, "images/TEST.png");
        Reject(manifest, target, "images/script.gd");
        Reject(manifest.Replace("v0.115.0", "v0.116.0"), target);
        Reject(manifest.Replace("[]", "[\"base_lib\"]"), target);
        Reject(manifest, target, "images/other.png.dll");
        Make(manifest.Replace("sample", "second"), "images/other.png");
        var second = LocalMods.Install(root, source, _ => { });
        LocalMods.CheckSelection(root, new() { installed, second });
        string journal = Path.Combine(root, "Airspire-last-mod-start.txt.selection");
        File.WriteAllText(journal, installed);
        if (ModCompatibility.LoadSelection(root, false).Single() != installed) throw new Exception("Legacy selection lost");
        ModCompatibility.SaveSelection(root, new[] { installed, second });
        if (!ModCompatibility.LoadSelection(root, false).SequenceEqual(new[] { installed, second }))
            throw new Exception("Texture selection lost");
        ModCompatibility.SaveSelection(root, Array.Empty<string>());
        if (ModCompatibility.LoadSelection(root, false).Length != 0) throw new Exception("Disabled Mods restored");
        ModCompatibility.SaveSelection(root, new[] { installed, "missing" });
        try { ModCompatibility.LoadSelection(root, false); throw new Exception("Missing Mod accepted"); }
        catch (InvalidDataException) { }
        Make(manifest.Replace("sample", "third"), target);
        var third = LocalMods.Install(root, source, _ => { });
        foreach (var conflict in new[] { installed, third })
        {
            ModCompatibility.Begin(root, false, false, Array.Empty<string>(), new[] { installed, conflict });
            try { LocalMods.CheckSelection(root, new() { installed, conflict }); }
            catch (InvalidDataException e)
            {
                ModCompatibility.Fail(root, e);
                if (!ModCompatibility.Anonymous(root).Contains("conflict") ||
                    (conflict == third && !ModCompatibility.Describe(root, false).Contains("png_sample + png_third")))
                    throw new Exception("Conflict source unavailable");
                continue;
            }
            throw new Exception("Conflicting texture packages accepted");
        }
    }

    private static void CheckDiagnosticZip(string documents)
    {
        string folder = Directory.CreateDirectory(Path.Combine(documents, "diagnostics")).FullName;
        string boot = Path.Combine(folder, "Airspire-Boot.txt");
        string memory = Path.Combine(folder, "Airspire-Memory.txt");
        const string stamp = "2026-01-01T00:00:00.0000000Z ";
        string bootText = stamp + "VERIFY full SHA-256 background ms=321\n" +
            stamp + "DISPLAY phase=menu model=PRIVATE-DEVICE os=26.0 window=2048x1536 viewport=1920x1440 safeOrigin=0,0 safeSize=2048x1536\n" +
            stamp + "PLAY gapMs=1000 bytes=1048576 seed=PRIVATE-SEED path=/PRIVATE-PATH\n" +
            stamp + "PRELOAD QUEUE active id=1 name=\"PRIVATE-SESSION\" waiting=2 pending=3 inFlight=1 finalizing=0 " +
            "vfxPending=0 vfxActive=False loaded=12 activeObservedMs=0 waitObservedMs=5 completed=False footprintBytes=200 availableBytes=300\n" +
            stamp + "STARTUP index-ready\n" +
            stamp + "STARTUP PRIVATE-LOCALE\n" +
            stamp + "DLL MOD phase=verified ms=254 generated=364 generatedBytes=22 pending=0 redirects=326 updates=10 deltaBytes=39 managedBytes=41 footprintBytes=45 availableBytes=48\n" +
            stamp + "ENGINE /PRIVATE-PATH\n";
        var frames = new List<string>();
        var recorder = new FrameRecorder("base+textures", frames.Add, () => 111, () => 222);
        for (ulong i = 0; i <= 100; i++) recorder.Tick(i * 50000, true);
        recorder.Suspend();
        recorder.Tick(90000000, false);
        recorder.Tick(90040000, false);
        recorder.Suspend();
        if (frames.Count != 2 || !frames[0].Contains("fps=20.0 p95Us=50000 p99Us=50000 maxUs=50000 slow50=100") ||
            !frames[1].Contains("combat=False frames=1 elapsedUs=40000 fps=25.0"))
            throw new Exception("Incorrect frame window or background time counted");
        var peaks = new List<string>();
        var probe = new FrameRecorder("off", _ => { }, () => 0, () => 0, peaks.Add);
        probe.Tick(1, true, 34);
        probe.Tick(250001, true, 35);
        probe.Tick(260001, false, 36);
        probe.Suspend();
        if (peaks.Count != 1 || !peaks[0].StartsWith("floor=35 combat=True us=250000 mainBytes="))
            throw new Exception("Incorrect long-frame attribution");
        bootText += stamp + "FRAME peak " + peaks[0] + "\n" +
            stamp + "FRAME peak " + peaks[0] + " PRIVATE\n" +
            stamp + "LOAD misses=8 packetGrowth=3\n" +
            stamp + "LAN reserve=replay bytes=32768\n" +
            stamp + "WARM room reason=done attempted=4 retained=3 available=500000000\n";
        bootText += stamp + frames[0] + "\n" + stamp + frames[0] + " PRIVATE\n";
        bootText += stamp + "ROOM phase=entered seq=1 floor=8 pressure=2 footprint=900 available=100 managed=30 delta=-40 managedDelta=5 priorAlive8=1 major=2 nodes=8 orphans=0 resources=10 textureBytes=9\n" +
            stamp + "VFX spark stored=3 reused=1\n" +
            stamp + "PATCH BaseLib.SceneConversion mainCalls=4 totalUs=400 maxUs=200\n" +
            stamp + "ROOM phase=PRIVATE\n" + stamp + frames[0].Split(" mainAllocated=")[0] + "\n";
        File.WriteAllText(boot, bootText);
        if (!DiagnosticZip.Preview(folder, 5).Contains("framePeak floor=35 combat=True") ||
            !DiagnosticZip.Preview(folder, 5).Contains("fps=20.0") || DiagnosticZip.Preview(folder, 0).Contains("PRIVATE") ||
            !DiagnosticZip.Preview(folder, 1).Contains("queue") || !DiagnosticZip.Preview(folder, 2).Contains("harmony phase=verified"))
            throw new Exception("Unexpected diagnostic preview");
        bootText += stamp + "ROOM request=combat act=2 floor=33 available=100 managed=200 forced=True us=34\n" +
            stamp + "ROOM recovery=combat act=2 floor=33 majorDelta=1 heapDelta=-32 availableDelta=24\n" +
            stamp + "ROOM allocation act=2 floor=33 ms=10400 main=82000 observer=50\n" +
            stamp + "FONT dynamic=2 before=1024 after=2048\n" +
            stamp + "TARGET base=1920x1440 render=1440x1080\n" +
            stamp + "ROOM entry=peer footprint=555 available=33 managed=11\n" +
            stamp + "ROOM entry=PRIVATE footprint=555 available=33 managed=11\n" +
            stamp + "ROOM trim=run before=555 after=540 available=33 remaining=48 reported=-1 us=17\n" +
            stamp + "MAP open=True enabled=False traveling=False col=-1 row=-1 act=1 floor=17\n" +
            stamp + "COMBAT stopped cause=card-material\n" +
            stamp + "COMBAT stopped cause=PRIVATE\n" +
            stamp + "COMBAT interrupted available=50000\n";
        bootText += stamp + "LAN event=join-version\n" + stamp + "LAN event=join-version PRIVATE\n" +
            stamp + "RELEASE source=import version=v0.115.0 commit=5b7e59a8\n" +
            stamp + "RUNTIME phase=prepared version=9.0.15 compiled=False updates=True mods=3 ms=419 managed=12 footprint=34 available=56\n" +
            stamp + "RUNTIME phase=prepared version=PRIVATE compiled=False updates=True mods=3 ms=419 managed=12 footprint=34 available=56\n" +
            stamp + "DLL MOD preflight xml=verified inferred=4 overrides=0\n" +
            stamp + "DLL MOD wrappers unresolved=0 sceneSaved=8 rollbackOwners=0\n" +
            stamp + "DLL MOD wrappers unresolved=0 sceneSaved=8 rollbackOwners=0 PRIVATE\n" +
            stamp + "DLL MOD packet methods=6 updates=1\n" +
            stamp + "PATCH access kind=method target=submenu\n";
        bootText += stamp + "PATCH access kind=method target=clone\n" +
            stamp + "PATCH access kind=field target=PRIVATE\n";
        File.WriteAllText(boot, bootText);
        if (!DiagnosticZip.Preview(folder, 5).Contains("entry stage=peer") ||
            !DiagnosticZip.Preview(folder, 5).Contains("trim stage=run") ||
            !DiagnosticZip.Preview(folder, 5).Contains("map open=True enabled=False") ||
            !DiagnosticZip.Preview(folder, 3).Contains("turn cause=card-material") ||
            !DiagnosticZip.Preview(folder, 3).Contains("interrupted available=50000") ||
            !DiagnosticZip.Preview(folder, 2).Contains("wrappers unresolved=0 sceneSaved=8") ||
            !DiagnosticZip.Preview(folder, 2).Contains("patchAccess") ||
            !DiagnosticZip.Preview(folder, 2).Contains("release source=import version=v0.115.0") ||
            !DiagnosticZip.Preview(folder, 3).Contains("network event=join-version") ||
            !DiagnosticZip.Preview(folder, 2).Contains("runtime phase=prepared version=9.0.15") ||
            !DiagnosticZip.Preview(folder, 4).Contains("mods=3 elapsedMs=419") ||
            !DiagnosticZip.Preview(folder, 3).Contains("target=clone"))
            throw new Exception("Missing runtime patch diagnostic");
        File.WriteAllText(memory, "BOOT unix_seconds footprint_bytes available_bytes\n" +
            "1767225600.500 10240 8192\nENGINE 1767225600.500 4096 -1 -1\nVM 1767225600.500 8192 4096 2048 128\n");
        File.WriteAllText(Path.Combine(folder, "save.zip"), "PRIVATE-SAVE");

        string path = DiagnosticZip.Export(folder, folder, forPicker: true);
        try
        {
            using var zip = ZipFile.OpenRead(path);
            string Read(string name)
            {
                using var reader = new StreamReader(zip.GetEntry(name)!.Open());
                return reader.ReadToEnd();
            }
            string report = Read("boot.tsv");
            string counters = Read("memory.tsv");
            if (zip.Entries.Count != 2 || report.Contains("PRIVATE") || counters.Contains("1767225600") ||
                !report.Contains("0\tverify\telapsedMs=321") || !report.Contains("viewport=1920x1440") ||
                !report.Contains("startup\tphase=index-ready") || !report.Contains("harmony\tphase=verified elapsedMs=254") || !report.Contains("frames\tmode=base+textures combat=True") || !report.Contains("availableBytes=222") ||
                !report.Contains("modPreflight\txml=verified inferred=4 overrides=0") ||
                !report.Contains("wrappers\tunresolved=0 sceneSaved=8 rollbackOwners=0") ||
                !report.Contains("packets\tmethods=6 updates=1") || !report.Contains("target=submenu") ||
                !report.Contains("loadPressure\tmisses=8 packetGrowth=3") ||
                !report.Contains("framePeak\tfloor=35 combat=True us=250000") ||
                !report.Contains("reserve\twriter=replay bytes=32768") ||
                !report.Contains("roomWarm\treason=done attempted=4 retained=3") ||
                !report.Contains("mainAllocated=") || !report.Contains("room\tphase=entered seq=1") ||
                !report.Contains("sparks\tstored=3 reused=1") || !report.Contains("scenePatch\tmainCalls=4") ||
                !report.Contains("queue\tphase=active id=1 waiting=2") ||
                !counters.Contains("500\tprocess\tfootprintBytes=10240 availableBytes=8192") ||
                !report.Contains("gcRequest\treason=combat") || !report.Contains("gcResult\treason=combat") ||
                !report.Contains("allocation\tact=2") || !report.Contains("heapDelta=-32") ||
                !report.Contains("font\tdynamic=2") || !report.Contains("targetSize\tbaseX=1920") ||
                !counters.Contains("500\tvm\tresidentBytes=8192 internalBytes=4096 externalBytes=2048 compressedBytes=128") ||
                !counters.Contains("500\tengine\tmetalBytes=4096"))
                throw new Exception("Diagnostic ZIP leaked unapproved data or lost measurements");
        }
        finally { SaveZip.RemoveTemporaryZip(path); }
        if (Directory.Exists(Path.GetDirectoryName(path)) || File.ReadAllText(boot) != bootText)
            throw new Exception("Diagnostic export did not clean staging or changed the raw log");
    }

    private static void CheckSaveZip(string documents)
    {
        string root = Directory.CreateDirectory(Path.Combine(documents, "save-zip-test")).FullName;
        string current = Directory.CreateDirectory(Path.Combine(root, "default")).FullName;
        string original = Path.Combine(current, "progress.save");
        File.WriteAllText(original, "old progress");
        string export = SaveZip.Export(root, documents, null);
        const string importName = "other-device-save.zip";
        string input = Path.Combine(documents, importName);
        File.Copy(Path.Combine(documents, export), input);
        File.WriteAllText(original, "current progress");
        SaveZip.Import(root, documents, importName);
        if (File.ReadAllText(original) != "current progress") throw new Exception("Save import replaced the current save");
        var backup = LabProfile.Backups(root)[0];
        string temporaryZip = SaveZip.PrepareExport(root, backup.Name);
        string temporaryDirectory = Path.GetDirectoryName(temporaryZip)!;
        try
        {
            using var archive = ZipFile.OpenRead(temporaryZip);
            using var reader = new StreamReader(archive.GetEntry("default/progress.save")!.Open());
            if (reader.ReadToEnd() != "old progress") throw new Exception("Picker export did not contain the selected backup");
        }
        finally { SaveZip.RemoveTemporaryZip(temporaryZip); }
        if (Directory.Exists(temporaryDirectory)) throw new Exception("Picker export was not cleaned up");
        string backupExport = SaveZip.Export(root, documents, backup.Name);
        using (var archive = ZipFile.OpenRead(Path.Combine(documents, backupExport)))
        using (var reader = new StreamReader(archive.GetEntry("default/progress.save")!.Open()))
            if (reader.ReadToEnd() != "old progress") throw new Exception("Wrong save exported");
        LabProfile.Restore(root, backup.Name);
        if (File.ReadAllText(original) != "old progress" || LabProfile.Backups(root).Count != 2)
            throw new Exception("Imported save could not be restored with rollback");

        void RejectArchive(params string[] names)
        {
            File.Delete(input);
            using (var archive = ZipFile.Open(input, ZipArchiveMode.Create))
                foreach (string name in names)
                    using (var writer = new StreamWriter(archive.CreateEntry(name).Open())) writer.Write("bad entry");
            try { SaveZip.Import(root, documents, importName); }
            catch (InvalidDataException)
            {
                if (LabProfile.Backups(root).Count != 2 || File.ReadAllText(original) != "old progress" ||
                    Directory.GetDirectories(root, "Airspire-save-import-*").Length != 0)
                    throw new Exception("Rejected archive changed saves or published a partial backup");
                return;
            }
            throw new Exception("Unsafe save archive accepted");
        }
        RejectArchive("default/valid.save", "default/../../outside.save");
        RejectArchive("default/sub/one.save", "default/SUB/two.save");
        RejectArchive("default/file", "default/file/child.save");
    }

    // Desktop only. Publish a new folder after verifying the copy with the device scanner.
    internal static void Prepare(string source, string destination)
    {
        string parent = Path.GetFullPath(destination);
        string target = Path.Combine(parent, "Game");
        if (Directory.Exists(target) || File.Exists(target)) throw new IOException("Game already exists");
        string staging = Path.Combine(parent, ".check-" + Guid.NewGuid().ToString("N"));
        string game = Path.Combine(staging, "Game");
        Directory.CreateDirectory(Path.Combine(game, InputCheck.Data));
        try
        {
            foreach (string name in InputCheck.Names)
            {
                string path = Path.Combine(source, name);
                if (((File.GetAttributes(path) | File.GetAttributes(Path.GetDirectoryName(path)!)) &
                     FileAttributes.ReparsePoint) != 0) throw new IOException("Linked input");
                File.Copy(path, Path.Combine(game, name), false);
            }
            using var scan = InputCheck.Start(staging);
            while (scan.MoveNext())
                if (scan.Current.EndsWith(" 100%", StringComparison.Ordinal)) Console.WriteLine(scan.Current);
            Directory.Move(game, target);
            Console.WriteLine(InputCheck.Profile + " MATCH 3/3   " + target);
        }
        finally { Directory.Delete(staging, true); }
    }

    private static void CheckSlotTransfer(string root)
    {
        string account = Path.Combine(root, "default", "1");
        string normal = Path.Combine(account, "profile1", "saves", "progress.save");
        string mod = Path.Combine(account, "modded", "profile1", "saves", "progress.save");
        string other = Path.Combine(account, "modded", "profile2", "saves", "progress.save");
        void Write(string path, string value)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, value);
        }
        Write(normal, "normal");
        Write(mod, "old mod");
        Write(other, "untouched");
        Write(Path.Combine(account, "profile-not-a-slot", "skip"), "skip");
        Write(Path.Combine(account, "settings.save"), "settings");
        if (LabProfile.TransferSlots(root, false) != 1 || File.ReadAllText(mod) != "normal" ||
            File.ReadAllText(normal) != "normal" || File.ReadAllText(other) != "untouched" ||
            Directory.Exists(Path.Combine(account, "modded", "profile-not-a-slot")))
            throw new Exception("Normal to Mod slot transfer");
        var original = LabProfile.Backups(root).Single();
        Write(mod, "mod progress");
        if (LabProfile.TransferSlots(root, true) != 2 || File.ReadAllText(normal) != "mod progress" ||
            File.ReadAllText(mod) != "mod progress" || File.ReadAllText(Path.Combine(account, "settings.save")) != "settings")
            throw new Exception("Mod to normal slot transfer");
        LabProfile.Restore(root, original.Name);
        if (File.ReadAllText(normal) != "normal" || File.ReadAllText(mod) != "old mod")
            throw new Exception("Slot transfer rollback");
        if (!LabProfile.Snapshot(root, LabProfile.SnapshotKind.Manual) ||
            LabProfile.Snapshot(root, LabProfile.SnapshotKind.Exit)) throw new Exception("Snapshot deduplication");
        Write(normal, "changed");
        if (!LabProfile.Snapshot(root, LabProfile.SnapshotKind.Exit)) throw new Exception("Exit snapshot");
        var snapshots = LabProfile.Backups(root);
        var manual = snapshots.Single(x => x.Name.EndsWith("-manual", StringComparison.Ordinal));
        if (!snapshots.Exists(x => x.Name.EndsWith("-exit", StringComparison.Ordinal)) ||
            LabProfile.IsBackup(manual.Name + "/..")) throw new Exception("Snapshot kind");
        string exported = SaveZip.PrepareExport(root, manual.Name);
        using (var zip = ZipFile.OpenRead(exported))
            if (zip.GetEntry("default/1/profile1/saves/progress.save") == null)
                throw new Exception("Manual snapshot ZIP export");
        SaveZip.RemoveTemporaryZip(exported);
        LabProfile.Restore(root, manual.Name);
        if (File.ReadAllText(normal) != "normal") throw new Exception("Snapshot recovery");
        Directory.CreateDirectory(Path.Combine(account, "profile3"));
        int count = LabProfile.Backups(root).Count;
        try { LabProfile.TransferSlots(root, false); throw new Exception("Empty slot accepted"); }
        catch (InvalidDataException) { }
        if (File.ReadAllText(mod) != "old mod" || LabProfile.Backups(root).Count != count)
            throw new Exception("Partial slot transfer");
    }

    internal static void Run()
    {
        var temp = Directory.CreateTempSubdirectory("airspire-check-");
        string docs = temp.FullName;
        string game = Path.Combine(docs, "Game");
        string PathAt(int n) => Path.Combine(game, InputCheck.Names[n]);
        var pins = new (long Size, string Digest)[3];
        void Verify() { foreach (var step in InputCheck.Scan(docs, pins)) { } }
        void Wait(BackgroundInputScan scan)
        {
            if (!SpinWait.SpinUntil(()=>scan.IsCompleted,TimeSpan.FromSeconds(10)))
                throw new Exception("Background verification timeout");
        }
        void VerifyBackground()
        {
            using var scan=new BackgroundInputScan(InputCheck.Scan(docs,pins));
            Wait(scan);
            scan.Complete();
            if (!scan.Current.EndsWith("100%",StringComparison.Ordinal)) throw new Exception("Background progress incomplete");
        }
        void Reject(string reason, Action test)
        {
            try { test(); }
            catch (InvalidDataException ex) when (ex.Message.StartsWith(reason, StringComparison.Ordinal)) { return; }
            throw new Exception("Expected rejection: " + reason);
        }
        try
        {
            CheckSaveZip(docs);
            CheckDiagnosticZip(docs);
            CheckLocalMods(docs);
            CheckWorkshop(docs);
            CheckSlotTransfer(Path.Combine(docs, "transfer-test"));
            CheckPortable(docs);
            CheckPlans(docs);
            CheckSavedProperties();
        CheckRooms();
        CheckModelDiscovery();
        CheckModelRefresh();
        CheckPortableStartup();
        if (!MenuTexturePlan.Extra("res://images/vfx/spark.png",512,512,0) ||
            MenuTexturePlan.Extra("res://images/vfx/spark.png",512,512,9) ||
            MenuTexturePlan.Extra("res://images/vfx/spark.png",513,512,0) ||
            MenuTexturePlan.Extra("res://images/atlases/card.png",512,512,0))
            throw new Exception("Extended ASTC isolation");
            if (InputCheck.InputIssues(docs).Count != 4) throw new Exception("Missing input list incomplete");
            var header = new byte[52];
            void Put(int at, int value) => BitConverter.GetBytes(value).CopyTo(header,at);
            Put(0,0x32545347); Put(4,1); Put(8,119); Put(12,61);
            Put(40,120 | (64<<16)); Put(48,22);
            const int length = 52+120*64;
            MenuTexturePlan.Check(header,length);
            Reject("TEXTURE FORMAT", () => MenuTexturePlan.Check(header,length-1));
            Put(44,1);
            Reject("TEXTURE FORMAT", () => MenuTexturePlan.Check(header,length));
            Put(44,0); Put(48,19);
            MenuTexturePlan.Check(header,length);
            MenuTexturePlan.HalfHeader(header,120,64);
            if (BitConverter.ToInt32(header,8)!=119 || BitConverter.ToInt32(header,12)!=61 ||
                BitConverter.ToUInt16(header,40)!=60 || BitConverter.ToUInt16(header,42)!=32 ||
                BitConverter.ToInt32(header,48)!=5) throw new Exception("Texture header mismatch");
            byte[] sample = new byte[48];
            System.Security.Cryptography.SHA256.HashData(sample.AsSpan(0,16)).CopyTo(sample,16);
            if (MenuTexturePlan.BlockSide(4)!=4 || MenuTexturePlan.BlockSide(124)!=64 ||
                !MenuTexturePlan.ValidBlockCache(sample,16) || MenuTexturePlan.ValidBlockCache(sample,32))
                throw new Exception("ASTC size or cache");
            sample[0]++;
            if (MenuTexturePlan.ValidBlockCache(sample,16)) throw new Exception("Bad cache accepted");
            string profile = Path.Combine(docs,"default");
            if (LabProfile.HasDefault(docs)) throw new Exception("Unexpected profile");
            string modData = Path.Combine(docs, "mods");
            File.WriteAllText(modData, "unrelated");
            Reject("Existing profile protected", () => LabProfile.HasDefault(docs));
            File.Delete(modData);
            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateSymbolicLink(modData, docs);
                Reject("Existing profile protected", () => LabProfile.HasDefault(docs));
                Directory.Delete(modData);
            }
            Directory.CreateDirectory(modData);
            File.WriteAllText(Path.Combine(modData,"proof"),"mod data");
            if (LabProfile.HasDefault(docs)) throw new Exception("Mod data is not a profile");
            Directory.CreateDirectory(profile);
            File.WriteAllText(Path.Combine(profile,"proof"),"retained");
            if (!LabProfile.HasDefault(docs)) throw new Exception("Missed default");
            File.WriteAllText(Path.Combine(docs,"progress.save"),"unrelated");
            Reject("Existing profile protected", () => LabProfile.ArchiveDefault(docs));
            File.Delete(Path.Combine(docs,"progress.save"));
            string archive = LabProfile.ArchiveDefault(docs);
            if (LabProfile.HasDefault(docs) || File.ReadAllText(Path.Combine(docs,archive,"proof"))!="retained")
                throw new Exception("Archive not intact");
            Reject("Profile changed", () => LabProfile.ArchiveDefault(docs));
            Reject("Invalid backup", () => LabProfile.Restore(docs,"../default"));
            if (LabProfile.Backups(docs).Count!=1) throw new Exception("Backup list");
            Directory.CreateDirectory(profile);
            File.WriteAllText(Path.Combine(profile,"proof"),"current");
            LabProfile.Restore(docs,archive);
            if (!LabProfile.HasDefault(docs) || !LabProfile.HasDefault(docs) ||
                File.ReadAllText(Path.Combine(profile,"proof"))!="retained" ||
                !LabProfile.Backups(docs).Exists(d=>File.ReadAllText(Path.Combine(d.FullName,"proof"))=="current"))
                throw new Exception("Restore did not preserve current");
            File.WriteAllText(Path.Combine(profile,"proof"),"changed");
            if (File.ReadAllText(Path.Combine(docs,archive,"proof"))!="retained") throw new Exception("Backup altered");
            for (int i = 0; i < 7; i++)
            {
                File.WriteAllText(Path.Combine(profile, "proof"), i.ToString());
                LabProfile.Snapshot(docs);
            }
            var snapshots = LabProfile.Backups(docs).FindAll(d => d.Name.StartsWith(LabProfile.SnapshotPrefix));
            if (snapshots.Count != 5 || !Directory.Exists(Path.Combine(docs, archive))) throw new Exception("Snapshot rotation");
            Directory.Move(profile, Path.Combine(docs, "Airspire-pending-previous"));
            LabProfile.RecoverRestore(docs);
            if (File.ReadAllText(Path.Combine(profile, "proof")) != "6") throw new Exception("Interrupted restore");
            LabProfile.ArchiveDefault(docs);
            if (File.ReadAllText(Path.Combine(modData,"proof")) != "mod data" ||
                LabProfile.Backups(docs).Exists(d => Directory.Exists(Path.Combine(d.FullName,"mods"))))
                throw new Exception("Profile operation touched mod data");
            File.WriteAllText(profile,"not a directory");
            Reject("Existing profile protected", () => LabProfile.ArchiveDefault(docs));
            File.Delete(profile);
            Reject("MISSING", Verify);
            Directory.CreateDirectory(Path.Combine(game, InputCheck.Data));
            // A file replaced after the background check must fail before any
            // game type lookup, even with the expected length.
            File.WriteAllBytes(PathAt(0), new byte[149]);
            Reject("Release metadata verification failed", () => InputCheck.RestoreRelease(docs, typeof(InputTests).Assembly));
            for (int i = 0; i < 3; i++)
            {
                byte[] bytes = new byte[i == 2 ? 2097153 : 10 + i];
                bytes[0] = (byte)i;
                File.WriteAllBytes(PathAt(i), bytes);
                pins[i] = (bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
            }
            Verify();
            var missing = InputCheck.InputIssues(docs);
            if (missing.Count != 1 || missing[0] != "Missing " + InputCheck.DependenciesFile)
                throw new Exception("Incomplete dependency status");
            string runtime = Directory.CreateDirectory(Path.Combine(docs, "runtime-test")).FullName;
            string? previousRuntime = Environment.GetEnvironmentVariable("AIRSPIRE_RUNTIME");
            try
            {
                File.WriteAllText(Path.Combine(runtime, InputCheck.DependenciesFile), "bundled");
                Environment.SetEnvironmentVariable("AIRSPIRE_RUNTIME", runtime);
                if (InputCheck.InputIssues(docs).Count != 0 || InputCheck.RuntimeFolder(docs) != runtime)
                    throw new Exception("Bundled runtime not detected");
            }
            finally { Environment.SetEnvironmentVariable("AIRSPIRE_RUNTIME", previousRuntime); }
            File.WriteAllText(Path.Combine(docs, InputCheck.DependenciesFile), "synthetic");
            if (InputCheck.InputIssues(docs).Count != 0) throw new Exception("Present files reported missing");
            string old = InputCheck.GameBackupPrefix + Guid.NewGuid().ToString("N");
            string backupPath = Path.Combine(docs, old);
            Directory.Move(game, backupPath);
            Directory.CreateDirectory(game);
            File.WriteAllText(Path.Combine(game, "current.txt"), "current game");
            foreach (var step in InputCheck.Scan(docs, pins, old)) { }
            string previous = InputCheck.ActivateVerifiedGame(docs, old)!;
            Verify();
            if (Directory.Exists(backupPath) || InputCheck.GameBackups(docs).Count != 1 ||
                File.ReadAllText(Path.Combine(docs, previous, "current.txt")) != "current game")
                throw new Exception("Game rollback did not preserve the previous game");
            Reject("Invalid game backup", () => InputCheck.ActivateVerifiedGame(docs, "../Game"));
            string picked = InputCheck.PickedImportPrefix + Guid.NewGuid().ToString("N");
            string staged = Path.Combine(docs, picked);
            Directory.CreateDirectory(Path.Combine(staged, InputCheck.Data));
            Reject("MISSING", () => { foreach (var step in InputCheck.Scan(docs, pins, picked)) { } });
            InputCheck.CleanPickedImport(docs, picked);
            if (Directory.Exists(staged)) throw new Exception("Partial game import was not cleaned up");
            Verify();

            Directory.CreateDirectory(Path.Combine(staged, InputCheck.Data));
            foreach (string file in InputCheck.Names) File.Copy(Path.Combine(game, file), Path.Combine(staged, file));
            File.WriteAllText(Path.Combine(game, "before-import.txt"), "original");
            foreach (var step in InputCheck.Scan(docs, pins, picked)) { }
            string beforeImport = InputCheck.ActivateVerifiedGame(docs, picked)!;
            InputCheck.CleanPickedImport(docs, picked);
            if (Directory.Exists(staged) || File.Exists(Path.Combine(game, "before-import.txt")) ||
                !File.Exists(Path.Combine(docs, beforeImport, "before-import.txt")))
                throw new Exception("Selected game import did not preserve the previous game");
            Verify();
            VerifyBackground();
            using (var entered=new ManualResetEventSlim())
            using (var release=new ManualResetEventSlim())
            using (var closed=new ManualResetEventSlim())
            {
                IEnumerable<string> Blocked()
                {
                    try
                    {
                        using var file=File.OpenRead(PathAt(2));
                        entered.Set();
                        if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Cancellation test gate");
                        yield return "progress";
                    }
                    finally { closed.Set(); }
                }
                using var cancelled=new BackgroundInputScan(Blocked());
                try
                {
                    if (!entered.Wait(TimeSpan.FromSeconds(5))) throw new Exception("Verification worker did not start");
                    cancelled.Dispose();
                }
                finally { release.Set(); }
                Wait(cancelled);
                try { cancelled.Complete(); throw new Exception("Cancelled verification accepted"); }
                catch (OperationCanceledException) { }
                if (!closed.IsSet) throw new Exception("Cancelled verification did not dispose reader");
            }
            VerifyBackground();
            using (var scan = InputCheck.Scan(docs, pins).GetEnumerator())
            {
                while (scan.MoveNext() && !scan.Current.EndsWith("49%", StringComparison.Ordinal)) { }
                if (!scan.Current.EndsWith("49%", StringComparison.Ordinal)) throw new Exception("No partial progress");
            }
            using (File.Open(PathAt(2), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            byte[] original = File.ReadAllBytes(PathAt(1));
            File.WriteAllBytes(PathAt(1), new byte[original.Length]);
            Reject("SHA256 MISMATCH", Verify);
            Reject("SHA256 MISMATCH", VerifyBackground);
            File.WriteAllBytes(PathAt(1), original);
            File.AppendAllText(PathAt(0), "x");
            Reject("SIZE", Verify);
            File.WriteAllBytes(PathAt(0), new byte[10]);
            Reject("CHANGED", () => {
                foreach (var step in InputCheck.Scan(docs, pins))
                    if (step.StartsWith("3/3")) File.SetLastWriteTimeUtc(PathAt(0), DateTime.UtcNow.AddDays(-2));
            });
            if (!OperatingSystem.IsWindows())
            {
                File.Move(PathAt(1), PathAt(1) + ".real");
                File.CreateSymbolicLink(PathAt(1), PathAt(1) + ".real");
                Reject("LINK", Verify);
                File.Delete(PathAt(1));
                File.Move(PathAt(1) + ".real", PathAt(1));
            }
            Verify();
            Reject("SIZE", () => { using var scan = InputCheck.Start(docs); scan.MoveNext(); });
            var destination = Directory.CreateDirectory(Path.Combine(docs, "out"));
            Reject("SIZE", () => Prepare(game, destination.FullName));
            if (destination.GetFileSystemInfos().Length != 0) throw new Exception("Partial import published");
            try { Prepare(game, docs); throw new Exception("Overwrote Game"); }
            catch (IOException err) when (err.Message == "Game already exists") { }
            Verify();
            Console.WriteLine("Input preflight controls passed");
        }
        finally { temp.Delete(true); }
    }
}
