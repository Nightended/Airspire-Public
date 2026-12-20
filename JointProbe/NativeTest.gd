extends SceneTree

func _initialize():
    call_deferred("check")

func check():
    var host_check = load("res://HostCheck.gd").new()
    root.add_child(host_check)
    var bases = "Label,RichTextLabel,Node,Control,Control,Control,Control"
    # Desktop GDScript substitute checks the callback contract. iOS uses RoundNode.
    var adapter = func(parent, key): return parent.is_inside_tree() and parent.marker == key
    if host_check.verify(bases+",Node",adapter) != "BASE MISMATCH" or host_check.verify(bases,adapter) != "HOST 7/7 x2   ERX 14   ADAPTER 14":
        quit(1)
        return
    host_check.free()
    print("HOST PASS")
    var lab = load("res://NativeLab.gd").new()
    root.add_child(lab)
    var primary = lab.log_path
    lab.log_path = ""
    lab.record("fallback test")
    if not lab.status.text.ends_with(" LOCAL") or not FileAccess.get_file_as_string(lab.fallback_path).contains("fallback test"):
        quit(1)
        return
    lab.log_path = primary
    lab.configure("guard test", "missing_symbol")
    if await lab.run("FMOD") or not lab.status.text.contains("FMOD HOST FAIL missing_symbol") or lab.busy:
        quit(1)
        return
    lab.configure("desktop", "")
    for mode in ["Spine", "FMOD", "Both"]:
        if not await lab.run(mode):
            quit(1)
            return
    var log_text = FileAccess.get_file_as_string(primary)
    if not log_text.contains("guard test") or not log_text.contains("Spine OK + FMOD OK"):
        quit(1)
        return
    var path = OS.get_environment("AIRSPIRE_TEST_PACK")
    if not path.is_empty():
        var probe = load("res://PackCheck.gd").new()
        root.add_child(probe)
        var result = probe.check(path)
        print("PACK ", result)
        if result != "MOUNT OK   READ 6/6   JSON 2/2\nCPU   S3TC OK   BPTC OK" or probe.check(path) != "RESTART REQUIRED":
            quit(1)
            return
        var conflict = load("res://PackCheck.gd").new()
        if not conflict.check(path).begins_with("PATH CONFLICT") or conflict.mounted:
            quit(1)
            return
        conflict.free()
        var original = probe.images[0]
        var changed = original.duplicate()
        var pixel = changed.get_pixel(0, 0)
        pixel.a = 1.0 if pixel.a < 0.5 else 0.0
        changed.set_pixel(0, 0, pixel)
        if probe.compare_pixels(original, original.duplicate()) != "OK" or not probe.compare_pixels(original, changed).begins_with("DIFF"):
            quit(1)
            return
        if OS.get_environment("AIRSPIRE_TEST_GPU") == "1":
            if not probe.can_render():
                quit(1)
                return
            probe.call_deferred("render_checks")
            while probe.get("gpu_result") == "":
                await process_frame
            if probe.gpu_result != "GPU   S3TC OK   BPTC OK":
                quit(1)
                return
        probe.queue_free()
        if not await lab.run("Both"):
            quit(1)
            return
        lab.enable_assets(Callable())
        if not lab.hide_assets_if_idle() or lab.assets.visible:
            quit(1)
            return
        lab.toggle_assets()
        if not lab.assets.visible or not await lab.assets.run("Run All"):
            quit(1)
            return
        for mode in ["Atlas","Spine","FMOD","Font"]:
            if not await lab.assets.run(mode):
                quit(1)
                return
    print("NATIVE PASS")
    quit(0)
