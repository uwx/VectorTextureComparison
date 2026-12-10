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

The `Host/publish` folder contains the executable, engine and .NET runtime DLLs, and Godot PCK. Keep these files together. The project is entirely self-contained in this directory apart from its NuGet dependencies; it does not reference the Skyline project.

## Implementation

`addons/vector_texture/` registers two SVG importers that bake directly to `ShaderMaterial` resources.
Select an SVG in the FileSystem dock, choose **Vector Material (Tiled MSDF)** or **Vector Material (RAVG)** in the Import dock, and press
**Reimport**. Drag the imported SVG onto a mesh material slot or a compatible exported material property.
Each SVG has one importer selection; use separate copies of the artwork to import both representations.
Encoding happens at import time, not startup.

`Livery/LiveryDemo.cs` exports tiled and RAVG material references, assigned in
`Scenes/livery_demo.tscn` to `Livery/Art/tiled_demo.svg` and `Livery/Art/ravg_demo.svg`.
The raster comparison duplicates the tiled material and enables its raster-only shader parameter.

- `Livery/TiledLivery.cs` builds a grid of 32×32-pixel tiles at 128, 256, 512 or 1024 resolution (128 by default), with up to eight intersecting shapes per tile and 256 visible shapes total. It includes gradient ramps and a mipmapped raster fallback. Shapes remain separate to preserve paint order; conservative bounds can reject non-overlapping shapes. The importer can also bake up to four paint-colour reflection masks (off by default) that blend a fixed world-space equirectangular panorama into the matching paint, with a reflection-tinted raster fallback; `double_sided` matches a culling-disabled source material. Enabling reflection requires `reflection_texture` to point at a texture included in this project.
- `Shaders/livery_tiled.gdshader` evaluates those layers. `Ravg/` and `Shaders/ravg.gdshader` implement the RAVG reference path.
- The tiled prototype accepts solid, linear-gradient and radial-gradient fills with nonzero winding. Strokes and even-odd paths are rejected; arbitrary overlapping or self-intersecting contours are not supported. Radial focal points are ignored, as in the RAVG implementation.

The Remora numerical library is optimized in Debug as well as Release, because Godot editor imports use
Debug. The generator uses upstream-style cached edge selectors, a cubic Newton solver and serpentine
scanlines. Boolean-resolved single-contour masks use the simple contour combiner; other shapes use the
overlap-aware combiner. Smoothing keeps its geometry error budget unchanged.
Built-in edge endpoint directions and corner bisectors are precomputed once per generated shape.

## Licensing

The demo contains third-party software. See `THIRD-PARTY-NOTICES.txt`, `GODOT-NOTICES.txt`, `DOTNET-LICENSE.txt` and `DOTNET-THIRD-PARTY-NOTICES.txt`. The upstream C# NanoSVGSharp port does not contain a license file: confirm rights to that port before redistributing this project. No new license for the demo's own code is implied by these notices.
