using System;
using System.IO;
using System.Collections.Generic;
using AirspireSyntheticEntry;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

if (args.Length == 2 && args[0] == "--jit-plan")
{
    byte[] source = File.ReadAllBytes(args[1]);
    byte[] warmupImage = (byte[])source.Clone();
    static void Reject(byte[] bytes)
    {
        try { CodeProbe.SkipDesktopJitWarmup(bytes); }
        catch (InvalidDataException e) when (e.Message == "JIT WARMUP SOURCE") { return; }
        throw new Exception("Unverified image accepted");
    }
    Reject(Array.Empty<byte>());
    warmupImage[0] ^= 1;
    Reject(warmupImage);
    warmupImage[0] ^= 1;
    CodeProbe.SkipDesktopJitWarmup(warmupImage);
    Reject(warmupImage);
    static byte[] Deferred(byte[] bytes)
    {
        using var pe = new PEReader(new MemoryStream(bytes,false));
        var md = pe.GetMetadataReader();
        var target = md.GetMethodDefinition(System.Reflection.Metadata.Ecma335.MetadataTokens.MethodDefinitionHandle(0x553d));
        var caller = md.GetMethodDefinition(System.Reflection.Metadata.Ecma335.MetadataTokens.MethodDefinitionHandle(0x553c));
        if (md.GetString(target.Name)!="PrewarmJit" || md.GetString(caller.Name)!="ExecuteDeferred" ||
            target.GetDeclaringType()!=caller.GetDeclaringType() ||
            md.GetString(md.GetTypeDefinition(target.GetDeclaringType()).Name)!="OneTimeInitialization" ||
            !md.GetBlobBytes(target.Signature).AsSpan().SequenceEqual(new byte[]{0,0,1}))
            throw new Exception("Unexpected warmup signature");
        return pe.GetMethodBody(caller.RelativeVirtualAddress).GetILBytes()!;
    }
    var expected = Deferred(source);
    if (!expected.AsSpan(0x60,5).SequenceEqual(Convert.FromHexString("283D550006")))
        throw new Exception("Unexpected call");
    expected.AsSpan(0x60,5).Clear();
    if (!Deferred(warmupImage).AsSpan().SequenceEqual(expected) || !File.ReadAllBytes(args[1]).AsSpan().SequenceEqual(source))
        throw new Exception("Unexpected warmup changes");
    static byte[] QueueCode(byte[] bytes)
    {
        using var pe = new PEReader(new MemoryStream(bytes,false));
        var md = pe.GetMetadataReader();
        var method=md.GetMethodDefinition(System.Reflection.Metadata.Ecma335.MetadataTokens.MethodDefinitionHandle(0x64b3));
        if (md.GetString(method.Name)!="ProcessLoadingQueue" ||
            md.GetString(md.GetTypeDefinition(method.GetDeclaringType()).Name)!="AssetLoadingSession")
            throw new Exception("Queue method");
        return pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!;
    }
    static byte[] QuitCode(byte[] bytes)
    {
        using var pe = new PEReader(new MemoryStream(bytes,false));
        var md = pe.GetMetadataReader();
        var method = md.GetMethodDefinition(System.Reflection.Metadata.Ecma335.MetadataTokens.MethodDefinitionHandle(0x65cf));
        var print = md.GetMemberReference(System.Reflection.Metadata.Ecma335.MetadataTokens.MemberReferenceHandle(0x199b));
        var owner = md.GetTypeReference((TypeReferenceHandle)print.Parent);
        if (md.GetString(method.Name)!="Quit" || md.GetString(md.GetTypeDefinition(method.GetDeclaringType()).Name)!="NGame" ||
            md.GetString(print.Name)!="Print" || md.GetString(owner.Namespace)!="Godot" || md.GetString(owner.Name)!="GD" ||
            !md.GetBlobBytes(print.Signature).AsSpan().SequenceEqual(new byte[]{0,1,1,0x0e}) ||
            md.GetUserString(System.Reflection.Metadata.Ecma335.MetadataTokens.UserStringHandle(0x4d8a5))!="Quitting game with exit code ")
            throw new Exception("Quit method or marker mismatch");
        return pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!;
    }
    byte[] quit = QuitCode(source);
    if (!quit.AsSpan(0x12c).SequenceEqual(Convert.FromHexString("0228611d000a166ff41c000a2a")))
        throw new Exception("Unexpected quit tail");
    Convert.FromHexString("72a5d80470289b19000a00002a").CopyTo(quit,0x12c);
    static byte[] RunCode(byte[] bytes)
    {
        using var pe = new PEReader(new MemoryStream(bytes,false));
        var md = pe.GetMetadataReader();
        var method=md.GetMethodDefinition(System.Reflection.Metadata.Ecma335.MetadataTokens.MethodDefinitionHandle(0xcb1d));
        var common=md.GetMethodDefinition(System.Reflection.Metadata.Ecma335.MetadataTokens.MethodDefinitionHandle(0x64b9));
        var run=md.GetMethodDefinition(System.Reflection.Metadata.Ecma335.MetadataTokens.MethodDefinitionHandle(0x64bb));
        if (md.GetString(method.Name)!="MoveNext" ||
            md.GetString(md.GetTypeDefinition(method.GetDeclaringType()).Name)!="<LoadRunAssets>d__11" ||
            md.GetString(common.Name)!="get_CommonAssets" || md.GetString(run.Name)!="get_RunSet" ||
            common.GetDeclaringType()!=run.GetDeclaringType() ||
            md.GetString(md.GetTypeDefinition(run.GetDeclaringType()).Name)!="AssetSets" ||
            !md.GetBlobBytes(common.Signature).AsSpan().SequenceEqual(md.GetBlobBytes(run.Signature)))
            throw new Exception("Run priority methods");
        return pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!;
    }
    byte[] queue=QueueCode(source);
    if (!queue.AsSpan(11,7).SequenceEqual(Convert.FromHexString("20800000002F4E"))) throw new Exception("Queue cap");
    byte[] runCode=RunCode(source);
    if (!runCode.AsSpan(0x94,15).SequenceEqual(Convert.FromHexString("1628b9640006a2251728bb640006a2")))
        throw new Exception("Unexpected run asset set order");
    runCode[0x94]=0x17;
    runCode[0x9c]=0x16;
    foreach (int limit in new[]{1,2})
    {
        byte[] image=(byte[])warmupImage.Clone();
        queue[12]=(byte)limit;
        CodeProbe.LimitRequests(image,limit);
        if (!QueueCode(image).AsSpan().SequenceEqual(queue)) throw new Exception("Queue patch");
        foreach (byte[] invalid in new[]{source,image})
        {
            try { CodeProbe.LimitRequests(invalid,limit); throw new Exception("Unexpected queue input"); }
            catch (InvalidDataException e) when (e.Message=="QUEUE SOURCE") { }
        }
        try { CodeProbe.RouteTestQuit(image,3-limit); throw new Exception("Wrong quit limit accepted"); }
        catch (InvalidDataException e) when (e.Message=="QUIT SOURCE") { }
        CodeProbe.RouteTestQuit(image,limit);
        if (!QuitCode(image).AsSpan().SequenceEqual(quit)) throw new Exception("Quit patch changed save or cleanup instructions");
        foreach (byte[] invalid in new[]{source,image})
        {
            try { CodeProbe.RouteTestQuit(invalid,limit); throw new Exception("Unexpected quit input"); }
            catch (InvalidDataException e) when (e.Message=="QUIT SOURCE") { }
        }
        try { CodeProbe.PreferRunResources(image,3-limit); throw new Exception("Wrong run priority limit accepted"); }
        catch (InvalidDataException e) when (e.Message=="RUN PRIORITY SOURCE") { }
        CodeProbe.PreferRunResources(image,limit);
        if (!RunCode(image).AsSpan().SequenceEqual(runCode) || !QueueCode(image).AsSpan().SequenceEqual(queue) ||
            !QuitCode(image).AsSpan().SequenceEqual(quit)) throw new Exception("Run order patch changed unrelated code");
        foreach (byte[] invalid in new[]{source,image})
        {
            try { CodeProbe.PreferRunResources(invalid,limit); throw new Exception("Unexpected run priority input"); }
            catch (InvalidDataException e) when (e.Message=="RUN PRIORITY SOURCE") { }
        }
        try { CodeProbe.RefreshCardMaterials(image,3-limit); throw new Exception("Wrong material limit accepted"); }
        catch (InvalidDataException e) when (e.Message=="CARD MATERIAL SOURCE") { }
        var original = (byte[])image.Clone();
        CodeProbe.RefreshCardMaterials(image,limit);
        foreach (int offset in new[]{0x335077,0x335097,0x3350c7,0x33511c})
            Array.Clear(original,offset,8);
        if (!original.AsSpan().SequenceEqual(image)) throw new Exception("Unexpected material edits");
        try { CodeProbe.RefreshCardMaterials(image,limit); throw new Exception("Repeated material patch"); }
        catch (InvalidDataException e) when (e.Message=="CARD MATERIAL SOURCE") { }
        CodeProbe.SkipDesktopSystemInfo(image);
        Array.Clear(original,0x148090,41);
        Convert.FromHexString("28fd0d000a2a").CopyTo(original,0x148090+41);
        if (!original.AsSpan().SequenceEqual(image)) throw new Exception("Unexpected system info edits");
        try { CodeProbe.SkipDesktopSystemInfo(image); throw new Exception("Repeated system info patch"); }
        catch (InvalidDataException e) when (e.Message=="SYSTEM INFO SOURCE") { }
        CodeProbe.PreserveShaderOwners(image);
        Convert.FromHexString("032c120375470000012d0a03287714000a2d030000").CopyTo(original,0x16713c);
        if (!original.AsSpan().SequenceEqual(image)) throw new Exception("Unexpected shader edits");
        try { CodeProbe.PreserveShaderOwners(image); throw new Exception("Repeated shader patch"); }
        catch (InvalidDataException e) when (e.Message=="SHADER OWNER SOURCE") { }
        Console.WriteLine($"AssetLoadingSession ordinary request limit 128 -> {limit}, NGame.Quit and RunSet before CommonAssets verified");
    }
    foreach (int invalidLimit in new[]{0,3})
    {
        byte[] image=(byte[])warmupImage.Clone();
        try { CodeProbe.LimitRequests(image,invalidLimit); throw new Exception("Unsupported limit accepted"); }
        catch (ArgumentOutOfRangeException) { }
        if (!image.AsSpan().SequenceEqual(warmupImage)) throw new Exception("Invalid limit changed source");
    }
    if (!File.ReadAllBytes(args[1]).AsSpan().SequenceEqual(source)) throw new Exception("Original game changed");
    Console.WriteLine("ExecuteDeferred IL_0060 verified, corrupt and repeated inputs rejected, source unchanged");
    return;
}

