# DrawRenderer Skin LOD Repro

A small s&box project for [sbox-public#12648](https://github.com/Facepunch/sbox-public/issues/12648).

## Reproduce

1. Open `drawrendererskinlod/drawrendererskinlod.sbproj` in s&box.
2. Open `Assets/scenes/drawrenderer-skin-lod.scene` and press Play.
3. Watch the neck of the nearest cyan human (`still 150`) while the banner says the citizens are off screen.

Everything is outlined with the engine's `Highlight`, which redraws each target with `CommandList.DrawRenderer`. Three humans stand still in view with cyan outlines. Three citizens with magenta outlines swap every two seconds between far away in view and close by just off the left edge. The sun is low from the left, so off screen they still cast shadows into the view: the camera doesn't draw them, but the shadow views skin them at their close-up LOD. Their outline redraw uses the LOD the camera last drew them at, far away. One of their meshes at that LOD has no skinning slot this frame.

On an affected build, a magenta patch appears on `still 150`'s neck every time the citizens are off screen: the off-screen citizen's mesh is drawn with transform entry 0 and its vertex-cache block, which belong to other objects. What it hits depends on what holds entry 0. In a busier scene it shows as the huge stretched triangles from the report.

Expected: no magenta anywhere while the citizens are off screen.

## Verified

Tested on 2026-12-08 in the editor with an affected build (`64b469e54`) and the fix (`fix/borealis-drawrenderer-skin-lod`, `1a78d32f0`):

- Affected: the magenta patch on `still 150`'s neck in every off-screen frame captured (4 of 4).
- Fixed: no magenta in any off-screen frame captured (5 of 5).
