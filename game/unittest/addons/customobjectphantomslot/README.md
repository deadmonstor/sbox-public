# Custom Object Phantom Slot Repro

A small s&box project for [sbox-public#12644](https://github.com/Facepunch/sbox-public/issues/12644).

## Reproduce

1. Open customobjectphantomslot/.sbproj in s&box.
2. Press play.

The scene has one `RenderTargetRepro` component. Every frame a game `SceneCustomObject` draws into two 256² render targets, only on the first `RenderSceneObject` call of the frame (`repro_draw_call 0`): **A** clears red, **B** clears red and renders a `RootPanel` with `RenderManual()`. **C** is the control, a camera `CommandList` clearing green. The three targets are shown top-left with the views that drew the object last frame, and their centre pixels are logged once a second.

On Borealis the object is recorded twice a frame for the one camera (`views last frame: 1148x718, 1148x718`) and only the second recording replays, so A and B stay black and the log warns `A/B empty`. `repro_draw_call 1` or `-1` makes them draw.

Expected: one view a frame, A red, B a blue panel on red, C green.
