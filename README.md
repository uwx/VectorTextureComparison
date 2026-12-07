# Vector Texture Comparison

A standalone Godot 4.8 / C# comparison of three ways to render the same SVG on a cube: tiled multi-channel signed distance fields (MSDF), a mipmapped raster texture, and random-access vector graphics (RAVG).

## Run from source

Requirements: the .NET 10 SDK, network access to restore NuGet packages, and a GPU/driver compatible with Godot 4.8 Forward+. On Windows, the project requests Direct3D 12. It uses 2dog to host Godot; no separate Godot installation is required to run it.

```sh
dotnet run --project Host/VectorTextureComparison.csproj -c Release
```

Right-drag to orbit, use the mouse wheel to zoom, middle-drag to pan, and press Esc to quit. The project can also be opened in a matching Godot 4.8 .NET editor via `project.godot`.

## Publish a Windows x64 build

```sh
dotnet publish Host/VectorTextureComparison.csproj -c Release -r win-x64 --self-contained true -p:PublishAot=false -o Host/publish
```

The `Host/publish` folder contains the executable, engine and .NET runtime DLLs, and Godot PCK. Keep these files together. The SVG source is embedded in the game assembly. The project is entirely self-contained in this directory apart from its NuGet dependencies; it does not reference the Skyline project.

## Implementation

- `Livery/TiledLivery.cs` builds a 4×4 grid of painter-ordered MSDF layers, up to eight per tile, with gradient ramps and a mipmapped raster fallback.
- `Shaders/livery_tiled.gdshader` evaluates those layers. `Ravg/` and `Shaders/ravg.gdshader` implement the RAVG reference path.
- `Livery/Art/tiled_demo.svg` is the example artwork; it is a compiled embedded resource, so rebuild after editing it.
- The tiled prototype accepts solid, linear-gradient and radial-gradient fills with nonzero winding. Strokes and even-odd paths are rejected; arbitrary overlapping or self-intersecting contours are not supported. Radial focal points are ignored, as in the RAVG implementation.

## Licensing

The demo contains third-party software. See `THIRD-PARTY-NOTICES.txt`, `GODOT-NOTICES.txt`, `DOTNET-LICENSE.txt` and `DOTNET-THIRD-PARTY-NOTICES.txt`. The upstream C# NanoSVGSharp port does not contain a license file: confirm rights to that port before redistributing this project. No new license for the demo's own code is implied by these notices.
