# Borealis View Resize Repro

A small s&box project for [sbox-public#12760](https://github.com/Facepunch/sbox-public/issues/12760).

## Reproduce

1. Open borealisviewresize/.sbproj in s&box.
2. Press Play and watch the square in the top-left corner for a few seconds.
3. Set Size A on the camera's Visibility Resize Repro component to 512 and compare.

A second camera looks at the same green static wall. Its view switches between 725 and 966 pixels square every half second inside one 1024 × 1024 texture. On affected builds the square flashes the camera's red background on resize. With Size A at 512 it stays green.

Expected: the wall stays visible on every frame at both sizes.
