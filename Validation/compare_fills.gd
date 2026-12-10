extends SceneTree

# Run with a Forward+ editor build. GPU timestamps surround the transparent pass, including
# its draw and pass overhead. Image readback happens after all timed frames in a configuration.
class Timestamp extends CompositorEffect:
	func _render_callback(stage: int, _data: RenderData) -> void:
		RenderingServer.get_rendering_device().capture_timestamp("fill-pass-%d" % stage)

var viewport := SubViewport.new()
var camera := Camera3D.new()
var decals := MultiMeshInstance3D.new()
var output_dir := ProjectSettings.globalize_path("user://fill-validation")
var measurements := []

func _initialize() -> void:
	call_deferred("compare")

func compare() -> void:
	if OS.get_cmdline_user_args().size() > 0:
		output_dir = OS.get_cmdline_user_args()[0]
	if DirAccess.make_dir_recursive_absolute(output_dir) != OK or not RenderingServer.get_rendering_device():
		push_error("Validation needs a writable output directory and a RenderingDevice.")
		quit(1)
		return
	root.size = Vector2i(64, 64)
	root.disable_3d = true
	viewport.own_world_3d = true
	viewport.render_target_update_mode = SubViewport.UPDATE_ALWAYS
	root.add_child(viewport)

	var environment := Environment.new()
	environment.background_mode = Environment.BG_COLOR
	environment.background_color = Color("#18252d")
	camera.environment = environment
	camera.projection = Camera3D.PROJECTION_ORTHOGONAL
	camera.position.z = 2
	var compositor := Compositor.new()
	var begin := Timestamp.new()
	begin.effect_callback_type = CompositorEffect.EFFECT_CALLBACK_TYPE_PRE_TRANSPARENT
	var end := Timestamp.new()
	end.effect_callback_type = CompositorEffect.EFFECT_CALLBACK_TYPE_POST_TRANSPARENT
	compositor.compositor_effects = [begin, end]
	camera.compositor = compositor
	viewport.add_child(camera)
	decals.cast_shadow = GeometryInstance3D.SHADOW_CASTING_SETTING_OFF
	viewport.add_child(decals)

	var reference: ShaderMaterial = load("res://Livery/Art/ravg_demo.svg")
	var compiled: ShaderMaterial = load("res://Livery/Art/compiled_demo.svg")
	if not reference or not compiled or compiled.get_shader_parameter("cells") == null:
		push_error("Build the C# project and import the comparison materials first.")
		quit(1)
		return
	var cells: Texture2D = compiled.get_shader_parameter("cells")
	if not cells.get_image().has_mipmaps():
		push_error("Reimport the compiled SVG to benchmark the multilevel geometry grid.")
		quit(1)
		return
	for grid in [1, 4]:
		layout(grid)
		var sizes := [32, 64, 96, 128, 192, 512, 1024] if grid == 1 else [32, 64, 96, 128, 192, 256, 512]
		for pixels in sizes:
			viewport.size = Vector2i.ONE * pixels * grid
			for yaw in ([0, 55, 75] if grid == 1 else [0]):
				decals.rotation_degrees.y = yaw
				for mode in ["ravg", "compiled"]:
					decals.material_override = reference if mode == "ravg" else compiled
					var elapsed := await measure()
					if elapsed < 0.0:
						push_error("No transparent-pass GPU timestamps were available.")
						quit(1)
						return
					var count: int = grid * grid
					measurements.append([pixels, yaw, count, mode, elapsed, elapsed / count])
					print("%d px, %d degrees, %d decals, %s: %.4f ms/decal" %
						[pixels, yaw, count, mode, elapsed / count])
					if grid == 1:
						save_capture("%s-%d-%d.png" % [mode, pixels, yaw])

	# Same geometry, paints and camera, independently evaluated by the stream interpreter at
	# four times the target width and height. Downsample in linear light for error analysis.
	layout(1)
	decals.material_override = reference
	for pixels in [32, 64, 96, 128, 192, 512]:
		for yaw in [0, 55, 75]:
			viewport.size = Vector2i.ONE * pixels * 4
			decals.rotation_degrees.y = yaw
			await settle()
			save_capture("supersampled-%d-%d.png" % [pixels, yaw])

	# Magnify a curved paint boundary and a letter counter to an effective 4096 px.
	viewport.size = Vector2i(512, 512)
	camera.size = 0.125
	decals.rotation_degrees = Vector3.ZERO
	for offset in [Vector2(0.23, 0.17), Vector2(-0.28, -0.10)]:
		camera.position = Vector3(offset.x, offset.y, 2)
		for mode in ["ravg", "compiled"]:
			decals.material_override = reference if mode == "ravg" else compiled
			await settle()
			save_capture("%s-zoom-%s.png" % [mode, "curve" if offset.x > 0 else "letter"])
	camera.position = Vector3(0, 0, 2)
	camera.size = 1

	var cases: ShaderMaterial = load("res://Validation/fill_cases.svg")
	if not cases or cases.get_shader_parameter("cells") == null:
		push_error("The winding and gradient fixture did not use the compiled renderer.")
		quit(1)
		return
	viewport.transparent_bg = true
	viewport.size = Vector2i(384, 256)
	decals.multimesh.set_instance_transform(0, Transform3D(Basis.from_scale(Vector3(1.5, 1, 1)), Vector3.ZERO))
	decals.rotation_degrees = Vector3.ZERO
	decals.material_override = cases
	await settle()
	save_capture("fill-cases.png")
	var svg := Image.new()
	var source := FileAccess.get_file_as_string("res://Validation/fill_cases.svg")
	if svg.load_svg_from_string(source, 16) != OK or svg.save_png(output_dir.path_join("svg-oracle.png")) != OK:
		quit(1)
		return
	# At 64 px this ramp repeats sixteen times per pixel. The center of the quad
	# should retain 50% mean opacity even when the sample lattice rotates.
	var bands: ShaderMaterial = load("res://Validation/repeat_cases.svg")
	if not bands or bands.get_shader_parameter("cells") == null:
		push_error("The repeat fixture needs a compiled fill material.")
		quit(1)
		return
	layout(1)
	viewport.size = Vector2i(64, 64)
	decals.material_override = bands
	for angle in [0.0, 2.5, 17.0]:
		decals.rotation_degrees.z = angle
		await settle()
		save_capture("repeat-%d.png" % roundi(angle * 10))
	var csv := FileAccess.open(output_dir.path_join("timings.csv"), FileAccess.WRITE)
	csv.store_csv_line(["pixels", "yaw", "decals", "renderer", "pass_ms", "ms_per_decal"])
	for row in measurements:
		csv.store_csv_line(PackedStringArray(row))
	print("Validation captures and GPU timings saved to ", output_dir)
	quit()

