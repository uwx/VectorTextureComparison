# Vector Texture Comparison

A standalone Godot 4.8 / C# comparison of four ways to render the same SVG on a cube. The demo includes tiled multi-channel signed distance fields (MSDF), a mipmapped raster texture, random-access vector graphics (RAVG), and compiled vector fills.

## Run from source

Requirements: the .NET 10 SDK, network access to restore NuGet packages, and a GPU/driver compatible with Godot 4.8 Forward+. On Windows, the project requests Direct3D 12. It uses 2dog to host Godot; no separate Godot installation is required to run it.

```sh
git submodule update --init
dotnet run --project Host/VectorTextureComparison.csproj -c Release
```

Right-drag to orbit, use the mouse wheel to zoom, middle-drag to pan, and press Esc to quit. The project can also be opened in a matching Godot 4.8 .NET editor via `project.godot`.

## Publish a Windows x64 build

```sh
dotnet publish Host/VectorTextureComparison.csproj -c Release -r win-x64 --self-contained true -p:PublishAot=false -o Host/publish
```

The `Host/publish` folder contains the executable, engine and .NET runtime DLLs, and Godot PCK. Keep these files together. The project is entirely self-contained in this directory apart from its NuGet dependencies; it does not reference the Skyline project.

## Implementation

`addons/vector_texture/` registers three SVG importers that bake directly to `ShaderMaterial` resources.
Select an SVG in the FileSystem dock, choose **Vector Material (Tiled MSDF)**, **Vector Material (RAVG)**, or **Vector Material (Compiled Fills)** in the Import dock, and press
**Reimport**. Drag the imported SVG onto a mesh material slot or a compatible exported material property.
Each SVG has one importer selection; use separate copies of the artwork to import multiple representations.
Encoding happens at import time, not startup.

`Livery/LiveryDemo.cs` exports the three imported material references, assigned in
`Scenes/livery_demo.tscn` to the copies of the artwork in `Livery/Art/`.
The raster comparison duplicates the tiled material and enables its raster-only shader parameter.

- `Livery/TiledLivery.cs` builds a grid of 32×32-pixel tiles at 128, 256, 512 or 1024 resolution (128 by default), with up to eight intersecting shapes per tile and 256 visible shapes total. It includes gradient ramps and a mipmapped raster fallback. Shapes remain separate to preserve paint order; conservative bounds can reject non-overlapping shapes. The importer can also bake up to four paint-colour reflection masks (off by default) that blend a fixed world-space equirectangular panorama into the matching paint, with a reflection-tinted raster fallback; `double_sided` matches a culling-disabled source material. Enabling reflection requires `reflection_texture` to point at a texture included in this project.
- `Shaders/livery_tiled.gdshader` evaluates those layers. `Ravg/` and `Shaders/ravg.gdshader` implement the RAVG reference path.
- The tiled prototype accepts solid, linear-gradient and radial-gradient fills with nonzero winding. Strokes and even-odd paths are rejected; arbitrary overlapping or self-intersecting contours are not supported. Radial focal points are ignored, as in the RAVG implementation.

The Remora numerical library is optimized in Debug as well as Release, because Godot editor imports use
Debug. The generator uses upstream-style cached edge selectors, a cubic Newton solver and serpentine
scanlines. Boolean-resolved single-contour masks use the simple contour combiner; other shapes use the
overlap-aware combiner. Smoothing keeps its geometry error budget unchanged.
Built-in edge endpoint directions and corner bisectors are precomputed once per generated shape.

## Compiled vector fills

The fourth cube uses a 64×64 lookup grid over the SVG. The importer separately compiles coarser grids down to 1×1. The shader uses a coarser cell when the pixel footprint extends beyond the fine cell’s filtering margin. Adjacent cells and grid levels share identical geometry tests and paint stacks. Each cell identifies a paint stack, a single dividing line, or a small program of up to four line and quadratic tests. The importer resolves winding and paint order for each combination of those tests. The GPU can then look up the visible paints directly. It integrates an isolated straight edge over the projected pixel footprint and uses 16 subpixel samples at difficult intersections or gradient discontinuities. A generated winding function handles crowded cells and footprints extending beyond the coarsest cell. A lone two-stop linear gradient with repeat spread is integrated over the pixel when filtering is needed, including footprints that span many periods.

