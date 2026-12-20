using System.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

// Pinned Windows 0.115.0. Derived from the local Mobile particle limits:
// 300 steps per emitter, 3000 per scene, minimum 1 Hz, interpolated only.
// (zero-based line, Hz) pairs. Negative Hz inserts a missing fixed_fps setting.
// No game assets are embedded. Check the aggregate of all adjusted scene hashes
// against the reference tool before adding any diagnostic overrides.
internal static class ParticlePlan
{
    internal const string Menu = "res://scenes/backgrounds/main_menu_bg.tscn";
    static readonly (string Path,long Offset,int Size,int[] Rates)[] Plan = {
        ("res://scenes/backgrounds/fake_merchant_event_encounter/layers/fake_merchant_event_encounter_bg_00_a.tscn",2144943136L,11467,new int[]{233,-21,242,-21}),
        ("res://scenes/backgrounds/main_menu_bg.tscn",2147779442L,7916,new int[]{147,1,162,1}),
        ("res://scenes/backgrounds/queen_boss/queen_boss_background.tscn",2145710256L,23405,new int[]{392,-21,401,-25,410,-21,419,-25}),
        ("res://scenes/backgrounds/the_insatiable_boss/the_insatiable_boss_background.tscn",2147261616L,107882,new int[]{1748,2,1760,5,1772,8,1784,8,1845,20,1858,20,1871,13,1945,20,1958,20,1971,13,2050,20,2064,20,2078,13,2160,20,2174,20,2188,13,2268,20,2282,20,2296,13,2377,20,2391,20,2405,13,2442,5,2454,5,2466,8,2479,8,2492,13,2587,8,2600,8,2637,8,2694,8,2707,8,2744,8,2780,1,2854,20,2868,20,2883,13,2965,20,2979,20,2994,13,3076,20,3090,20,3105,13,3133,20}),
        ("res://scenes/backgrounds/vantom_boss/vantom_boss_background.tscn",2147515695L,18738,new int[]{345,18,358,18,371,18,384,18,397,18,410,18,423,18,436,18,449,18,462,18,475,18,488,18,501,18}),
        ("res://scenes/backgrounds/waterfall_giant_boss/layers/waterfall_giant_boss_bg_00_a.tscn",2147534433L,241359,new int[]{4289,4,4303,10,4316,10,4329,10,4343,10,4357,10,4370,6,4384,6,4398,6,4411,6,4422,6,4437,6,4449,6,4461,6,4474,6,4487,6,4500,6,4515,10,4530,6,4545,20,4558,22,4570,20,4622,20,4674,20,4752,20,4812,24,4914,24,4969,20,5091,10,5105,8,5118,13,5131,13,5145,13,5158,13,5196,10,5210,8,5235,20,5248,13,5262,6,5277,2,5303,6,5317,6,5355,6,5369,2,5395,6,5409,6,5423,6,5437,2,5465,6,5479,6,5544,10,5573,10,5602,10,5646,20,5776,24,5911,24,5956,24,6001,24,6137,24,6182,24,6239,24,6271,24,6287,20,6373,24,6386,24,6430,24,6443,24,6486,24,6499,24,6543,24,6556,24,6615,24,6647,24,6757,24,6770,24,6891,10,6905,8,6918,13,6931,13,6944,13,6958,6,6984,6,6998,6,7012,2}),
        ("res://scenes/events/background_scenes/neow.tscn",2149592837L,20154,new int[]{344,3,357,3,370,3}),
        ("res://scenes/events/background_scenes/nonupeipe.tscn",2149613894L,12456,new int[]{175,3,190,3,205,3,220,3,235,3,250,3,321,-20,331,-16}),
        ("res://scenes/events/background_scenes/orobas.tscn",2149626350L,16663,new int[]{298,-20,307,-20,316,-16,332,10}),
        ("res://scenes/events/background_scenes/pael.tscn",2149643013L,13080,new int[]{203,-20,213,-16,223,-16}),
        ("res://scenes/events/background_scenes/tezcatara.tscn",2149660617L,190239,new int[]{782,6,822,6,927,6,1036,6,1101,6,1166,6,1231,6,1296,6,1361,6,1426,6,1491,6,1556,6,1621,6,1686,6,1751,6,1816,6,1881,6,1946,6,2011,6,2076,6,2141,6,2206,6,2271,6,2336,6,2401,6,2466,6,2531,6,2596,6,2661,6,2726,6,2791,6,2856,6,2921,6,2986,6,3051,6,3116,6,3181,6,3246,6,3311,6,3376,6,3441,6,3506,6,3571,6,3636,6,3701,6,3766,6,3831,6,3896,6,3961,6,4026,6,4091,6,4156,6,4221,6,4286,6,4351,6,4416,6,4481,6,4546,6,4611,6,4676,6,4741,6,4806,6,4871,6,4936,6,5001,6,5066,6,5131,6,5196,6,5320,6,5385,6,5450,6,5515,6,5580,6,5645,6,5710,6}),
        ("res://scenes/events/background_scenes/vakuu.tscn",2149850856L,19303,new int[]{225,50,257,-20,266,-16,275,-20,284,-16}),
        ("res://scenes/events/custom/fake_merchant.tscn",2149895501L,13523,new int[]{235,-20,244,-20}),
        ("res://scenes/rest_site/glory_rest_site.tscn",2150199751L,29617,new int[]{568,50,657,-20,665,-20}),
        ("res://scenes/rest_site/hive_rest_site.tscn",2150262896L,47775,new int[]{732,50,979,7,992,7,1005,7,1012,-20,1020,-20,1028,-16}),
        ("res://scenes/rest_site/overgrowth_rest_site.tscn",2150314668L,44555,new int[]{826,50}),
        ("res://scenes/rest_site/underdocks_rest_site.tscn",2150369527L,31054,new int[]{664,50}),
        ("res://scenes/timeline_screen/timeline_screen.tscn",2151668701L,13147,new int[]{202,30,425,50}),
        ("res://scenes/vfx/events/byrdonis_nest_vfx.tscn",2152024468L,12909,new int[]{285,-20,313,-20,322,-13}),
        ("res://scenes/vfx/events/colorful_philosophers_vfx.tscn",2152037377L,17996,new int[]{374,-20,383,-16}),
        ("res://scenes/vfx/events/colossal_flower_vfx.tscn",2152055373L,18748,new int[]{368,-20,377,-20}),
        ("res://scenes/vfx/events/crystal_sphere_vfx.tscn",2152074121L,14399,new int[]{266,-20,275,-20,301,-15,310,-16}),
        ("res://scenes/vfx/events/dense_vegetation_vfx.tscn",2152090439L,12965,new int[]{275,-20}),
        ("res://scenes/vfx/events/doll_room_vfx.tscn",2152103404L,20304,new int[]{397,-20}),
        ("res://scenes/vfx/events/drowning_beacon_vfx.tscn",2152127792L,14882,new int[]{272,-20,281,-20}),
        ("res://scenes/vfx/events/hungry_for_mushrooms_vfx.tscn",2152167943L,20237,new int[]{467,-20}),
        ("res://scenes/vfx/events/morphic_grove_vfx.tscn",2152218373L,14057,new int[]{266,-20,357,-20}),
        ("res://scenes/vfx/events/potion_courier_vfx.tscn",2152232430L,19683,new int[]{380,-13,465,-20}),
        ("res://scenes/vfx/events/ranwid_the_elder_vfx.tscn",2152261135L,13601,new int[]{236,-20}),
        ("res://scenes/vfx/events/symbiote_vfx.tscn",2152305506L,36998,new int[]{966,-20}),
        ("res://scenes/vfx/events/tea_master_vfx.tscn",2152351808L,31482,new int[]{598,-13,607,-28,616,-20,625,-13,634,-11,720,-13,729,-28,738,-20,747,-13,756,-11}),
        ("res://scenes/vfx/events/the_future_of_potions_vfx.tscn",2152383290L,17534,new int[]{346,-20,359,-20}),
        ("res://scenes/vfx/events/the_legends_were_true_vfx.tscn",2152400824L,13329,new int[]{262,-20,271,-16}),
        ("res://scenes/vfx/events/this_or_that_vfx.tscn",2152414153L,15006,new int[]{294,-20}),
        ("res://scenes/vfx/events/trial_merchant_vfx.tscn",2152429159L,17514,new int[]{303,-20,330,-20,374,-20,383,-16}),
        ("res://scenes/vfx/events/trial_noble_vfx.tscn",2152446673L,18887,new int[]{334,-20,361,-20,405,-20,414,-16}),
        ("res://scenes/vfx/events/trial_nondescript_vfx.tscn",2152465560L,17312,new int[]{304,-20,331,-20,367,-20,376,-16}),
        ("res://scenes/vfx/events/trial_vfx.tscn",2152482872L,13993,new int[]{332,-20}),
        ("res://scenes/vfx/events/unrest_site_vfx.tscn",2152496865L,12048,new int[]{252,-20}),
    };
    internal static Dictionary<string,string> Build(Stream pack, bool noParticles, bool noBackground)
    {
        var scenes = new Dictionary<string,string>();
        var hashes = new StringBuilder();
        int changes = 0;
        foreach (var spec in Plan)
        {
            pack.Position = spec.Offset;
            byte[] bytes = new byte[spec.Size];
            pack.ReadExactly(bytes);
            string[] lines = Encoding.UTF8.GetString(bytes).Split('\n');
            for (int i=0; i<spec.Rates.Length; i+=2)
            {
                int line = spec.Rates[i], hz = spec.Rates[i+1];
                if (hz>0 && !lines[line].StartsWith("fixed_fps = ",StringComparison.Ordinal))
                    throw new InvalidDataException("PARTICLE SOURCE");
                lines[line] = "fixed_fps = " + Math.Abs(hz).ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + (hz<0 ? "\n"+lines[line] : "");
                changes++;
            }
            string text = string.Join("\n",lines);
            hashes.Append(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant());
            scenes.Add(spec.Path,text);
        }
        if (changes!=314 || scenes.Count!=39 ||
            Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(hashes.ToString()))) !=
            "D74041417F4ADA544716320E418A87913C09DAE9CF969EFBF15CDACA55DC623C")
            throw new InvalidDataException("PARTICLE PLAN");
        var menu = scenes[Menu].Split('\n');
        int particles=0, layers=0;
        bool emitter=false;
        for (int i=0; i<menu.Length; i++)
        {
            string line=menu[i];
            if (line.StartsWith("[",StringComparison.Ordinal))
            {
                emitter = line.StartsWith("[node ",StringComparison.Ordinal) &&
                    (line.Contains("type=\"GPUParticles2D\"") || line.Contains("type=\"CPUParticles2D\""));
                if (emitter && noParticles)
                {
                    menu[i]+="\nvisible = false\nemitting = false\nprocess_mode = 4";
                    particles++;
                }
                // Keep the logo and its children independent of both scenic layers.
                if (noBackground && line.Contains("type=\"SpineSprite\"") &&
                    line.Contains("parent=\"BgContainer\""))
                {
                    menu[i]+="\nvisible = false\nprocess_mode = 4";
                    layers++;
                }
            }
            if (noParticles && emitter && line.StartsWith("preprocess = ",StringComparison.Ordinal))
                menu[i]="preprocess = 0.0";
        }
        if ((noParticles && particles!=4) || (noBackground && layers!=2))
            throw new InvalidDataException("MENU EFFECT NODES");
        scenes[Menu]=string.Join("\n",menu);
        scenes.Add(Rocks, CombatRocks(pack));
        return scenes;
    }

    internal const string Rocks="res://scenes/vfx/vfx_decimillipede_rocks.tscn";

    // Build 33.1 trapped in GDScriptCompiler during scene loading. Drop the
    // embedded keyboard demo itself, not just its bindings: the text loader
    // compiles subresources before attaching nodes. C# Play drives all five.
    static string CombatRocks(Stream pack)
    {
        pack.Position=2153533683L;
        byte[] bytes=new byte[3644];
        pack.ReadExactly(bytes);
        if (Convert.ToHexString(SHA256.HashData(bytes)) !=
            "02BF6892535799C4A50AA4EE719F8FA34EB0AD911ED6391BF32D01D0C679984C")
            throw new InvalidDataException("ROCKS SOURCE");
        string source=Encoding.UTF8.GetString(bytes);
        int start=source.IndexOf("[sub_resource type=\"GDScript\"",StringComparison.Ordinal);
        int end=source.IndexOf("[node name=",StringComparison.Ordinal);
        return source.Remove(start,end-start).Replace("load_steps=4","load_steps=3")
            .Replace("script = SubResource(\"GDScript_yvbuj\")\n","");
    }

    // Same selection rule as Mobile: switches and property presence define the
    // shader. Keep the first self-contained example and prioritize frequent uses.
    internal const int EffectCount=571;
    internal static string[] ShaderPaths(Stream pack) =>
        MenuTexturePlan.Index(pack).Keys.Where(p=>p.EndsWith(".gdshader",StringComparison.Ordinal))
            .OrderBy(p=>p,StringComparer.Ordinal).Select(p=>"res://"+p).ToArray();

    static string Signature(string block)
    {
        var parts=new List<string>();
        foreach (string line in block.Split('\n'))
        {
            int pos=line.IndexOf(" = ",StringComparison.Ordinal);
            if (pos<1) continue;
            string name=line[..pos], value=line[(pos+3)..].TrimEnd();
            if (name is "script" or "resource_name" or "resource_local_to_scene") continue;
            bool flag=value is "true" or "false" || (value.Length>0 && value.All(c=>c>='0' && c<='9'));
            parts.Add(flag ? name+"="+value : name);
        }
        parts.Sort(StringComparer.Ordinal);
        return string.Join("\n",parts);
    }

    internal static IEnumerable<string> EffectScenes(Stream pack)
    {
        var variants=new Dictionary<string,(string Body,int Uses)>(StringComparer.Ordinal);
        var index=MenuTexturePlan.Index(pack);
        foreach (string path in index.Keys.OrderBy(p=>p,StringComparer.Ordinal))
        {
            if (!path.EndsWith(".tscn",StringComparison.Ordinal)) continue;
            string text=MenuTexturePlan.ReadText(pack,index[path]);
            if (!text.Contains("ParticleProcessMaterial")) continue;
            foreach (var item in Materials(text))
            {
                string key=Signature(item.Block);
                if (variants.TryGetValue(key,out var prior)) variants[key]=(prior.Body,prior.Uses+1);
                else variants.Add(key,(item.Body,1));
            }
        }
        if (variants.Count!=EffectCount || variants.Values.Sum(v=>v.Uses)!=1427)
            throw new InvalidDataException("EFFECT INVENTORY "+variants.Count+" / "+variants.Values.Sum(v=>v.Uses));
        return variants.OrderByDescending(p=>p.Value.Uses).ThenBy(p=>p.Key,StringComparer.Ordinal)
            .Select(p=>p.Value.Body);
    }

    internal static IEnumerable<string> WarmScenes(string text) => Materials(text).Select(m=>m.Body);

    // Isolate each menu process material and its dependencies in a one-particle
    // scene. No gameplay scripts, game nodes, external files or pre-simulation.
    internal static IEnumerable<(string Block,string Body)> Materials(string text)
    {
        var blocks=new List<(string Id,string Text)>();
        foreach (string block in text.Split("\n[",StringSplitOptions.None))
        {
            if (!block.StartsWith("sub_resource ",StringComparison.Ordinal)) continue;
            string id=block.Split('\n')[0].Split("id=\"")[1].Split('"')[0];
            blocks.Add((id,block));
            if (!block.StartsWith("sub_resource type=\"ParticleProcessMaterial\"",StringComparison.Ordinal)) continue;
            var body="\n[node name=\"Warm\" type=\"GPUParticles2D\"]\namount = 1\nprocess_material = SubResource(\""+id+"\")\n";
            for (int j=blocks.Count-1;j>=0;j--)
                if (body.Contains("SubResource(\""+blocks[j].Id+"\")"))
                    body="\n["+blocks[j].Text+"\n"+body;
            if (body.Contains("ExtResource(")) throw new InvalidDataException("WARM DEPENDENCY");
            if (body.Contains("script =") || body.Contains("GDScript")) throw new InvalidDataException("WARM SCRIPT");
            yield return (block,"[gd_scene format=3]\n"+body);
        }
    }
}