func layout(grid: int) -> void:
	var quad := QuadMesh.new()
	quad.size = Vector2.ONE
	var instances := MultiMesh.new()
	instances.transform_format = MultiMesh.TRANSFORM_3D
	instances.mesh = quad
	instances.instance_count = grid * grid
	for y in grid:
		for x in grid:
			var center := Vector3(x - (grid - 1) * 0.5, y - (grid - 1) * 0.5, 0)
			instances.set_instance_transform(y * grid + x, Transform3D(Basis.IDENTITY, center))
	decals.multimesh = instances
	camera.size = grid

func measure() -> float:
	var device := RenderingServer.get_rendering_device()
	var times: Array[float] = []
	var last_frame := -1
	for frame in 80:
		await RenderingServer.frame_post_draw
		var captured := device.get_captured_timestamps_frame()
		if frame < 16 or captured == last_frame:
			continue
		last_frame = captured
		var begin := 0
		for i in device.get_captured_timestamps_count():
			var tag := device.get_captured_timestamp_name(i)
			if tag == "fill-pass-%d" % CompositorEffect.EFFECT_CALLBACK_TYPE_PRE_TRANSPARENT:
				begin = device.get_captured_timestamp_gpu_time(i)
			elif tag == "fill-pass-%d" % CompositorEffect.EFFECT_CALLBACK_TYPE_POST_TRANSPARENT and begin > 0:
				times.append((device.get_captured_timestamp_gpu_time(i) - begin) / 1.0e6)
	if times.is_empty():
		return -1.0
	times.sort()
	return times[times.size() / 2]

func settle() -> void:
	for i in 8:
		await RenderingServer.frame_post_draw

func save_capture(filename: String) -> void:
	var error := viewport.get_texture().get_image().save_png(output_dir.path_join(filename))
	if error != OK:
		push_error("Could not save " + filename)
		quit(1)