The material works on a UV-mapped mesh. It supports nonzero and even-odd closed fills, holes, transparent overlaps, and linear and radial gradients with pad, repeat, or reflect. Two-stop gradients spanning the full ramp use floating-point interpolation. The importer uses RAVG's cubic-to-quadratic tolerance and radial-gradient convention. Strokes, implicit closing edges, ill-conditioned quadratics, and drawings exceeding eight paint layers or 128 segments select the general RAVG renderer. The demo's compiled resource occupies about 134 KiB on disk, compared with 79 KiB for its RAVG resource.

### Measured performance and quality

Godot 4.8 RC1 Forward+ Vulkan on a GeForce RTX 2080, using the bundled artwork. Times include the transparent pass overhead. The benchmark warms each configuration for 16 frames and takes the median of the next 64. Batched rows use one MultiMesh draw with 16 nonoverlapping decals and report time per decal.

| Face-on workload | RAVG | Compiled fills | Speedup |
| --- | ---: | ---: | ---: |
| One 512×512 decal | 0.862 ms | 0.066 ms | 13.0× |
| One 1024×1024 decal | 3.162 ms | 0.156 ms | 20.3× |
| 16 decals, 96×96 each | 0.0406 ms | 0.0063 ms | 6.5× |
| 16 decals, 128×128 each | 0.0574 ms | 0.0078 ms | 7.3× |
| 16 decals, 192×192 each | 0.1280 ms | 0.0142 ms | 9.0× |

At 512×512, face-on edge RMSE fell from 4.29 to 1.74 RGB levels against a 2048×2048 RAVG reference downsampled in linear light. Both full-image and edge RMSE improved at 32, 64, 96, 128, 192 and 512 pixels, face-on and at 55° and 75° yaw. A separate non-square SVG exercises holes, winding, self-intersections, thin tips, curved boundaries, and translucent gradients. Its mean absolute alpha error against Godot’s supersampled software SVG rasterizer was 0.46 levels out of 255. [GPU timings](Validation/results/rtx-2080.csv)

![Godot renders and magnified edge comparison](Validation/results/compiled-fills.png)

In a paired comparison against the first compiled renderer, 96×96 decals in a batch of 16 fell from 0.01166 to 0.00630 ms each. A single 192×192 decal at 55° fell from 0.04451 to 0.03280 ms. At 512×512 face-on, the single-decal timings were 0.06733 and 0.06774 ms. These are medians of five runs per renderer with alternating measurement order. [Paired timings](Validation/results/rtx-2080-minification.csv)

The opacity fixture fits sixteen gradient periods inside one face-on pixel. Its expected alpha is 127.5 on an 8-bit scale. The previous 16-point filter returned 51. The integrated filter returned 127, and its maximum interior error stayed within one alpha level in the rotated views. [Gradient filter comparison](Validation/results/repeat-filter.png)

To reproduce, initialize the submodule and build with .NET 10 and the Godot 4.8 RC1 .NET editor on your path. The last command uses Python with NumPy and Pillow. Pass a writable absolute output directory to both validation scripts.

```sh
git submodule update --init
dotnet build VectorTextureDemo.Game.csproj -c Debug
godot --headless --import
godot --disable-vsync --script res://Validation/compare_fills.gd -- /tmp/fill-validation
python Validation/check_images.py /tmp/fill-validation
```

## Licensing

The demo contains third-party software. See `THIRD-PARTY-NOTICES.txt`, `GODOT-NOTICES.txt`, `DOTNET-LICENSE.txt` and `DOTNET-THIRD-PARTY-NOTICES.txt`. The upstream C# NanoSVGSharp port does not contain a license file: confirm rights to that port before redistributing this project. No new license for the demo's own code is implied by these notices.
