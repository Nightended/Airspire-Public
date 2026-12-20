extends CanvasLayer

const BASE = "res://animations/vfx/vfx_laser/laser."
const FONT = "res://.godot/imported/SourceHanSerifSC-Medium.otf-8b1ba143f94f2163fdbd47c3f56634f6.fontdata"
const EVENT = "event:/sfx/ui/clicks/ui_hover"
const TYPES = ["Atlas", "Spine", "FMOD", "Font"]
var lab
var controls = []
var summary: Label
var sample: Label
var running := false
var memory_reader: Callable
var refs = []
var regions = []
var banks = []
var sprite
var event
var fm
var passed := false

func _ready():
    layer = 3
    lab = get_parent()
    var panel = ColorRect.new()
    panel.color = Color(0.10,0.12,0.16)
    panel.position = Vector2(24,389)
    panel.size = Vector2(592,86)
    add_child(panel)
    for key in ["Run All"] + TYPES:
        var b = Button.new()
        b.position = Vector2(32+116*controls.size(),395)
        b.size = Vector2(112,38)
        b.text = key
        b.pressed.connect(run.bind(key))
        controls.append(b)
        add_child(b)
    summary = Label.new()
    summary.position = Vector2(32,440)
    summary.add_theme_font_size_override("font_size",14)
    summary.text = "Real resources   /   two rounds"
    add_child(summary)
    sample = Label.new()
    sample.position = Vector2(400,435)
    sample.add_theme_font_size_override("font_size",20)
    add_child(sample)

func memory():
    var n = int(memory_reader.call()) if memory_reader.is_valid() else OS.get_static_memory_usage()
    return "%.1f MiB" % (n/1048576.0) if n > 0 else "n/a"

func note(text):
    lab.record("R " + text + " | " + memory())

func page():
    var path = "res://images/atlases/potion_outline_atlas.sprites/ambergris.tres"
    var source = "res://images/atlases/potion_outline_atlas.png"
    if not ResourceLoader.get_dependencies(path).has(source):
        return "DEPENDENCY"
    var region = ResourceLoader.load(path)
    if not region is AtlasTexture or not region.atlas or region.atlas != ResourceLoader.load(source):
        return "PAGE"
    regions.append(region)
    refs.append(weakref(region))
    refs.append(weakref(region.atlas))
    if region.region != Rect2(1,1,80,80) or region.atlas.get_size() != Vector2(164,2770):
        return "REGION"
    var image = region.get_image()
    if not image or image.get_size()!=Vector2i(80,80) or not image.get_used_rect().has_area():
        return "IMAGE"
    return "OK"

func spine():
    if not ClassDB.class_exists("SpineSprite"):
        return "PLUGIN"
    var atlas = ResourceLoader.load(BASE+"atlas")
    var skel = ResourceLoader.load(BASE+"skel")
    if not atlas or not skel or atlas.get_source_path() != BASE+"atlas":
        return "FILES"
    refs.append(weakref(atlas))
    refs.append(weakref(skel))
    var pages = atlas.get_textures()
    if pages.size()!=1 or not pages[0] or pages[0] != ResourceLoader.load(BASE+"png"):
        return "DEPENDENCY"
    var data = ClassDB.instantiate("SpineSkeletonDataResource")
    data.set_atlas_res(atlas)
    data.set_skeleton_file_res(skel)
    if not data.is_skeleton_data_loaded() or not data.find_animation("animation"):
        return "DATA"
    refs.append(weakref(data))
    sprite = ClassDB.instantiate("SpineSprite")
    sprite.position = Vector2(-10000,-10000)
    add_child(sprite)
    sprite.set_skeleton_data_res(data)
    var track = sprite.get_animation_state().set_animation("animation",true,0)
    if not track:
        return "TRACK"
    var start = track.get_track_time()
    await get_tree().create_timer(0.45).timeout
    var elapsed = track.get_track_time()-start
    note("Spine %d bones %.2f s" % [data.get_bones().size(),elapsed])
    return "OK" if elapsed > 0.1 and track.was_applied() else "MOTION"