if (args.Length == 3 && args[0] == "--model-order")
{
    string[] names = File.ReadAllLines(args[1]);
    int[] plan = ModelOrder.Plan(names);
    var seen = new HashSet<int>(plan);
    if (seen.Count != names.Length || plan.Length != names.Length ||
        Array.Exists(plan,i => i < 0 || i >= names.Length)) throw new Exception("Invalid permutation");
    var edges = new HashSet<(int,int)>();
    foreach (string row in File.ReadLines(args[2]))
    {
        var parts = row.Split(' ');
        int owner = int.Parse(parts[0]), required = int.Parse(parts[1]);
        if (!seen.Contains(owner) || !seen.Contains(required) ||
            Array.IndexOf(plan,required) >= Array.IndexOf(plan,owner))
            throw new InvalidDataException("Unresolved dependency "+row);
        edges.Add((owner,required));
    }
    if (edges.Count != 62) throw new InvalidDataException("Incomplete dependency audit");
    Array.Reverse(names);
    try { ModelOrder.Plan(names); }
    catch (InvalidDataException ex) when (ex.Message=="MODEL MANIFEST")
    {
        Console.WriteLine("MODEL ORDER 1868/1868 dependencies 62/62 wrong manifest rejected");
        return;
    }
    throw new Exception("Manifest guard failed");
}
if (args.Length == 1 && args[0] == "--atlas-stage")
{
    var resident = new HashSet<string>{"essential"};
    int loads = 0;
    var stage = new AtlasStage(new[]{"essential","first","second","last"}, resident.Contains,
        name => { loads++; if (!resident.Add(name)) throw new Exception("Duplicate"); });
    if (stage.Step()!="first" || loads!=1) throw new Exception("Frame budget");
    resident.Add("second");
    if (stage.Step()!="last" || loads!=2 || stage.Step()!=null || stage.Step()!=null)
        throw new Exception("Concurrent cache update");
    var failed = new AtlasStage(new[]{"missing"}, _=>false, _=>{});
    try { failed.Step(); throw new Exception("Uncached atlas accepted"); }
    catch (InvalidDataException ex) when (ex.Message=="ATLAS NOT CACHED") {}
    Console.WriteLine("Atlas staging OK: cached, single step, interleaving, exhaustion, missing");
    return;
}
if (args.Length == 2 && args[0] == "--menu-plan")
{
    using var packStream = File.OpenRead(args[1]);
    var effects = new List<string>(ParticlePlan.EffectScenes(packStream));
    if (ParticlePlan.ShaderPaths(packStream).Length!=102 || effects.Count!=571 || effects.Exists(x=>!x.StartsWith("[gd_scene format=3]\n",StringComparison.Ordinal) || x.Contains("ExtResource(") || x.Contains("script =") ||
        !x.Contains("amount = 1\n") || x.Contains("preprocess ="))) throw new Exception("Unsafe effect batch");
    Console.WriteLine("Effect material variants verified: 571 / 102 shaders");
    foreach (bool off in new[]{false,true})
    foreach (bool bg in new[]{false,true})
    {
        var scenes = ParticlePlan.Build(packStream,off,bg);
        string rocks = scenes[ParticlePlan.Rocks];
        if (scenes.Count!=40 || rocks.Contains("GDScript") || !rocks.Contains("NDecimillipedeRocksVfx.cs") ||
            rocks.Split("type=\"SpineSprite\"").Length!=6 ||
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(rocks))) !=
                "299A9D57AAB06A6C419AFBB043ADF9009EC9193CAC1C3A200B0CD988282F3FAB")
            throw new Exception("Combat rocks scene");
        string menu = scenes[ParticlePlan.Menu];
        if (menu.Split("fixed_fps = 1\n").Length != 3 ||
            menu.Split("visible = false").Length != 1+(off?4:0)+(bg?2:0) ||
            menu.Contains("preprocess = 400.0")==off) throw new Exception("Menu scene controls");
        var batches = new List<string>(ParticlePlan.WarmScenes(menu));
        if (batches.Count != 3 || batches.Exists(x=>x.Contains("preprocess") || x.Contains("script =")))
            throw new Exception("Warm scenes");
    }
    Console.WriteLine("Particle scenes verified 39/39, 314 rates, four combinations, three warm scenes");
    int count = 0;
    long pixels = 0, blocks = 0;
    foreach (var entry in MenuTexturePlan.Read(packStream))
    {
        Console.WriteLine($"MAP {entry.Resource}|{entry.Name}");
        packStream.Position = entry.Offset;
        var header = new byte[52];
        packStream.ReadExactly(header);
        var (w,h,_) = MenuTexturePlan.Check(header,entry.Size);
        var priorHeader = (byte[])header.Clone();
        MenuTexturePlan.HalfHeader(header,w,h);
        if (!priorHeader.AsSpan(0,36).SequenceEqual(header.AsSpan(0,36)) || BitConverter.ToInt32(header,36)!=0 ||
            BitConverter.ToUInt16(header,40)!=w/2 || BitConverter.ToUInt16(header,42)!=h/2 ||
            BitConverter.ToInt32(header,48)!=5) throw new Exception("Logical size or format");
        count++;
        pixels += w*h;
        bool full = MenuTexturePlan.FullSize(entry.Resource);
        int x = full ? w : MenuTexturePlan.BlockSide(w), y = full ? h : MenuTexturePlan.BlockSide(h);
        MenuTexturePlan.SetSurface(header,x,y,35);
        if (entry.Resource=="res://images/atlases/compressed_atlas.png" &&
            (BitConverter.ToUInt16(header,40)!=w || BitConverter.ToUInt16(header,42)!=h))
            throw new InvalidDataException("Ancient portrait mask requires original atlas dimensions");
        if (!priorHeader.AsSpan(0,36).SequenceEqual(header.AsSpan(0,36)) ||
            x%4!=0 || y%4!=0 || x<w/2 || y<h/2 || (!full && (x-w/2>3 || y-h/2>3)) ||
            BitConverter.ToInt32(header,48)!=35) throw new Exception("ASTC layout");
        blocks += x*y;
    }
    if (count != MenuTexturePlan.Total || pixels != MenuTexturePlan.SourcePixels || blocks != MenuTexturePlan.AstcBytes) throw new InvalidDataException("Texture inventory");
    int extra = 0;
    long extraPixels = 0;
    foreach (var entry in MenuTexturePlan.Read(packStream, true))
    {
        packStream.Position = entry.Offset;
        var header = new byte[52];
        packStream.ReadExactly(header);
        var (w,h,format) = MenuTexturePlan.Check(header,entry.Size);
        if (!MenuTexturePlan.Extra(entry.Resource,w,h,0)) continue;
        if (format < 0)
        {
            var size = new byte[4];
            packStream.ReadExactly(size);
            if (BitConverter.ToInt32(size,0) != entry.Size-56) throw new InvalidDataException("Extended WebP length");
        }
        extra++;
        extraPixels += w*h;
    }
    if (extra != MenuTexturePlan.ExtraCount || extraPixels != MenuTexturePlan.ExtraPixels)
        throw new InvalidDataException("Extended ASTC inventory");
    Console.WriteLine($"Game headers {count} RGBA bytes {pixels*4} -> {pixels} ASTC bytes {blocks}");
    return;
}
InputTests.Run();
PreloadCacheTests.Run();
CodeProbe.CheckGuard();
CodeProbe.CheckSceneGuard();
if (args.Length == 1 && args[0] == "--bridge-guard")
{
    Environment.SetEnvironmentVariable("SENTRY_GODOT_LIB_PATH", "test-only");
    try { CodeProbe.CheckBridge(); }
    catch (InvalidDataException ex) when (ex.Message=="SENTRY NATIVE PRESENT")
    {
        Console.WriteLine("Native bridge guard passed");
        return;
    }
    throw new Exception("Expected native bridge guard");
}
if (args.Length == 3 && (args[0] == "--bind" || args[0] == "--map" || args[0] == "--game" || args[0] == "--metadata" || args[0] == "--steam" || args[0] == "--types" || args[0] == "--mono"))
{
    var result = CodeProbe.Run(args[1], args[2], Environment.GetEnvironmentVariable("AIRSPIRE_TEST_RUNTIME") ?? Path.GetDirectoryName(typeof(object).Assembly.Location)!, args[0] == "--bind" ? 8 : args[0] == "--map" ? 6 : args[0] == "--game" ? 7 : args[0] == "--types" ? 3 : args[0] == "--mono" ? 4 : args[0] == "--steam" ? 5 : 2, Console.WriteLine);
    Console.WriteLine(result);
    if (args[0]=="--bind")
    {
        if (!result.StartsWith("LOCAL 680/680 x2\nMono paths 745/745  Ctor sig 680/680  Menu 7/7\nManaged members 203/203\nSteam exports ",StringComparison.Ordinal) ||
            !result.EndsWith("/963   Auth untested|Label,RichTextLabel,Node,Control,Control,Control,Control",StringComparison.Ordinal))
            throw new InvalidDataException("BATCH PROFILE");
        if (CodeProbe.Run(args[1],args[2],"",8,Console.WriteLine)!="Already attempted. Restart app.")
            throw new Exception("Expected repeat guard");
    }
    return;
}
if (args.Length == 3 && args[0] == "--prepare-game")
{
    InputTests.Prepare(args[1], args[2]);
    return;
}
string dir = args[0];
string file = Path.Combine(dir, Sample.Name);
byte[] original = File.ReadAllBytes(file);
void Check(int input, int expected)
{
    Sample.CheckGuards(dir, input);
    Console.WriteLine("GUARD 4/4 + recovery");
    int step = 0;
    AirspireSyntheticEntry.RuntimeChecks.Check(input, i => {
        if (i != ++step) throw new Exception("BCL order");
    }, Console.WriteLine);
    if (step != 13) throw new Exception("BCL coverage");
    Console.WriteLine("Desktop BCL 12/12");
    byte[] pack = Sample.Read(dir, input, false);
    if (!pack.AsSpan(0, 4).SequenceEqual("GDPC"u8)) throw new Exception("PCK");
    string status = PinnedLoader.CheckPair(Sample.Read(dir, input, true), input, out int value);
    if (value != expected) throw new Exception(status);
    Console.WriteLine(status);
}
Check(8, 113);
Check(9, 125);
var valid = Sample.Read(dir, 8, true);
if (PinnedLoader.CheckPair(valid, 10, out int value) != "REJECTED: INPUT" || value != 0)
    throw new Exception("unexpected input accepted");
