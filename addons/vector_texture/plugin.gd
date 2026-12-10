@tool
extends EditorPlugin

const IMPORTER_PATHS := [
	"res://addons/vector_texture/TiledMsdfImporter.cs",
	"res://addons/vector_texture/RavgImporter.cs",
	"res://addons/vector_texture/CompiledFillImporter.cs",
]

var _importers: Array[EditorImportPlugin] = [null, null, null]
var _retry_seconds := 0.0


func _enter_tree() -> void:
	_register_importers()


func _process(delta: float) -> void:
	if _importers.all(func(importer): return is_instance_valid(importer)):
		return
	_retry_seconds -= delta
	if _retry_seconds <= 0.0:
		_retry_seconds = 2.0
		_register_importers()


func _register_importers() -> void:
	# The editor may enable this plugin before the C# project has been built.
	for i in IMPORTER_PATHS.size():
		if is_instance_valid(_importers[i]):
			continue
		var script := load(IMPORTER_PATHS[i]) as Script
		if script == null or not script.can_instantiate():
			continue
		var instance = script.new()
		if instance is EditorImportPlugin:
			_importers[i] = instance
			add_import_plugin(instance)


func _exit_tree() -> void:
	for importer in _importers:
		if is_instance_valid(importer):
			remove_import_plugin(importer)
	_importers = [null, null, null]
