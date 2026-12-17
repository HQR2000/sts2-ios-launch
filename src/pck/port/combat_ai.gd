extends CanvasLayer
## Single-player combat overlay. PortTouchInput already translates taps and drags into mouse events.
## Only the panel participates in GUI hit testing, so the rest of the combat HUD stays interactive.

const FONT := "res://themes/fonts/zhs/noto_sans_mono_cjksc_regular_shared.tres"
const GOLD := Color("f5d58b")
const MUTED := Color("b9cad7")
const COMPACT := Vector2(322, 104)
const EXPANDED := Vector2(576, 426)
const POLL_SECONDS := 0.1

var _panel: Panel
var _header: Label
var _auto: Button
var _pause: Button
var _body: Control
var _detail: Label
var _recommendation: Label
var _stats: Label
var _advice: Button
var _advising := false
var _replan: Button
var _since_poll := 0.0
var _offset := Vector2(0, 100) # from the top right of the safe area, below the game's top bar
var _drag_start := Vector2.ZERO
var _drag_offset := Vector2.ZERO
var _dragged := false


func _ready() -> void:
	layer = 100
	process_mode = Node.PROCESS_MODE_ALWAYS
	_panel = Panel.new()
	_panel.mouse_filter = Control.MOUSE_FILTER_STOP
	_panel.theme = Theme.new()
	if ResourceLoader.exists(FONT):
		_panel.theme.default_font = load(FONT)
	var box := StyleBoxFlat.new()
	box.bg_color = Color("101822f5")
	box.border_color = Color("ab9261")
	box.set_border_width_all(2)
	box.set_corner_radius_all(20)
	_panel.add_theme_stylebox_override("panel", box)
	add_child(_panel)

	_header = _label(_panel, Rect2(0, 0, 0, COMPACT.y), 30, GOLD)
	_header.horizontal_alignment = HORIZONTAL_ALIGNMENT_CENTER
	_header.mouse_filter = Control.MOUSE_FILTER_STOP
	_header.gui_input.connect(_on_header_input)
	_header.draw.connect(_draw_handle)
	_auto = _button(_panel, "自动打牌", "auto", Color("216355"))
	_pause = _button(_panel, "暂停", "pause", Color("963f38"))

	_body = Control.new()
	_body.mouse_filter = Control.MOUSE_FILTER_IGNORE
	_panel.add_child(_body)
	_detail = _label(_body, Rect2(24, 100, 528, 40), 24, MUTED)
	_recommendation = _label(_body, Rect2(24, 140, 528, 144), 29, Color.WHITE)
	_recommendation.vertical_alignment = VERTICAL_ALIGNMENT_TOP
	_recommendation.autowrap_mode = TextServer.AUTOWRAP_WORD_SMART
	_recommendation.max_lines_visible = 3
	_stats = _label(_body, Rect2(24, 284, 528, 42), 24, GOLD)
	_advice = _button(_body, "只看建议", "advise", Color("334e67"))
	_advice.position = Vector2(12, 330)
	_replan = _button(_body, "重新搜索", "replan")
	_replan.position = Vector2(200, 330)
	_button(_body, "加时 5 秒", "extend").position = Vector2(388, 330)

	_set_expanded(false)
	get_viewport().size_changed.connect(_place)
	_refresh()


func _label(parent: Control, rect: Rect2, font_size: int, color: Color) -> Label:
	var label := Label.new()
	label.mouse_filter = Control.MOUSE_FILTER_IGNORE
	label.clip_text = true
	label.max_lines_visible = 1
	label.text_overrun_behavior = TextServer.OVERRUN_TRIM_ELLIPSIS
	label.vertical_alignment = VERTICAL_ALIGNMENT_CENTER
	label.add_theme_font_size_override("font_size", font_size)
	label.add_theme_color_override("font_color", color)
	label.position = rect.position
	label.size = rect.size
	parent.add_child(label)
	return label


func _button(parent: Control, caption: String, action: String, color := Color("293748")) -> Button:
	var button := Button.new()
	button.text = caption
	button.focus_mode = Control.FOCUS_NONE
	button.size = Vector2(176, 84)
	button.add_theme_font_size_override("font_size", 28)
	button.add_theme_color_override("font_color", Color.WHITE)
	for state in ["normal", "hover", "pressed", "disabled"]:
		var box := StyleBoxFlat.new()
		box.bg_color = color.lightened(0.15) if state == "pressed" else color
		box.set_corner_radius_all(13)
		button.add_theme_stylebox_override(state, box)
	button.pressed.connect(_action.bind(action))
	parent.add_child(button)
	return button


