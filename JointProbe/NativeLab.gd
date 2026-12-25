extends VBoxContainer

const WAV = "res://samples/tone.wav"
var status: Label
var log_path := "user://Airspire-Native.txt"
var fallback_path := "user://Airspire-Native-fallback.txt"
var busy := false
var mounted := false
var buttons := []
var texture: ImageTexture
var preview: Control

var audio_missing := "host unchecked" if OS.has_feature("ios") else ""

func configure(label, missing):
    audio_missing = missing
    record(label + (" FMOD unresolved " + missing if missing else " FMOD symbols OK"))

var assets

func hide_assets_if_idle():
    if busy or (assets and assets.running):
        return false
    if assets:
        assets.hide()
    return true

func toggle_assets():
    if assets and not assets.running:
        assets.visible = not assets.visible

func enable_assets(reader: Callable):
    if assets:
        return
    assets = load("res://AssetLab.gd").new()
    assets.memory_reader = reader
    add_child(assets)

func _ready():
    if OS.has_feature("ios"):
        var docs = OS.get_environment("AIRSPIRE_DOCUMENTS")
        log_path = docs.path_join("Airspire-Native.txt") if docs.begins_with("/") else ""
    status = Label.new()
    status.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
    status.add_theme_font_size_override("font_size", 14)
    add_child(status)
    var row = HFlowContainer.new()
    add_child(row)
    for mode in ["Spine", "FMOD", "Both"]:
        var button = Button.new()
        button.text = mode
        button.custom_minimum_size = Vector2(44, 44)
        button.size_flags_horizontal = Control.SIZE_EXPAND_FILL
        button.pressed.connect(run.bind(mode))
        buttons.append(button)
        row.add_child(button)
    preview = Control.new()
    preview.custom_minimum_size.y = 60
    preview.hide()
    add_child(preview)

func record(message):
    status.text = message
    print("NATIVE ", message)
    var line = Time.get_datetime_string_from_system() + " M2.8b.8 " + message
    var error = append_log(log_path, line)
    if error != OK:
        var detail = " LOG " + str(error)
        var fallback = append_log(fallback_path, line + detail)
        status.text += detail + (" LOCAL" if fallback == OK else " FAIL " + str(fallback))

func append_log(path, line):
    if path.is_empty():
        return ERR_FILE_BAD_PATH
    var file = FileAccess.open(path, FileAccess.READ_WRITE if FileAccess.file_exists(path) else FileAccess.WRITE)
    if not file:
        return FileAccess.get_open_error()
    file.seek_end()
    file.store_line(line)
    file.flush()
    var result = file.get_error()
    file.close()
    return result

# The host mounts the game after Godot startup, so its FmodManager autoload
# never runs. Supply its update and notification hooks only for game boot.
var game_audio: Object

func _process(_delta):
    if is_instance_valid(game_audio):
        game_audio.call("update")

func _notification(what):
    if is_instance_valid(game_audio) and game_audio.has_method("notification"):
        game_audio.call("notification", what)

func boot_plugins():
    if busy or mounted or not audio_missing.is_empty():
        return "Restart with both plugins available"
    var folder = OS.get_executable_path().get_base_dir() if OS.has_feature("ios") else ProjectSettings.globalize_path("res://")
    mounted = ProjectSettings.load_resource_pack(folder.path_join("Native.pck"), false)
    if not mounted:
        return "Native.pck"
    for key in ["spine", "fmod"]:
        record("Boot " + key)
        var code = GDExtensionManager.load_extension("res://" + key + ".gdextension")
        if code != GDExtensionManager.LOAD_STATUS_OK and code != GDExtensionManager.LOAD_STATUS_ALREADY_LOADED:
            return key + " " + str(code)
    if not get_node_or_null("/root/FmodManager") and Engine.has_singleton("FmodServer"):
        var server = Engine.get_singleton("FmodServer")
        if server.has_method("update"):
            game_audio = server
            process_mode = Node.PROCESS_MODE_ALWAYS
            set_process(true)
            print("Airspire startup: FMOD update active")
    return "OK"

