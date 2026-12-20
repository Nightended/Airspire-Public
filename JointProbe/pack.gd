extends SceneTree

# Isolated project. No scene or pack from this directory is exported into the app.
func _initialize() -> void:
    var samples := OS.get_cmdline_user_args()
    if samples.size() != 2:
        quit(1)
        return
    for i in range(2):
        var id := "A" if i == 0 else "B"
        var path := "res://airspire_lab/" + id + ".tscn"
        if ResourceLoader.exists(path) or not ProjectSettings.load_resource_pack(samples[i], false):
            push_error("Cannot independently mount " + id)
            quit(2)
            return
        var packed := load(path) as PackedScene
        if not packed:
            quit(3)
            return
        var node := packed.instantiate()
        if node.name != "Sample" + id or node.get_node("Result").text != str(i + 8) or not (node.get_node("Swatch").texture is GradientTexture2D):
            node.free()
            quit(4)
            return
        node.free()
    print("AIRSPIRE TWO PCK SCENES OK")
    quit(0)
