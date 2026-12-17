extends SceneTree
var ui := preload("res://port/combat_ai.gd").new()
var status := {"visible":true, "mode":"idle", "searching":false, "detail":"一二三四五六七八九十甲乙丙丁戊己庚辛壬癸上下", "recommendation":"一二三四五六七八九十甲乙丙丁戊己庚辛\n打击 → 魔像\n防御", "loss":0, "turns":2, "elapsed_ms":3210}
var commands: Array[String] = []
var err := 0
var outside := 0


func _init() -> void:
	run.call_deferred()


func check(ok: bool, why: String) -> void:
	if not ok:
		print("FAIL ", why)
		err += 1


func command(n: String) -> void:
	commands.append(n)
	match n:
		"auto": status.mode = "auto"
		"advise": status.mode = "advice"
		"replan", "extend": status.searching = true
		"pause":
			status.mode = "paused"
			status.searching = false


func touch(pos: Vector2, down: bool) -> void:
	var e := InputEventScreenTouch.new()
	e.position = root.get_final_transform() * pos
	e.pressed = down
	root.window_input.emit(e)
	Input.flush_buffered_events()


func tap(pos: Vector2) -> void:
	touch(pos, true)
	touch(pos, false)


func drag(start: Vector2, pos: Vector2) -> void:
	touch(start, true)
	var d := InputEventScreenDrag.new()
	d.position = root.get_final_transform() * pos
	root.window_input.emit(d)
	Input.flush_buffered_events()
	touch(pos, false)


func run() -> void:
	root.size = Vector2i(2436,1125)
	check(ProjectSettings.load_resource_pack(ProjectSettings.globalize_path("res://../work/sts2.pck"), false), "real game fonts")
	var bg := Button.new()
	bg.set_anchors_preset(Control.PRESET_FULL_RECT)
	bg.pressed.connect(func():outside+=1)
	root.add_child(bg)
	root.add_child(preload("res://port/touch_input.gd").new())
	root.add_child(ui)
	await process_frame
	check(not ui.visible, "without metadata")
	Engine.set_meta("port_combat_ai_action",command)
	Engine.set_meta("port_combat_ai_status",func():return status)
	ui._refresh()
	await process_frame
	check(ui.visible and ui._auto.visible and not ui._body.visible,"compact")
	check(ui._safe_rect().encloses(ui._panel.get_global_rect()),"within safe")
	tap(ui._auto.get_global_rect().get_center())
	check(commands==["auto"] and ui._pause.visible and not ui._auto.visible,"auto")
	tap(ui._pause.get_global_rect().get_center())
	check(commands==["auto","pause"] and not ui._pause.visible,"pause")
	tap(ui._header.get_global_rect().get_center())
	await process_frame
	check(ui._body.visible, "opened")
	check(ui._recommendation.get_line_count() == 3, "recommendation three lines")
	check(ui._recommendation.get_visible_line_count()==3, "full 3 lines " + str(ui._recommendation.get_visible_line_count()))
	check(ui._stats.text.contains("战损 0") and ui._stats.text.contains("3.2 秒"), "stats")
	status.elapsed_ms = 45
	ui._refresh()
	check(ui._stats.text.contains("45 毫秒"), "sub-second timing")
	check(ui._safe_rect().encloses(ui._panel.get_global_rect()),"safe expanded")
	tap(ui._replan.get_global_rect().get_center()-Vector2(188,0))
	check(ui._advice.text == "停止建议", "advice toggle")
	tap(ui._advice.get_global_rect().get_center())
	check(status.mode == "paused", "stop advice")
	tap(ui._advice.get_global_rect().get_center())
	tap(ui._replan.get_global_rect().get_center())
	check(ui._pause.visible,"search always pause")
	tap(ui._replan.get_global_rect().get_center()+Vector2(188,0))
	check(commands==["auto","pause","advise","pause","advise","replan","extend"],"all actions")
	tap(ui._pause.get_global_rect().get_center())
	check(commands.size()==8 and commands.back()=="pause","search pause")
	var oldpos: Vector2 = ui._panel.position
	drag(ui._header.get_global_rect().get_center(),Vector2(6,6))
	check(ui._panel.position.is_equal_approx(ui._safe_rect().position), "drag top left " + str(ui._panel.position))
	check(ui._body.visible,"drag did not toggle")
	drag(ui._header.get_global_rect().get_center(),root.get_visible_rect().end)
	check(ui._panel.get_global_rect().end.is_equal_approx(ui._safe_rect().end), "drag bottom right " + str(ui._panel.position))
	check(outside == 0, "no click through")
	tap(Vector2(640,90))
	check(outside == 1, "outside click went through")
	tap(ui._header.get_global_rect().get_center())
	check(not ui._body.visible, "fold")
	root.size = Vector2i(1920,1440)
	await process_frame
	check(ui._safe_rect().encloses(ui._panel.get_global_rect()), "resized safe")
	tap(ui._header.get_global_rect().get_center())
	check(ui._body.visible, "expand in resized")
	check(ui._safe_rect().encloses(ui._panel.get_global_rect()), "resized expanded safe")
	status.recommendation="非常长的一张牌，".repeat(90)
	status.detail="非常长的一行细节，".repeat(5)
	status.loss=-1
	status.turns=-1
	status.elapsed_ms=0
	ui._refresh()
	await process_frame
	check(ui._recommendation.get_visible_line_count()==3,"long 3")
	check(ui._recommendation.size.y==144 and ui._detail.size.x==528, "long clipping")
	check(ui._stats.text.is_empty(),"hide no value")
	status.visible=false
	ui._refresh()
	check(not ui.visible, "hide")
	tap(ui._auto.get_global_rect().get_center())
	check(outside==2, "hidden panel not hit")
	print("commands ",commands, ", outside ",outside,", errors ",err)
	Engine.remove_meta("port_combat_ai_action")
	Engine.remove_meta("port_combat_ai_status")
	quit(err)
