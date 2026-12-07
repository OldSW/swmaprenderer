# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

A single-project .NET 10 CLI that renders a region of an Ultima Online map to an image, or
slices a whole facet into a Leaflet-browsable tile pyramid. It reads the client's `.mul` files
directly and rasterizes on the CPU.

The renderer is a **port of [CentrED#](https://github.com/kaczy93/centredsharp)'s `MapRenderer`
and its `MapEffect.fx` shader**, with the fixed-function GPU pipeline underneath them
reimplemented in software. That reference relationship is the single most important thing to
know: much of the code is deliberately shaped like the original (`Begin`/`DrawMapObject`/`End`,
the quad-to-triangle index pattern, the technique names, `Constants.cs` ported verbatim) even
where a from-scratch design would differ. Divergences from the reference are intentional and
documented in `README.md` under "Divergences from the reference" — read that before
"simplifying" anything that looks odd.

`README.md` is unusually complete and explains the *why* behind most decisions. Prefer reading
it over inferring from code.

## Build and run

```bash
dotnet build                                  # Debug
dotnet run -- --help                          # full switch list
dotnet run -- --data ./client --map 1 -x 1440 -y 1688 -o map.png
dotnet build -c Release
```

There is **no test project and no test framework.** Correctness of the geometry is established
by rendering comparisons rather than unit tests — a small render is checked to be bit-identical
to the centre crop of a larger one, and a 32-tile slice to its four 16-tile slices stitched
together. If you change the projection, the rasterizer, or slice geometry, verify that way
(render twice, compare pixels) rather than assuming.

`Example/` is dropped from the compile glob by `swmaprenderer.csproj` and is not part of the
program. It holds the server-side command that produces the `--items` and `--mobiles` JSON, and
compiles against a UO server's assemblies, not against anything here — do not try to make it
build.

Rendering anything requires a folder of client `.mul` files, which is **not in the repository**
(`client/` and `vanilla_client/` are gitignored). Without one, only `--help` and `--dry-run`
paths are exercisable.

## Architecture

Configuration flows `appsettings.json` (read from the *binary's* directory) → `SWMAP_`-prefixed
environment variables → command line, bound onto `RenderOptions`. `CommandLine.Normalize`
pre-processes argv because the configuration provider cannot handle bare boolean flags
(`--flat`) or negations (`--no-statics`). Note the asymmetry: `--data` resolves against the
current working directory while `appsettings.json` does not.

`Program.cs` then branches once, on `options.Serve`: with `--serve` it hands each run to `RenderServer`
(Kestrel, a render at start and one per `POST /render`), otherwise it does one run. A run branches on
`options.IsTiling`: one image via `SceneRenderer`, or a pyramid via `PyramidGenerator`.

| Layer | Role |
| --- | --- |
| `Assets/` | `.mul` readers (art, texmaps, hues, tiledata, multis, animations, body tables) over memory-mapped files. `UoFiles` owns them all and stands in for CentrED's `UOFileManager`; `DataFolder` resolves names case-insensitively because shipped clients mix cases. |
| `Map/` | Terrain and statics layers, the shard item and mobile overlays, `MapDimensions`, and `MapScene`. |
| `Rendering/` | The port: `IsoProjection`, `LandObject`/`StaticObject`/`MobileObject`, `MapRenderer`, `MapEffect`, `Rasterizer`. `Rendering/Gpu/` is the optional `--gpu` rasterizer (Vulkan and OpenCL). |
| `Tiling/` | `SliceGrid` (canvas geometry), `PyramidGenerator`, `PointsOfInterest`, `LeafletViewer`. |

**`MapScene` is the seam that replaces CentrED's `CEDGame.MapManager` singleton.** The ported
geometry code reaches through it for tile data, visibility rules (`CanDrawLand`,
`CanDrawStatic`) and hue packing. It is passed explicitly rather than being static, which is
what makes the geometry thread-safe — `PyramidGenerator` renders slices in parallel over one
shared `MapScene`, pooling `SceneRenderer` instances in a `ConcurrentBag`.

**Draw order is load-bearing, not cosmetic.** `SceneRenderer.Render` does terrain, then statics,
then mobiles, and the passes are coupled through the depth buffer: statics rely on the depth the
terrain pass left behind to be occluded by hills in front of them.

**Shard data is merged, not overlaid.** `--items` placements are grouped by map block and merged
into `StaticsFile` before it sorts each cell, so a locked-down chair sorts, occludes and is
view-ranged exactly like a real static.

### The precision invariants

Several pieces of this code are in double precision, or written in an unobvious closed form,
specifically so that independently rendered tile slices agree along their shared edges. These
are the things most likely to be "cleaned up" into bugs:

- **`IsoProjection` is a closed form, not a matrix chain.** A matrix cannot answer "which tiles
  reach this canvas" (`VisibleTiles` needs that), and evaluated per slice in single precision it
  places the same world point sub-pixel-differently depending on canvas size. Tile edges run at
  exactly 45°, so 1e-4 px is enough to hand a whole diagonal of pixel centres to the wrong tile.
- **`ScreenVertex.X`/`.Y` are `double`.** Same reason. `Z` need not be.
- **`Rasterizer.Edge` is evaluated in double.** In single precision the signs go arbitrary near
  an edge, both triangles reject the pixel, and the dropouts line up into one-pixel seams.
- **`SliceGrid`'s origin is a whole number of pixels**, so every slice is the shared canvas
  shifted by an integer offset.
- **Land tile corners are derived from the tile index**, not by adding `TILE_SIZE` to the near
  edge — see `LandObject.UpdateCorners`.

The projection only ever sees a tile through the diagonals `A = tx - ty` and `B = tx + ty`,
which always share a parity (`A + B = 2tx`). `TileRhombus.Iterate` relies on that; starting a
row on the wrong parity steps over every tile in it.

**The view range is inverted from the projection, not heuristic.** CentrED's
`(w + h) / zoom / 2.6 + 8 tiles` is sized for an interactive window where a late tile goes
unnoticed; here anything the range misses is a hard discontinuity between neighbouring slices.

### The GPU rasterizer

`--gpu` swaps `Rasterizer` for a `GpuRasterizerBase` subclass behind `IRasterizer`: triangles are
only recorded, binned into 16x16 tiles in draw order, and shaded in one dispatch at `CopyTo`.
`raster.cl` (OpenCL) and `raster.comp` (Vulkan) are the same program in two languages and change
together; `raster.spv` is built from `raster.comp` with `glslc` and checked in, so rebuild it
after editing (command in the README). Coverage is exact 64-bit integer edge functions on vertices
snapped to 1/256 px (Apple GPUs have no double), which is what keeps slices bit-identical across
canvas sizes; do not move that to float. GPU output is not bit-identical to the CPU's, by design
(see the README).

### Colour conventions

The framebuffer is **premultiplied** alpha, because that is what the blend equation produces.
`Rasterizer.CopyTo` divides it back out for straight-alpha output, and pyramid downsampling
averages *in* premultiplied space — averaging straight alpha drags transparent pixels' colour
into every sprite edge. Both directions matter; getting either wrong is a subtle fringe rather
than an obvious break.

## Conventions

The prose style in this codebase is distinctive and worth matching: comments explain *why* a
thing is the way it is, usually naming the failure that made it necessary, and the README
documents trade-offs rather than features. Several comments exist specifically to stop a future
reader from reverting a fix. When you change something these comments describe, update them.

## graphify

This project has a knowledge graph at graphify-out/ with god nodes, community structure, and cross-file relationships.

Rules:
- When graphify-out/graph.json exists, run `graphify query "<question>"` before your first grep, search or source-file read for a codebase question, and put this rule in every subagent prompt that explores code. Read raw files only for lines the graph or an earlier read already located. Use `graphify path "<A>" "<B>"` for relationships and `graphify explain "<concept>"` for focused concepts. These return a scoped subgraph, usually much smaller than GRAPH_REPORT.md or raw grep output.
- If graphify-out/wiki/index.md exists, use it for broad navigation instead of raw source browsing.
- Read graphify-out/GRAPH_REPORT.md only for broad architecture review or when query/path/explain do not surface enough context.
- After modifying code, run `graphify update .` to keep the graph current (AST-only, no API cost).
- A committed graphify-out/graph.json is rewritten whole on every build, so a large diff to it in a pull request is expected. Do not flag it as churn or suggest skipping the graph rebuild or its hooks.
