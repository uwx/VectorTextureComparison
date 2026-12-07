using System;
using Godot;

namespace Livery;

/// <summary>Three cubes comparing tiled colour MSDF, raster, and RAVG on the same SVG.</summary>
public partial class LiveryDemo : Node3D
{
    bool _capture;
    int _frames;

    public override void _Ready()
    {
        GetWindow().Title = "Vector Texture Comparison";
        GetWindow().Size = new Vector2I(1280, 720);
        GetWindow().ContentScaleSize = new Vector2I(1280, 720);
        GetWindow().ContentScaleMode = Window.ContentScaleModeEnum.CanvasItems;
        _capture = OS.GetEnvironment("LIVERY_CAPTURE") == "1";

        using var source = typeof(LiveryDemo).Assembly.GetManifestResourceStream("Livery.tiled_demo.svg")
            ?? throw new InvalidOperationException("The embedded livery SVG is missing.");
        using var reader = new System.IO.StreamReader(source);
        string svg = reader.ReadToEnd();
        if (string.IsNullOrEmpty(svg)) throw new InvalidOperationException("Cannot read tiled demo SVG.");
        TiledLivery tiled = TiledLivery.Bake(svg);
        ShaderMaterial msdf = tiled.CreateMaterial();
        ShaderMaterial raster = tiled.CreateMaterial();
        raster.SetShaderParameter("raster_only", true);
        ShaderMaterial ravg = Ravg.RavgMaterial.Create(Ravg.RavgEncoder.Encode(svg), Colors.White)
            ?? throw new InvalidOperationException("Cannot create RAVG material.");
        ShaderMaterial[] materials = [msdf, raster, ravg];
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
        string[] names = ["TILED MSDF", "RASTER", "RAVG"];
        for (int i = 0; i < names.Length; i++)
        {
            var cube = new Node3D { Name = names[i], Position = new Vector3((i - 1) * 2.45f, 0f, 0f) };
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
        GD.Print($"Livery: tiled MSDF ({tiled.EntryCount} tile layers), raster, and RAVG cubes ready");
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
