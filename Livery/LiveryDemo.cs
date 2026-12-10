using System;
using Godot;

namespace Livery;

/// <summary>Four cubes comparing renderers on the same SVG.</summary>
public partial class LiveryDemo : Node3D
{
    [Export] public ShaderMaterial? TiledMaterial { get; set; }
    [Export] public ShaderMaterial? RavgMaterial { get; set; }

    [Export] public ShaderMaterial? CompiledMaterial { get; set; }

    bool _capture;
    int _frames;

    public override void _Ready()
    {
        GetWindow().Title = "Vector Texture Comparison";
        GetWindow().Size = new Vector2I(1280, 720);
        GetWindow().ContentScaleSize = new Vector2I(1280, 720);
        GetWindow().ContentScaleMode = Window.ContentScaleModeEnum.CanvasItems;
        _capture = OS.GetEnvironment("LIVERY_CAPTURE") == "1";

        ShaderMaterial tiled = TiledMaterial
            ?? throw new InvalidOperationException("Assign an imported tiled MSDF material to the demo.");
        var raster = (ShaderMaterial)tiled.Duplicate();
        raster.SetShaderParameter("raster_only", true);
        ShaderMaterial[] materials =
        [
            tiled,
            raster,
            RavgMaterial ?? throw new InvalidOperationException("Assign an imported RAVG material to the demo."),
            CompiledMaterial ?? throw new InvalidOperationException("Assign an imported compiled fill material to the demo."),
        ];
        AddChild(new WorldEnvironment
        {
            Environment = new Godot.Environment
            {
                BackgroundMode = Godot.Environment.BGMode.Color,
                BackgroundColor = new Color("#17242b"),
                AmbientLightSource = Godot.Environment.AmbientSource.Color,
                AmbientLightColor = Colors.White,
                AmbientLightEnergy = 0.8f,
            },
        });
        AddChild(new DirectionalLight3D
        {
            RotationDegrees = new Vector3(-35f, -25f, 0f),
            LightEnergy = 1f,
        });

        var pivot = new Node3D();
        AddChild(pivot);
        AddChild(new OrbitCamera
        {
            Target = pivot, ChaseMode = false, FollowSpeed = 0f,
            Distance = 8.5f, MinDistance = 1f, MaxDistance = 20f,
            YawDeg = 0f, PitchDeg = 8f, Fov = 48f, Current = true,
        });

        var body = new StandardMaterial3D { AlbedoColor = new Color("#e8e1cf"), Roughness = 0.8f };
        string[] names = ["TILED MSDF", "RASTER", "RAVG", "COMPILED FILLS"];
        for (int i = 0; i < names.Length; i++)
        {
            var cube = new Node3D { Name = names[i], Position = new Vector3((i - (names.Length - 1) * 0.5f) * 2.45f, 0f, 0f) };
            AddChild(cube);
            cube.AddChild(new MeshInstance3D
            {
                Mesh = new BoxMesh { Size = new Vector3(1.8f, 1.8f, 1.8f) },
                MaterialOverride = body,
            });
            cube.AddChild(new MeshInstance3D
            {
                Mesh = new QuadMesh { Size = new Vector2(1.72f, 1.72f) },
                Position = new Vector3(0f, 0f, 0.905f),
                MaterialOverride = materials[i],
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            });
            cube.AddChild(new Label3D
            {
                Text = names[i], Position = new Vector3(0f, 1.2f, 0.91f),
                FontSize = 48, PixelSize = 0.005f, Modulate = Colors.White,
                OutlineSize = 0,
            });
        }
        var overlay = new CanvasLayer();
        AddChild(overlay);
        var controls = new Label
        {
            Text = "Right drag: orbit    |    Mouse wheel: zoom    |    Middle drag: pan    |    Esc: quit",
            Position = new Vector2(18f, 16f),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        controls.AddThemeFontSizeOverride("font_size", 15);
        overlay.AddChild(controls);
        GD.Print("Livery: tiled MSDF, raster, RAVG, and compiled fill cubes ready");
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (@event is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape })
            GetTree().Quit();
    }

    public override void _Process(double delta)
    {
        if (!_capture || ++_frames < 12) return;
        using Image image = GetViewport().GetTexture().GetImage();
        const string path = "user://livery_cubes.png";
        Error result = image.SavePng(path);
        if (result != Error.Ok) throw new InvalidOperationException($"Saving {path}: {result}");
        GD.Print($"Livery capture: {ProjectSettings.GlobalizePath(path)} ({image.GetWidth()}x{image.GetHeight()})");
        GetTree().Quit();
    }
}