func _process(delta: float) -> void:
	_since_poll += delta
	if _since_poll >= POLL_SECONDS:
		_since_poll = 0.0
		_refresh()


func _action(action: String) -> void:
	if Engine.has_meta("port_combat_ai_action"):
		if action == "advise" and _advising:
			action = "pause"
		Engine.get_meta("port_combat_ai_action").call(action)
	_refresh()


func _refresh() -> void:
	var status: Dictionary = {}
	if Engine.has_meta("port_combat_ai_status"):
		status = Engine.get_meta("port_combat_ai_status").call()
	visible = status.get("visible", false) and Engine.has_meta("port_combat_ai_action")
	if not visible:
		return
	_place() # safe insets may swap sides without changing the viewport size
	var searching: bool = status.get("searching", false)
	var mode: String = status.get("mode", "idle")
	_advising = mode == "advice"
	_advice.text = "停止建议" if _advising else "只看建议"
	_pause.visible = searching or mode == "auto"
	_auto.visible = not _pause.visible
	if not _body.visible:
		_header.text = "AI"
		return
	var state: String = {"idle": "待命", "advice": "仅建议", "auto": "自动打牌", "paused": "已暂停"}.get(mode, "")
	_header.text = "战斗 AI  ·  " + ("搜索中" if searching else state)
	_replan.disabled = searching
	_detail.text = status.get("detail", "")
	_recommendation.text = status.get("recommendation", "")
	if _recommendation.text.is_empty() and not searching and mode == "idle":
		_recommendation.text = "点「只看建议」查看出牌顺序，或点「自动打牌」让 AI 执行。"
	var stats := PackedStringArray()
	var loss: int = status.get("loss", -1)
	var turns: int = status.get("turns", -1)
	var elapsed: int = status.get("elapsed_ms", 0)
	if loss >= 0:
		stats.append("预计战损 %d" % loss)
	if turns >= 0:
		stats.append("%d 回合" % turns)
	if elapsed > 0:
		stats.append("耗时 %d 毫秒" % elapsed if elapsed < 1000 else "耗时 %.1f 秒" % (elapsed / 1000.0))
	_stats.text = "   ".join(stats)


func _set_expanded(expanded: bool) -> void:
	_body.visible = expanded
	_panel.size = EXPANDED if expanded else COMPACT
	_header.size.x = _panel.size.x - _auto.size.x - 10
	_auto.position = Vector2(_header.size.x, 10)
	_pause.position = _auto.position
	_header.queue_redraw()


func _safe_rect() -> Rect2:
	var viewport := get_viewport()
	var rect := viewport.get_visible_rect()
	var safe := DisplayServer.get_display_safe_area()
	if safe.has_area():
		rect = rect.intersection(viewport.get_final_transform().affine_inverse() * Rect2(safe))
	return rect.grow(-16)


func _place() -> void:
	var safe := _safe_rect()
	var point := Vector2(safe.end.x - _panel.size.x - _offset.x, safe.position.y + _offset.y)
	_panel.position = point.clamp(safe.position, safe.end - _panel.size)


# The title is both the drag handle and the expand/collapse switch. Use viewport coordinates
# throughout a drag, since the local origin moves with the finger.
func _on_header_input(event: InputEvent) -> void:
	if event is InputEventMouseButton and event.button_index == MOUSE_BUTTON_LEFT:
		if event.pressed:
			_dragged = false
			_drag_start = event.global_position
			var safe := _safe_rect()
			_drag_offset = Vector2(safe.end.x - _panel.position.x - _panel.size.x, _panel.position.y - safe.position.y)
		elif not _dragged:
			_set_expanded(not _body.visible)
			_refresh()
	elif event is InputEventMouseMotion and event.button_mask & MOUSE_BUTTON_MASK_LEFT:
		var movement: Vector2 = event.global_position - _drag_start
		if movement.length() > 8.0 or _dragged:
			_dragged = true
			_offset = _drag_offset + Vector2(-movement.x, movement.y)
			_place()


func _draw_handle() -> void:
	for x in [20, 28]:
		for y in [42, 52, 62]:
			_header.draw_circle(Vector2(x, y), 2.5, MUTED, true, -1, true)
	var center := Vector2(_header.size.x - 26, 52)
	var wing := Vector2(9, 5 if _body.visible else -5)
	_header.draw_polyline([center + wing, center - Vector2(0, wing.y), center + Vector2(-wing.x, wing.y)], GOLD, 4, true)