valid[^1] ^= 1;
if (PinnedLoader.CheckPair(valid, 9, out value) != "REJECTED: SHA256" || value != 0)
    throw new Exception("cached assembly bypassed validation");
string scratch = Directory.CreateTempSubdirectory("airspire-test-").FullName;
string copy = Path.Combine(scratch, Sample.Name);
try
{
    foreach (var bad in new byte[][] { new byte[0], new byte[131073], original[..^1] })
    {
        File.WriteAllBytes(copy, bad);
        try { Sample.Read(scratch, 8, false); throw new Exception("invalid sample accepted"); }
        catch (InvalidDataException) { }
    }
    var changed = (byte[])original.Clone();
    changed[^1] ^= 1;
    File.WriteAllBytes(copy, changed);
    try { Sample.Read(scratch, 9, true); throw new Exception("wrong pin accepted"); }
    catch (InvalidDataException) { }
}
finally { File.Delete(copy); Directory.Delete(scratch); }
Check(8, 113);


// Inject failures at two independent boundaries. No stage 13 or scene work is allowed.
var records = new List<string>();
int attempted = 0;
try
{
    RuntimeChecks.RunAll(8, i => {
        if (i != ++attempted || i > 12) throw new Exception("invalid stage");
    }, records.Add, (i, x, attempt) => {
        if (i == 1)
        {
            attempt("Synthetic.Index(int)");
            throw new MissingMethodException("Method not found: Int32 Synthetic.Index(Int32)");
        }
        if (i == 7) throw new TypeLoadException("Synthetic.Http");
        return RuntimeChecks.Run(i, x, attempt);
    });
    throw new Exception("BCL failures ignored");
}
catch (AggregateException errors)
{
    string report = string.Join("\n", records);
    if (attempted != 12 || records.FindAll(line => line.StartsWith("PASS ")).Count != 10 ||
        errors.InnerExceptions.Count != 2 || !records.Contains("PASS 12") ||
        !report.Contains("target: Synthetic.Index(int)") || !report.Contains("0x80131513") ||
        !report.Contains("MissingMethodException.Message: Method not found: Int32 Synthetic.Index(Int32)") ||
        !report.Contains("TypeLoadException: Synthetic.Http") || !report.Contains("RuntimeChecks.RunAll") ||
        errors.InnerExceptions[0].Data["BCL.Index"] is not 1)
        throw new Exception(report);
    Console.WriteLine("SYNTHETIC FAILURES ONLY / 10 of 12 passed / Godot skipped");
    Console.WriteLine(report);
}
