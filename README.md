# PhysCam

PhysCam is a plug-in for Rhino 8 and Rhino 9 that adds persistent physical/architectural camera objects. It is an additional camera workflow; it does not replace Named Views. A PhysCam stores position, target, focal length, sensor, lens shift, output size and optional V-Ray settings in the document, shows itself in the model as a glyph, target point and frustum, and can look through itself in a viewport.

## Features

- Multiple cameras per document, each with name, position, target, roll, focal length / horizontal FOV, sensor preset (Full Frame, APS-C, Medium Format, Custom) and gate fit.
- Projection switch, as in Blender's camera type: **Perspective**, **Two-point perspective** (auto-verticals), **Orthographic**, **Oblique** (cavalier, cabinet, plan oblique; viewport preview) and **Equirectangular** (360° panorama capture). See "Projections".
- Horizontal and vertical lens shift (asymmetric frustum) in every projection.
- **Eye height** above the world or the ground below the camera, with a lock that keeps it while you move the camera. See "Eye height".
- **Composition guides** (thirds, centre mark, horizon) in camera views, and image exports: a transparent **overlay PNG** to lay over a render, and a **360° panorama**. See "Guides and image exports".
- **Layout details**: look through a camera in a perspective or parallel detail on a layout.
- Output size and aspect presets; safe-frame overlay in camera views; optional write of the output size to Rhino render settings on activation.
- Model-space helpers: camera glyph, target point, frustum display.
- Optional link to a Rhino Named View with explicit Push / Pull / Relink / Detach and an on-demand audit.
- Stored V-Ray physical-camera settings with an experimental, untested adapter (see `docs/vray-compatibility.md`).

## Build

```
dotnet build src/PhysCam/PhysCam.csproj -c Release
```

Targets `net7.0` and `net48`. Output: `src/PhysCam/bin/Release/<tfm>/PhysCam.rhp`.

## Install

**Package (recommended).** PhysCam ships as one Rhino Package Manager (Yak) package for **Rhino 8 and Rhino 9**. It contains both builds (`net7.0` for Mac and Windows, `net48` for Windows in .NET Framework mode); Rhino 9 (9.1, .NET 10) loads the `net7.0` build. PhysCam also compiles cleanly against Rhino 9's RhinoCommon, with no obsolete-API warnings.

```
packaging/build-yak.sh
```

This builds Release, runs the tests and writes `dist/physcam-<version>-rh8_0-any.yak`. Install it by dragging the `.yak` onto a Rhino 8 or Rhino 9 window, or from a terminal with that Rhino's own `yak`:

```
"/Applications/Rhino 8.app/Contents/Resources/bin/yak" install --source "$PWD/dist" physcam
```

```
"/Applications/Rhino 9.app/Contents/Resources/bin/yak" install --source "$PWD/dist" physcam
```

