# Changelog

## 0.10.0-beta — 2026-12-03

- **Projection switch** (like Blender's camera type): Perspective, Two-point perspective
  (auto-verticals), Orthographic (ortho width), Oblique (cavalier, cabinet, plan oblique;
  live viewport preview, following Obliq's approach) and Equirectangular (360°).
- **Eye height** above the world or the ground below the camera (blocks included), with a
  lock that keeps it while the camera moves; a camera moved onto a platform steps up.
  `PhysCamHeight`.
- **Composition guides**: thirds, centre mark and horizon in camera views.
- **Overlay PNG**: guides, frame border and camera info as a transparent PNG of the output
  size. `PhysCamCaptureOverlay`.
- **360° panorama**: equirectangular PNG stitched from six viewport captures.
  `PhysCamCapture360`.
- **Layout details**: look through a camera in a perspective or parallel detail, with safe
  frame, guides and clipping.
- `PhysCamProjection`; Match View / New from a parallel view gives an orthographic camera.
- Fixed: camera frustums were drawn on the paper of layout pages.
- **Rhino 9**: the same package installs and runs in Rhino 9.1 (.NET 10); all 0.10 features
  were verified there as well as in Rhino 8.37 (Mac). Rhino 7 is not supported (see README).
- Oblique view: selected objects are highlighted at their sheared positions.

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
