# Changelog

## 0.9.0-beta — 2026-11-14

First public beta of **PhysCam**, a Rhino 8 plug-in that adds persistent physical cameras
next to Rhino's Named Views.

### What's in it

- Several cameras per document, stored in the .3dm: position, target, roll, focal length /
  horizontal FOV, sensor presets and gate fit, output size and aspect.
- Horizontal and vertical lens shift (asymmetric frustum) and auto-verticals (two-point
  perspective).
- Model-space helpers (camera glyph, target point, frustum) that you can move with normal
  Rhino tools; Look Through with a safe-frame overlay.
- The camera frame is exactly what Rhino Render (Cycles) renders. PhysCam warns about the
  two cases Rhino Render cannot reproduce (horizontal shift, vertical shift on a pitched or
  rolled camera).
- **Manual near/far clipping that really clips**: hidden clipping-plane objects, enabled only
  for the viewports looking through the camera, honoured by the viewport and by Rhino
  Render.
- Optional link to a Rhino Named View with explicit Push / Pull / Relink / Detach and an
  audit.
- Undo / redo for camera commands, import / paste / export of cameras, locked-layer handling.
- Experimental V-Ray camera settings (untested).
- Yak package for Rhino 8 (Mac and Windows; tested on Mac only).
