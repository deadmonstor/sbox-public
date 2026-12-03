# Gizmo Batch Hand-over Repro

A small s&box project for [sbox-public#12531](https://github.com/Facepunch/sbox-public/issues/12531).

## Reproduce

1. Open gizmobatchhandover/.sbproj in s&box.
2. Select Camera Distance Gizmos and raise OverdrawLayers until the frame rate drops (around 30-40 fps), then deselect it.
3. Fly the editor camera over the grid (hold right mouse, WASD).

The scene has one component that draws a 16x16 grid of gizmos. Each cell's colour, segment count and shape (line cone or solid cone) follow its distance to the camera, so moving the camera changes the editor's gizmo batches every frame. OverdrawLayers loads the GPU so the render thread is still drawing a frame when the editor builds the next frame's gizmos, as a heavy map does. On an affected build, huge triangles and stray lines flash across the viewport while the camera moves, and stop when it's still.

Expected: the cones change shape and colour as the camera moves, with no stray triangles or lines.