func run(mode):
    if busy:
        return false
    busy = true
    for b in buttons:
        b.disabled = true
    if not mounted:
        var folder = OS.get_executable_path().get_base_dir() if OS.has_feature("ios") else ProjectSettings.globalize_path("res://")
        record("Mounting Native.pck")
        mounted = ProjectSettings.load_resource_pack(folder.path_join("Native.pck"), false)
    var results = []
    var ok = mounted
    if mounted:
        for key in ["Spine", "FMOD"]:
            if mode != "Both" and mode != key:
                continue
            if key == "FMOD" and not audio_missing.is_empty():
                results.append("FMOD HOST FAIL " + audio_missing)
                ok = false
                continue
            record(key + " loading")
            var path = "res://" + key.to_lower() + ".gdextension"
            var code = GDExtensionManager.load_extension(path)
            var result = "LOAD " + str(code)
            if code == GDExtensionManager.LOAD_STATUS_FAILED:
                result = "LOAD FAILED " + path
            if code == GDExtensionManager.LOAD_STATUS_OK or code == GDExtensionManager.LOAD_STATUS_ALREADY_LOADED:
                record(key + " registered")
                if key == "Spine":
                    result = await spine()
                else:
                    result = await check_audio()
            ok = ok and result == "OK"
            results.append(key + " " + str(result))
            record(results[-1])
    record(" + ".join(results) if mounted else "Native.pck mount failed")
    busy = false
    for b in buttons:
        b.disabled = false
    return ok

func spine():
    if not ClassDB.class_exists("SpineSprite"):
        return "CLASS"
    if not texture:
        var image = Image.load_from_file("res://samples/bar.png")
        if not image:
            return "PNG"
        texture = ImageTexture.create_from_image(image)
        texture.take_over_path("res://samples/bar.png")
    var atlas = ClassDB.instantiate("SpineAtlasResource")
    var file = ClassDB.instantiate("SpineSkeletonFileResource")
    if atlas.load_from_atlas_file("res://samples/bar.atlas") != OK or file.load_from_file("res://samples/bar.spine-json") != OK:
        return "FILES"
    var data = ClassDB.instantiate("SpineSkeletonDataResource")
    data.set_atlas_res(atlas)
    data.set_skeleton_file_res(file)
    if not data.is_skeleton_data_loaded():
        return "DATA"
    var sprite = ClassDB.instantiate("SpineSprite")
    preview.show()
    await get_tree().process_frame
    sprite.position = preview.size * 0.5
    sprite.scale = Vector2(2, 2)
    preview.add_child(sprite)
    sprite.set_skeleton_data_res(data)
    var state = sprite.get_animation_state()
    var sk = sprite.get_skeleton()
    var arm = sk.find_bone("arm")
    if not arm or not state.set_animation("swing", true, 0):
        sprite.free()
        preview.hide()
        return "TRACK"
    state.update(0.0)
    state.apply(sk)
    var start = arm.get_rotation()
    state.update(0.5)
    state.apply(sk)
    var end = arm.get_rotation()
    record("Spine arm %s -> %s" % [start, end])
    await get_tree().create_timer(1.1).timeout
    var moved = abs(arm.get_rotation() - end) > 0.01
    sprite.free()
    preview.hide()
    return "OK" if moved and is_equal_approx(start, -30.0) and is_equal_approx(end, 30.0) else "MOTION"

func check_audio():
    if not Engine.has_singleton("FmodServer"):
        return "SERVER"
    var fm = Engine.get_singleton("FmodServer")
    var wav = fm.load_file_as_sound(WAV)
    if not wav:
        return "WAV"
    var snd = fm.create_sound_instance(WAV)
    var result = "INSTANCE"
    if snd and snd.is_valid():
        snd.play()
        snd.set_volume(0.15)
        fm.update()
        await get_tree().create_timer(0.08).timeout
        var playing = snd.is_playing()
        snd.set_paused(true)
        fm.update()
        await get_tree().create_timer(0.55).timeout
        # The 500 ms clip must outlive a 550 ms hold. FmodSound has no pause getter.
        fm.update()
        var held = snd.is_playing()
        snd.set_paused(false)
        fm.update()
        await get_tree().create_timer(0.15).timeout
        var resumed = snd.is_playing()
        await get_tree().create_timer(0.55).timeout
        fm.update()
        var ended = not snd.is_playing()
        record("FMOD play/hold/resume/end %s/%s/%s/%s" % [playing, held, resumed, ended])
        snd.release()
        snd = fm.create_sound_instance(WAV)
        if not snd or not snd.is_valid():
            fm.unload_file(WAV)
            return "SECOND INSTANCE"
        snd.play()
        snd.set_volume(0.15)
        fm.update()
        await get_tree().create_timer(0.08).timeout
        var replay = snd.is_playing()
        snd.stop()
        fm.update()
        var stopped = not snd.is_playing()
        record("FMOD replay/stop %s/%s" % [replay, stopped])
        result = "OK" if playing and held and resumed and ended and replay and stopped else "CHANNEL"
        snd.release()
    fm.unload_file(WAV)
    return result
