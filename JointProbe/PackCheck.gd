extends Node

# Windows v0.115.0. Only data fingerprints, no scene or script loading.
const PROBES = [
    ["OVER 2 GiB", "res://packages.lock.json", 4045, "0cfe170eddff6455aeb930a004baa7a3ab6cf0f19082c9ffc6894c8ac77945f5"],
    ["ZH", "res://localization/zhs/achievements.json", 4216, "d07bff2ae6b184bdeb448164aa9f47d5efb7789cfe141ec895d7c00291ac2d99"],
    ["BANK", "res://banks/desktop/Master.strings.bank", 33276, "8cda1c13ac5084e26c3abe82956d188e8eaccdac0a992c261361bdd20ff13b08"],
    ["SPINE", "res://.godot/imported/adrenaline.skel-5b5fb9ca2ce0ba979c6149f34652c438.spskel", 3849, "7d055a7923ba5027646976cba5d6939115ea416c4da2ff9b0ac8fb3d131088d6"],
    ["S3TC", "res://.godot/imported/ancient_outline.png-916d35477201554d61750a11cbdab1e8.s3tc.ctex", 16436, "4794ce94bc14fc09ea29e5514a3d38f8d72a64131a266c3a59ca231d725d9416"],
    ["BPTC", "res://.godot/imported/ancient.png-cdaf49fb57ad91eb8e3a8252f5b5cc64.bptc.ctex", 16436, "425c41a847f6d43ba07c57bbe686f92142be12373c1d843819478d95e7ee6d4e"],
]
var images := []
var gpu_result := ""
var checked := false
var attempted := false
var mounted := false

func decode_block(data, format):
    # Exact, hash-pinned GST2 fixtures: 128x128, one raw block level, no mipmaps.
    if data.size() != 16436 or data.decode_u32(48) != format:
        return "HEADER"
    var image = Image.create_from_data(128, 128, false, format, data.slice(52))
    if image == null or image.is_empty():
        return "IMAGE"
    var error = image.decompress()
    if error != OK:
        return "ERR " + str(error)
    if image.is_compressed():
        return "STILL COMPRESSED"
    image.convert(Image.FORMAT_RGBA8)
    if image.get_data().size() != 65536:
        return "SIZE"
    images.append(image)
    return "OK"

func check(path):
    if attempted:
        return "RESTART REQUIRED"
    for row in PROBES:
        if FileAccess.file_exists(row[1]):
            return "PATH CONFLICT " + row[0]
    attempted = true
    mounted = ProjectSettings.load_resource_pack(path, false)
    if not mounted:
        return "MOUNT FAILED"
    var codecs = []
    for row in PROBES:
        var file = FileAccess.open(row[1], FileAccess.READ)
        if not file or file.get_length() != row[2]:
            return "MOUNT OK / SIZE " + row[0]
        var data = file.get_buffer(row[2])
        file.close()
        var digest = HashingContext.new()
        digest.start(HashingContext.HASH_SHA256)
        digest.update(data)
        if digest.finish().hex_encode() != row[3]:
            return "MOUNT OK / SHA256 " + row[0]
        if row[0] in ["ZH", "OVER 2 GiB"] and typeof(JSON.parse_string(data.get_string_from_utf8())) != TYPE_DICTIONARY:
            return "MOUNT OK / JSON " + row[0]
        if row[0] in ["S3TC", "BPTC"]:
            var format = Image.FORMAT_DXT5 if row[0] == "S3TC" else Image.FORMAT_BPTC_RGBA
            codecs.append(row[0] + " " + decode_block(data, format))
    checked = true
    return "MOUNT OK   READ 6/6   JSON 2/2\nCPU   " + "   ".join(codecs)

# Compare the full RGBA surface, including alpha. No artwork leaves this viewport.
func compare_pixels(source, actual):
    if actual == null or actual.is_empty() or source.get_size() != actual.get_size():
        return "READBACK"
    actual.convert(Image.FORMAT_RGBA8)
    var expected = source.get_data()
    var received = actual.get_data()
    var different = 0
    var peak = 0
    var varied = false
    for i in range(expected.size()):
        var delta = abs(int(expected[i]) - int(received[i]))
        if delta > 2:
            different += 1
            peak = max(peak, delta)
        if expected[i] != expected[i % 4]:
            varied = true
    if not varied:
        return "FLAT"
    if different:
        return "DIFF %d max %d" % [different, peak]
    return "OK"

func can_render():
    return checked and images.size() == 2 and is_inside_tree()

func render_checks():
    if not can_render():
        gpu_result = "GPU INPUT FAIL"
        return
    var results = []
    var material = ShaderMaterial.new()
    material.shader = Shader.new()
    material.shader.code = "shader_type canvas_item; render_mode unshaded, blend_disabled; void fragment(){COLOR=texture(TEXTURE,UV);}"
    for i in range(2):
        var view = SubViewport.new()
        view.size = Vector2i(128, 128)
        view.disable_3d = true
        view.transparent_bg = true
        view.render_target_update_mode = SubViewport.UPDATE_ONCE
        var sprite = Sprite2D.new()
        sprite.centered = false
        sprite.texture_filter = CanvasItem.TEXTURE_FILTER_NEAREST
        sprite.texture = ImageTexture.create_from_image(images[i])
        sprite.material = material
        view.add_child(sprite)
        add_child(view)
        await RenderingServer.frame_post_draw
        var actual = view.get_texture().get_image()
        view.queue_free()
        var label = "S3TC" if i == 0 else "BPTC"
        results.append(label + " " + compare_pixels(images[i], actual))
    images.clear()
    gpu_result = "GPU   " + "   ".join(results)
    print(gpu_result)