It lands in `~/Library/Application Support/McNeel/Rhinoceros/packages/8.0/PhysCam/<version>/` (`packages/9.0/` for Rhino 9; Windows: `%APPDATA%\McNeel\Rhinoceros\packages\8.0\` or `9.0\`), and Rhino loads it on the next start. Remove it with `yak uninstall physcam` or in `PackageManager`. The version comes from `packaging/manifest.yml`; the build script refuses to run if it differs from `<Version>` in `PhysCam.csproj`. Publishing to the public Rhino package server (`yak login`, `yak push`) is a separate, manual step.

**Development build.** Drag `src/PhysCam/bin/Release/net7.0/PhysCam.rhp` into a Rhino 8 or 9 window, or load it with `PlugInManager`. Do not keep both: the package and a registered development build share one plug-in id, so remove one of them in `PlugInManager` / `PackageManager` first.

## Tests

```
dotnet run --project tests/PhysCam.Tests
```

Runs outside Rhino (the math has no native RhinoCommon calls) and references RhinoCommon from the Rhino install. 109 checks pass.

## Commands

| Command | Purpose |
|---|---|
| `PhysCam` | Open the panel. |
| `PhysCamNew` | Create a camera from the active viewport; optional `CreateNamedView` option. |
| `PhysCamActivate` | Look through a camera in the active viewport. On a layout: in the active or selected detail (asks for one otherwise). |
| `PhysCamImportNamedView` | Create a linked camera from an existing perspective Named View. |
| `PhysCamPush` | Write the camera into its linked Named View (asks before overwriting an externally changed one). |
| `PhysCamPull` | Set the camera from its linked Named View. |
| `PhysCamAudit` | Report the link state of every camera; adopts Named View renames into PhysCam's own record only. |
| `PhysCamDelete` | Delete a camera; asks whether to delete the linked Named View too (default: keep). |
| `PhysCamAutoVertical` | Toggle auto-verticals (two-point perspective) on a camera. |
| `PhysCamProjection` | Set a camera's projection: Perspective, TwoPoint, Orthographic, Oblique (asks for angle and depth) or Equirectangular. |
| `PhysCamHeight` | Set a camera's eye height; options `Reference` (World / Ground) and `Lock`. |
| `PhysCamCaptureOverlay` | Save the overlay (thirds, centre, horizon, border, info band) as a transparent PNG of the camera's output size. |
| `PhysCamCapture360` | Capture a 360 x 180° equirectangular panorama from the camera position (width in pixels, height is half). |
| `PhysCamVRayProbe` | List the camera parameters V-Ray exposes in this session. |
| `PhysCamVRayApply` | Send a camera's settings to V-Ray (experimental, untested). |

Commands that need a camera prompt for its name, defaulting to the one selected in the panel.

## Panel

- Camera list (name, Named View state) with New, Import View, Duplicate, Delete, Look Through, Match View, Select.
- Camera: name, position, target, roll, eye height (above World / Ground, lock), helper visibility.
- Lens: projection, sensor preset and size, gate fit, focal length, horizontal FOV, shift H/V %, ortho width, oblique angle / depth with presets.
- Output: pixel size, aspect lock and presets.
- Rhino Named View (directly after Output): sync state and Create, Push, Pull, Relink, Detach, Audit All.
- Collapsed expanders: Clipping (automatic, or manual near/far that really clips camera views and Rhino Render; see "Clipping"), V-Ray (profile: f-number, shutter, ISO, DoF, focus on target, apply on Look Through; Apply, Probe), Export images (Overlay PNG, 360° PNG) and Display (document settings: composition guides, frustums, safe frame, "viewport navigation moves the camera", set render resolution on Look Through, glyph size).

Sliders sit next to the numeric fields: focal length 8-600 mm (logarithmic), shift H/V +-100 %, roll +-180 deg, clipping near/far (logarithmic, disabled while Automatic). Double-clicking a shift or roll slider resets it to 0. Values outside a slider's range can still be typed into the field. Panel edits are not undoable but stay consistent with the model.

## Camera math conventions

- **Gate fit**: `Width` uses the sensor width as the horizontal gate and derives height from the output aspect. `Height` uses the sensor height as the vertical gate. `Crop` crops the output frame inside the physical sensor.
- **Shift** is a percentage of the effective frame width (H) or height (V). Positive is right/up. Shift moves the frame on the film plane; the view direction does not rotate, so the frustum is asymmetric.
- **Auto-vertical** levels the camera (optical axis perpendicular to the up axis) and computes the vertical (and horizontal) shift that keeps the original frame-centre ray at the centre. It is a lens shift, **not** an optical tilt. There is no Scheimpflug / tilt-shift focus plane. It is ignored when the camera aims more than 80 degrees from horizontal.

## Projections

| Projection | Viewport | Rhino Render |
|---|---|---|
| Perspective | Pinhole camera; lens shift gives an asymmetric frustum. | Exact, except horizontal shift and vertical shift on pitched/rolled cameras (see below). |
| Two-point perspective | The camera is levelled (verticals stay vertical) and a lens shift keeps the framing. Applied as a Rhino two-point view. | Exact. |
| Orthographic | Parallel view along the camera axis. The frame is **Ortho width** model units wide (Blender's orthographic scale). Switching from perspective keeps the framing: the ortho width becomes the frame width at the target. | Exact (verified: the rendered frame matches the viewport). |
| Oblique | Parallel projection onto the film plane, with depth drawn at **Oblique angle** (degrees counter-clockwise from the frame's right, the direction depth *away* from the camera goes) and scaled by **Oblique depth** (1 = cavalier, 0.5 = cabinet). Presets: Cavalier, Cabinet, Plan oblique (aim straight down; 270°, 1). The target plane stays in place. | Renders the plain orthographic view: the oblique shear is a **viewport preview** only. Use `ViewCaptureToFile` (it captures the preview) or Make2D-style workflows for drawings. |
| Equirectangular | Looking through shows a perspective view for aiming. | Not a Rhino camera type. `PhysCamCapture360` / "360° PNG" stitches six 90° viewport captures into a level 2:1 panorama in the active view's display mode. |

How the oblique preview works: the viewport is a parallel view along the camera axis, and while it draws objects PhysCam pushes a shear `p' = p + w·(depth − target distance)` onto the display pipeline's model transform (`w` = angle and depth in the frame). The geometry itself is never changed, so you can keep modelling in other viewports; the camera view is for looking, not for precise picking. The idea of drawing oblique projections this way comes from [Obliq](https://github.com/criticalsoftware-lab/obliq) by Critical Software Lab; PhysCam's implementation is its own.

Rhino moves a parallel view's camera far back along its axis to keep the scene in front of it (verified in 8.37). PhysCam ignores that movement: it does not count as navigation, and "Viewport navigation moves the camera" keeps the camera's own position along the axis.

A Named View or `Match View` / `PhysCamNew` taken from a parallel view gives an orthographic camera.

## Eye height

The eye height is measured along the camera's up axis (world Z by default) in model units:

- **above World**: from the world plane (Z = 0).
- **above Ground**: from the first visible surface, polysurface, extrusion, mesh or SubD straight below the camera, inside blocks too. If the eye is inside a closed solid (moved sideways into a higher platform or terrain), the ground is the top of that solid. With nothing below, the world plane is used and the panel says so.

Editing the height moves camera and target together, so the aim and framing stay. **Lock eye height** keeps the height after every change: moving the glyph or target, typing a position, or navigating a camera view with "Viewport navigation moves the camera" on. With Ground, a locked camera follows floors and terrain: in the test scene a camera moved onto a 3 m platform (a block) rose from 1.6 m to 4.6 m and came back down when moved off it. The height is shown in the camera view's label ("eye 1.6 m above ground (locked)").

## Guides and image exports

Display → Composition guides: **Thirds**, **Centre** mark and **Horizon** (where the eye-level plane meets the frame; perspective projections only). They are drawn inside the safe frame of camera views and are a document setting.

- **Overlay PNG** (panel → Export images, or `PhysCamCaptureOverlay`): a transparent PNG of the camera's output size with the guides, a frame border and an info band (camera, lens or projection, output size, eye height). It lines up with a render of the same camera: the guides are computed in frame coordinates, the same way as in the camera view.
- **360° PNG** (`PhysCamCapture360`): an equirectangular panorama (default 4096 x 2048) from the camera position, level, with the camera's heading in the image centre. It uses the active model viewport's display mode, which is borrowed and restored; PhysCam's own helpers and overlays are hidden during the capture. Tested: 2048 x 1024 in under a second in Shaded mode.

## Layout details

On a layout, Look Through (panel) or `PhysCamActivate` puts the camera into the active detail (double-clicked into) or the one selected detail; the command asks you to pick one otherwise. The detail is tracked like a model viewport: it follows camera edits, stays fitted when the page is zoomed, gets the safe frame and guides, and manual near/far clipping planes are enabled for it. A locked detail is refused with a message. Model-space helpers (frustums) are never drawn on the paper itself.

## Rendering with Rhino Render

Rhino Render fits the render size to the viewport frustum, not to the output size. As in `ON_Viewport::SetFrustumAspect`, the frustum is made square on its shorter side and the long side of the output is extended around the same centre. PhysCam builds the viewport frustum so that this region is exactly the camera frame (`CameraSolver.RenderRegion` / `FrustumForFrame`).

Consequences:

- When the viewport is less elongated than the output (for example a portrait render in a landscape viewport, or 16:9 in a 1.4:1 viewport), the rendered frame is larger than the viewport. The camera view shows the out-of-view edges in red with a note to resize the viewport toward the output aspect.
- Verified exact (sphere markers at 5 % and 95 % of the frame land at 5 % and 95 % of the rendered image) with no lens shift, with vertical shift on a level camera, and with a camera aimed upward using Auto verticals.
- Level cameras (no pitch, no roll: auto-vertical or horizontal aim) are applied as Rhino two-point perspective viewports. Plain perspective viewports make RhinoCycles invert vertical frustum asymmetry (vertical shift renders mirrored); two-point viewports map it correctly.

Not reproducible in Rhino Render (a Rhino limitation):

- **Horizontal lens shift.** RhinoCycles takes the field of view from the larger half-width of the frustum (`GetCameraAngles`), so the image renders wider (measured 1.3x at +15 % shift).
- **Vertical shift on a pitched or rolled camera.** It renders inverted.

PhysCam shows a warning in the panel and in the camera view for these cases. Other renderers may behave differently; V-Ray is untested.

## Clipping

Each camera has **Automatic** clipping (the default) or manual **Near / Far** distances, measured from the camera along its view axis (planes parallel to the film plane).

- **Automatic** clips nothing. Rhino fits a viewport's near/far to the scene on every redraw, so the frustum distances PhysCam puts into the projection have no effect (verified: a far value set through the projection is replaced by Rhino's own on the next redraw).
- **Manual** near/far is done with Rhino clipping-plane objects. While a viewport looks through the camera (Look Through / `PhysCamActivate`), PhysCam keeps two clipping-plane objects named `<camera>.NearClip` and `<camera>.FarClip` on the `PhysCam` layer. They are hidden, tagged with the camera id and enabled **only for the viewports looking through that camera**. Other viewports and other cameras are unaffected.
- **Rhino Render (Cycles) honours them.** Verified on Rhino 8.37 for Mac: with near 50 / far 150, spheres placed at depths 20 to 200 render only between 60 and 140, the same as the viewport. The clipping planes themselves never show up in a render. The Raytraced display mode also runs on Cycles but was not checked.
- The planes keep clipping while hidden, and while the `PhysCam` layer is off or locked. If Rhino's `Show` command reveals them, PhysCam hides them again.
- The planes are derived state. They follow the camera when it moves or its lens or near/far changes, and they are deleted when clipping is set back to Automatic, when the viewport leaves the camera view (navigation, another view restored) or when the camera is deleted. When an undo or redo restores a camera record, the planes follow it.
- They are not meant to be kept. Planes saved in a file are deleted when the file is opened, and the document is not marked modified. Planes arriving through Import are deleted the same way (by design, not tested live). Look Through again after opening a file.
- "Show clipping planes" (Display) draws the same near/far distances inside each frustum. With Automatic it draws PhysCam's estimate (`0.01 x` / `100 x` the target distance), which does not clip anything.
- Renderer adapters (V-Ray) receive the same near/far values through their own camera settings (untested).

Not covered: a Named View (Rhino's or a synced one) does not carry the clipping. Rhino's construction grid and axes are not clipped. Rhino Render's ground plane was not clipped in the test. A clipping plane's "depth" (slab) setting is ignored by Cycles, which is why near and far are separate planes.

## Named View sync

A camera may be linked to one Named View, and a Named View to only one camera: Push, Relink and Import refuse a Named View that another camera is linked to, and refuse ambiguous duplicate Named View names (rename the duplicate in Rhino first). The link is tracked by Named View id (name as fallback) plus snapshots of the camera pose and Named View pose at the last sync. Poses are compared with a tolerance derived from the document absolute tolerance, so comparison is stable at georeferenced coordinates.

States: Not linked, In sync, Camera changed, Named View changed externally (also used when both sides changed), Named View missing, Link unresolved.

Actions: Create (new linked Named View), Push (camera to Named View), Pull (Named View to camera), Relink (link to another Named View, nothing overwritten), Detach (remove link, keep the Named View), Audit.

**Nothing is ever written to a Named View automatically.** States are evaluated on demand (panel refresh, `PhysCamAudit`); every write is an explicit user action. `PhysCamAudit` is the reconcile action; the only thing it changes is adopting a Named View rename into PhysCam's own record.

## Persistence

Data is stored as plug-in document data (`src/PhysCam/Data/StoreSerializer.cs`): 3dm chunk version 1.0, containing an `ArchivableDictionary` with `SchemaVersion` = 1, document settings and one sub-dictionary per camera.

- Adding optional keys needs no schema bump: missing keys fall back to defaults, unknown keys are ignored.
- Changing the meaning of an existing key needs a `SchemaVersion` bump and a step in `Migrate` (currently empty; schema 1 is the first).
- A different chunk major version is not read (cameras are not loaded, a message is shown). A newer schema in the same chunk major loads with a warning.
- The dictionary has an optional `ModelUnitSystem` key (the writing document's units).
- Open / New replace the document's cameras with the file's. Import / Paste merge: camera ids already present are skipped and names are made unique. Insert, worksession references and linked block definitions ignore PhysCam data.
- Merged cameras are scaled to the document units when the source file records its units. Files saved earlier have no key and are merged unscaled; custom units are not scaled.
- An imported Named View link is kept only if the host has a Named View with the same id that is not linked to another camera; otherwise the link is cleared.
- Export Selected and clipboard copy write only the cameras whose glyph is selected.

## Helpers

- The camera glyph is a block instance `PhysCam.Glyph` on layer `PhysCam`. It is made only of curves, so it never renders. Its geometry was generated from the project's own wireframe artwork (not included in the repository) and is stored in `Display/GlyphData.cs`.
- The target is a point object on the same layer.
- The frustum is drawn by a display conduit (not geometry in the document).
- Moving or rotating the helpers with standard Rhino tools updates the camera. Copying or pasting the glyph creates a copy camera. Deleting the glyph hides the helpers but keeps the camera; a deleted glyph block definition is restored or recreated.
- In a viewport that looks through a PhysCam (via Look Through or `PhysCamActivate`), no PhysCam helpers (glyphs, targets, frustums of any camera) are drawn; they reappear when the viewport leaves the camera view. A Named View restored from Rhino's own panel is not a tracked camera view, so helpers stay visible there.
- Re-importing a file whose cameras already exist skips their helpers.
- If the `PhysCam` layer is locked, helpers are still updated in place (their geometry is replaced ignoring lock modes; the layer is never unlocked). If an update fails, the camera record is kept and the failure is reported once.

### Undo / redo

`PhysCamNew`, `PhysCamImportNamedView`, `PhysCamPull`, `PhysCamDelete` and `PhysCamAutoVertical` are undoable: they record camera snapshots in custom undo events. Undoing a glyph delete restores the same camera; undo/redo of a glyph copy removes/restores the copy camera. Named Views are not restored by Undo.

## Known limitations

- The V-Ray mapping is untested. See `docs/vray-compatibility.md`.
- Rhino's `NamedViewTable.Add(ViewInfo)` ignores edited projections in Rhino 8.37, so PhysCam writes Named Views by briefly applying the projection to the active viewport and restoring it.
- Rhino has no reliable Named View change/rename event, so sync state is evaluated on demand.
- Manual near/far clipping only applies in viewports that currently look through the camera (and in renders of those views). A Named View restored from Rhino's panel is not clipped. See "Clipping".
- Oblique is a viewport preview: Rhino Render renders the orthographic view, and picking in the oblique camera view uses the unsheared geometry. Selected objects are highlighted at their sheared positions, but the gumball is drawn at the unsheared position.
- Equirectangular panoramas come from viewport captures (display modes), not from Rhino Render.
- Rhino 7 is not supported: PhysCam uses Rhino 8 APIs (Named View ids, clipping-plane depth, export of selected objects, the panel icon); a trial compile against RhinoCommon 7 lists 20 gaps.
- A Named View restored from Rhino's own panel shows the same frame, but the viewport is not tracked as a "camera view" (no safe-frame overlay, helpers stay visible) unless activated from PhysCam.
- Undo does not restore Named Views.
- Viewports looking through a camera are not re-attached after undo.
- Tested live on Rhino 8.37 and Rhino 9.1 (WIP, .NET 10) for Mac. Rhino 9 got the same 0.10 checks: projections (oblique view stays attached), eye height lock through a block, manual clipping in the viewport and in Rhino Render, layout details with clipping, overlay and 360° exports, and importing a camera from a metre file into a millimetre document (scaled). Rhino 8.37 for Mac in detail: persistence and import/export, undo/redo, locked layers, helper hiding in camera views, Rhino Render framing and manual clipping; in 0.10: all five projections, the eye height lock (including through blocks), guides, overlay and 360° exports, layout details with clipping.
- The Windows build has not yet been tested in Rhino (only Mac).
- Rhino Render does not reproduce horizontal lens shift (the image renders about 1.3x wider at +15 % shift) or vertical shift on a pitched or rolled camera (it renders inverted). PhysCam warns in these cases. See "Rendering with Rhino Render".
- Rhino Render frames are larger than the viewport when the viewport aspect is far from the output aspect; resize the viewport toward the output aspect.

## Project layout

```
src/PhysCam/
  PhysCamPlugin.cs, CameraController.cs
  Commands/PhysCamCommands.cs     scriptable commands
  Model/                          CameraRecord, CameraSolver (pure math)
  Data/                           CameraStore, StoreSerializer (persistence)
  Views/                          ViewportService, NamedViewSync
  Display/                        HelperManager, ClipPlaneManager, PhysCamConduit, GlyphData
  Rendering/                      ICameraRendererAdapter, VrayAdapter
  UI/PhysCamPanel.cs              Eto dockable panel
tests/PhysCam.Tests/              math tests (run outside Rhino)
LICENSE, CHANGELOG.md, CITATION.cff
packaging/                        Yak manifest, icon, build-yak.sh
dist/                             built .yak package (committed)
docs/vray-compatibility.md        V-Ray compatibility report
```

## Credits and AI disclosure

PhysCam was co-created by **adpchrgruber** and generative AI.

**Use of generative AI.** The plug-in was developed in conversation with *Claude Opus 5.5*
(Anthropic), working as a coding agent in *Claude Code*, in November 2026. The AI:

- wrote the C# source code, the tests, and the build and packaging setup (`PhysCam.csproj`,
  the Yak package);
- ran experiments in a live Rhino 8 session, through McNeel's Rhino MCP Platform, to find
  out how Rhino behaves (render framing, clipping; the findings are in *Rendering with Rhino
  Render* and *Clipping*);
- drafted this README and the changelog.

**Human contribution.** adpchrgruber conceived the plug-in, set its requirements and
direction, made the design and naming decisions, reviewed the results, tested it on
Rhino 8 for Mac, and published it. The author takes responsibility for the released
software.

**Citing the AI tools.** APA 7:

> Anthropic. (2026). *Claude* (Opus 5.5 version) [Large language model].
> https://www.anthropic.com/claude
>
> Anthropic. (2026). *Claude Code* [Computer software]. https://claude.com/claude-code

**Citing PhysCam.** See [`CITATION.cff`](CITATION.cff), or *Cite this repository* on the
GitHub page.

**Acknowledgements.** The oblique preview follows the approach of [Obliq](https://github.com/criticalsoftware-lab/obliq) by Critical Software Lab (MIT License): a shear pushed onto the display pipeline's model transform. Rhinoceros® is a registered trademark of Robert McNeel & Associates;
PhysCam is not affiliated with or endorsed by McNeel.

## License

[MIT](LICENSE)
