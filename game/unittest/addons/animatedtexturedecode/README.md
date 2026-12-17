# Animated Texture Decode Repro

A small s&box project for checking animated GIF and WebP textures before and after `perf/texture-reuse-prior-frame`.

## Reproduce

1. Open animatedtexturedecode/.sbproj in s&box.
2. Press play.
3. Watch each animation for a few loops, then do the same on the other build.

The scene shows eight animations in UI images: a counter with a progress bar where every frame builds on the one before (GIF and WebP), a ball on transparency with restore-background and blended frames, a restore-previous GIF over a checkerboard, a GIF cut off partway through, and a 512x512 120 frame animation with a long chain of dependent frames (GIF and WebP).

Expected: every animation plays the same on both builds, with no gaps, trails or garbage. The big chain animations are the expensive case on master: with the fix, the worker threads doing the decoding should be close to idle.
