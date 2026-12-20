extends Control

const MINT := Color("68dfc4")
const INK := Color("112932")
const DIM := Color("84a6b5")
const RADIUS := 50.0
const TARGETS := [
	Vector2(0.12, 0.15), Vector2(0.88, 0.15), Vector2(0.5, 0.5),
	Vector2(0.12, 0.85), Vector2(0.88, 0.85)
]
var hits := 0
var misses := 0
var resumes := 0
var last := Vector2(-1, -1)
var elapsed := 0.0


func _ready() -> void:
	resized.connect(reset)
	if "--self-test" in OS.get_cmdline_user_args():
		call_deferred("test_input")


func reset() -> void:
	hits = 0
	misses = 0
	last = Vector2(-1, -1)
	queue_redraw()


func _notification(what: int) -> void:
	if what == NOTIFICATION_APPLICATION_RESUMED:
		resumes += 1
		queue_redraw()


func _process(delta: float) -> void:
	elapsed += delta
	if elapsed >= 0.5:
		elapsed = 0.0
		queue_redraw()


func _input(event: InputEvent) -> void:
	if event is InputEventScreenTouch and event.pressed and not event.canceled:
		register_tap(event.position)
	elif event is InputEventMouseButton and event.button_index == MOUSE_BUTTON_LEFT and event.pressed:
		register_tap(event.position)


func register_tap(point: Vector2) -> void:
	if hits == TARGETS.size():
		reset()
		return
	last = point
	if point.distance_to(size * TARGETS[hits]) <= RADIUS:
		hits += 1
	else:
		misses += 1
	queue_redraw()


func line_at(y: float, text: String, point_size: int, tint: Color) -> void:
	draw_string(ThemeDB.fallback_font, Vector2(0, y), text,
			HORIZONTAL_ALIGNMENT_CENTER, size.x, point_size, tint)


func _draw() -> void:
	var complete := hits == TARGETS.size()
	var center := size.y * 0.5
	line_at(center - 132, "AIRSPIRE     /     INPUT TEST", 20, DIM)
	var title := "Tap the bright target" if not complete else "Passed   /   Tap to restart"
	line_at(center - 86, title, 32, Color.WHITE)
	for i in range(TARGETS.size()):
		var point: Vector2 = size * TARGETS[i]
		var tint := MINT if i <= hits else DIM
		draw_circle(point, RADIUS, MINT if i == hits else INK)
		draw_circle(point, RADIUS, tint, false, 3.0, true)
		draw_string(ThemeDB.fallback_font, point + Vector2(-RADIUS, 10),
				"OK" if i < hits else str(i + 1), HORIZONTAL_ALIGNMENT_CENTER,
				RADIUS * 2, 28, INK if i == hits else tint)
	if last.x >= 0:
		draw_circle(last, 7, Color("f7ad64"), false, 3.0, true)
	line_at(center + 99, "%d / 5     Misses %d     Resumes %d" % [hits, misses, resumes], 22, MINT)
	var pixels := DisplayServer.window_get_size()
	line_at(center + 139, "%d x %d     %d FPS" % [pixels.x, pixels.y, Engine.get_frames_per_second()], 18, DIM)


func test_input() -> void:
	var icon_path: String = ProjectSettings.get_setting("application/config/icon", "")
	var icon := Image.load_from_file(icon_path)
	if icon == null or icon.get_size() != Vector2i(1024, 1024) or icon.detect_alpha() != Image.ALPHA_NONE:
		push_error("Expected an opaque 1024 x 1024 app icon at " + icon_path)
		get_tree().quit(1)
		return
	print("Airspire icon check passed")
	reset()
	register_tap(Vector2.ZERO)
	if misses != 1 or hits != 0:
		get_tree().quit(1)
		return
	for target in TARGETS:
		var touch := InputEventScreenTouch.new()
		touch.position = size * target
		touch.pressed = true
		_input(touch)
		touch.pressed = false
		_input(touch)
	if hits != 5 or misses != 1:
		get_tree().quit(1)
		return
	register_tap(Vector2.ZERO)
	if hits != 0 or misses != 0:
		get_tree().quit(1)
		return
	print("Airspire input checks passed")
	get_tree().quit(0)