func audio():
    if not lab.audio_missing.is_empty() or not Engine.has_singleton("FmodServer"):
        return "PLUGIN"
    fm = Engine.get_singleton("FmodServer")
    if not fm.get_all_banks().is_empty():
        return "BANK BUSY"
    for key in ["Master","Master.strings","sfx"]:
        note("loading "+key)
        var bank = fm.load_bank("res://banks/desktop/"+key+".bank",0)
        if not bank or not bank.is_valid():
            return "BANK "+key
        banks.append(bank)
    fm.update()
    var events = fm.get_all_event_descriptions()
    note("Banks 3 events %d" % events.size())
    if events.size()!=606 or banks[1].get_string_count()<=0 or not fm.check_event_path(EVENT):
        return "EVENTS"
    event = fm.create_event_instance(EVENT)
    if not event or not event.is_valid():
        return "INSTANCE"
    event.set_volume(0.10)
    event.start()
    var played = false
    var end = Time.get_ticks_msec()+2500
    while Time.get_ticks_msec()<end:
        fm.update()
        var state = event.get_playback_state()
        if state == 0:
            played = true
        if state == 2 and played:
            return "OK"
        await get_tree().process_frame
    return "PLAYBACK"

func font_test():
    var font = ResourceLoader.load(FONT)
    if not font:
        return "LOAD"
    refs.append(weakref(font))
    var text = "中文显示测试"
    for i in range(text.length()):
        if not font.has_char(text.unicode_at(i)):
            return "GLYPH"
    sample.add_theme_font_override("font",font)
    sample.text = text
    await get_tree().create_timer(0.7).timeout
    note("Font "+font.get_font_name())
    return "OK" if sample.get_minimum_size().x > 0 else "LAYOUT"

func release_all():
    sample.text = ""
    sample.remove_theme_font_override("font")
    if is_instance_valid(sprite):
        sprite.free()
    sprite = null
    if event and event.is_valid():
        event.stop(1)
        event.release()
    event = null
    banks.clear()
    regions.clear()
    if fm:
        fm.update()
    await get_tree().process_frame
    await get_tree().process_frame
    var retained = 0
    for ref in refs:
        if ref.get_ref():
            retained += 1
    refs.clear()
    var count = fm.get_all_banks().size() if fm else 0
    fm = null
    note("release refs %d banks %d" % [retained,count])
    return retained==0 and count==0

func run(mode):
    if running or lab.busy:
        return false
    running = true
    passed = true
    var baseline = true
    var keys = TYPES if mode=="Run All" else [mode]
    for b in controls + lab.buttons:
        b.disabled = true
    summary.text = "Starting " + mode
    if mode in ["Run All","Spine","FMOD"]:
        var registered = await lab.run("Both" if mode=="Run All" else mode)
        if not registered:
            baseline = false
            passed = false
    lab.busy = true
    for b in lab.buttons:
        b.disabled = true
    note("footprint" if memory_reader.is_valid() else "Godot static memory")
    var totals = []
    for round_id in [1,2]:
        var start = Time.get_ticks_msec()
        var results = []
        for key in keys:
            summary.text = "Round %d / %s" % [round_id,key]
            note(summary.text)
            var before = Time.get_ticks_msec()
            var result
            match key:
                "Atlas": result = page()
                "Spine": result = await spine()
                "FMOD": result = await audio()
                "Font": result = await font_test()
            var line = key+" "+str(result)
            note(line+" %d ms" % (Time.get_ticks_msec()-before))
            if result!="OK":
                passed = false
                results.append(line)
        if not await release_all():
            passed = false
            results.append("RELEASE")
        totals.append("R%d %s" % [round_id,"OK" if results.is_empty() else ",".join(results)])
        note(totals[-1]+" %d ms" % (Time.get_ticks_msec()-start))
    var report = mode + ("" if baseline else " BASE FAIL") + (" PASS  " if passed else " FAIL  ") + "  ".join(totals)
    summary.text = report.left(64)
    if report.length()>64:
        summary.text = report.left(50)+"... see log"
    lab.record("Details in Airspire-Native.txt" if report.length()>64 else report)
    lab.busy = false
    running = false
    for b in controls + lab.buttons:
        b.disabled = false
    return passed
