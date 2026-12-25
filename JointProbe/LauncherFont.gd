extends SceneTree

func _initialize() -> void:
	var files := OS.get_cmdline_user_args()
	if files.size() != 2:
		push_error("Expected an input font and an output resource")
		quit(1)
		return
	var font := FontFile.new()
	if font.load_dynamic_font(files[0]) != OK or not font.has_char(0x4E2D):
		push_error("Could not load the launcher CJK font")
		quit(1)
		return
	if ResourceSaver.save(font, files[1], ResourceSaver.FLAG_COMPRESS) != OK:
		push_error("Could not save the launcher font resource")
		quit(1)
		return
	quit()
