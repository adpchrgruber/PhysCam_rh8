# PhysCam / V-Ray for Rhino compatibility report

Status: **UNVERIFIED. Nothing in this report is a claim of support.** The V-Ray adapter is written against public documentation and has never run against a V-Ray installation.

## 1. Investigation environment

- macOS (Darwin), Rhino 8.37 for Mac.
- V-Ray for Rhino is **not installed** on this machine. Only Chaos licensing/cloud services are present (`/Applications/Chaos/{Cosmos,UnifiedLogin,VRLService}`). No V-Ray for Rhino plug-in or assembly was found on disk.
- V-Ray for Rhino is Windows-only. Chaos has stated there is no dedicated development for macOS (McNeel forum: https://discourse.mcneel.com/t/v-ray-rhino-8-mac/174588 and https://discourse.mcneel.com/t/rhino-8-mac-vray/168578).
- Consequence: no part of the V-Ray mapping could be exercised. The only thing verified is that the plug-in builds for net7.0 and net48 and loads in Rhino 8 Mac with V-Ray absent; the adapter then reports "not detected".

## 2. What the adapter relies on

Public API documented by Chaos on the "V-Ray Script Access" page: https://documentation.chaos.com/space/VRHINO/116130923/V-Ray+Script+Access

- Python modules: `rhVRay` (Rhino 7, IronPython) and `rh8VRay` (Rhino 8, CPython 3.9).
- C#: namespace `VRayForRhino`, entry class `VRay`, `VRay.Scene`, `VRay.Render(mode, engine, timeout)`, `VRay.RefreshUI`.
- Scene methods include `Plugin(name)`, `PluginsByType`, `BeginChange`/`EndChange` (Python: `Transaction()`), `LoadSettings`/`SaveSettings`.
- `RhinoScriptScenePlugin` has `Param(name)`, `ParamNames`, `Params`. `RhinoScriptSceneParam` has `Value`, `Type`, `TypeAsString`.
- The assembly name is not stated in the documentation. The adapter therefore searches loaded assemblies for the type `VRayForRhino.VRay`.
- Caveat from the documentation: some UI parameters are "user data" (`isUserData="1"` in exported `.vropt` files). Writing only the scene parameter changes the scene but not the V-Ray UI, and the value may be overwritten at render time.

Camera plugins named in a Chaos forum thread: `RenderView`, `SettingsCamera`, `CameraPhysical`. Most physical settings live in `CameraPhysical`, with overlap with `SettingsCamera`. A forum example sets `vray.Scene.Plugin("/CameraPhysical").horizontal_shift`.

**The parameter names in PhysCam's mapping come from the generic V-Ray AppSDK `CameraPhysical` / `RenderView` / `SettingsOutput` plugin definitions and are UNVERIFIED for V-Ray for Rhino.** The forum example uses `horizontal_shift`, which is not a name PhysCam writes (see section 4).

## 3. How the adapter works

Source: `src/PhysCam/Rendering/VrayAdapter.cs`, behind `ICameraRendererAdapter`.

- Reflection only. No compile-time reference to any V-Ray assembly. No UI automation.
- `IsAvailable` is true when `VRayForRhino.VRay` is found in a loaded assembly.
- `Apply` reads `VRay.Scene`, calls `BeginChange`, writes each mapping row (looking up the plug-in via the scene indexer or `Plugin(name)`, with and without a leading `/`, then `Param(name).Value`), calls `EndChange`, then `VRay.RefreshUI`. Values are converted to the parameter's current .NET type. Each row's success or failure is reported individually; the result notes that the V-Ray UI may override scene values.
- `Probe` lists `ParamNames`, types and values for `CameraPhysical`, `SettingsCamera`, `RenderView`, `SettingsOutput`, then checks whether every mapping row's parameter exists.
- Commands: `PhysCamVRayProbe`, `PhysCamVRayApply`. The panel has "Apply to V-Ray" and "Probe" buttons. Optional "Apply on Look Through" per camera.
- The Rhino viewport adapter always runs on activation and is independent of V-Ray.

## 4. Mapping table

Every row is **Mapped in code, NOT tested.** "Value" is as computed in `VrayAdapter.Mappings` from the camera record (`r`) and `CameraSolver.Solve` output (`s`).

| PhysCam value | V-Ray plugin.param | How the value is computed | Written when | Status |
|---|---|---|---|---|
| Output width (px) | `SettingsOutput.img_width` | `r.OutputWidth` | always | Mapped in code, NOT tested |
| Output height (px) | `SettingsOutput.img_height` | `r.OutputHeight` | always | Mapped in code, NOT tested |
| Effective film gate width (mm) | `CameraPhysical.film_width` | `s.GateWidth`: sensor width for gate fit Width; sensor height x output aspect for Height; Crop uses whichever fits inside the sensor | always | Mapped in code, NOT tested |
| Focal length (mm) | `CameraPhysical.focal_length` | `s.FocalLength` (= `r.FocalLength`) | always | Mapped in code, NOT tested |
| Horizontal shift | `CameraPhysical.horizontal_offset` | `s.EffectiveShiftHPercent / 100` = shift in mm / gate width, as a fraction | always | Mapped in code, NOT tested |
| Vertical shift (including auto-vertical) | `CameraPhysical.vertical_offset` | `s.EffectiveShiftVPercent / 100` = shift in mm / gate height; includes the shift computed by auto-vertical | always | Mapped in code, NOT tested |
| F-number | `CameraPhysical.f_number` | `r.VRay.FNumber` | always | Mapped in code, NOT tested |
| Shutter speed (1/s) | `CameraPhysical.shutter_speed` | `r.VRay.ShutterSpeed` | always | Mapped in code, NOT tested |
| ISO | `CameraPhysical.ISO` | `r.VRay.Iso` | always | Mapped in code, NOT tested |
| Depth of field | `CameraPhysical.use_dof` | `r.VRay.DepthOfField` | always | Mapped in code, NOT tested |
| Explicit focus distance flag | `CameraPhysical.specify_focus` | constant `true` | `FocusOnTarget` on | Mapped in code, NOT tested |
| Focus distance | `CameraPhysical.focus_distance` | `s.TargetDistance` = camera-to-target distance in model units | `FocusOnTarget` on | Mapped in code, NOT tested |
| Clipping on/off | `RenderView.clipping` | `!r.AutoClip` | always | Mapped in code, NOT tested |
| Near clip | `RenderView.clipping_near` | `r.NearClip` | `AutoClip` off | Mapped in code, NOT tested |
| Far clip | `RenderView.clipping_far` | `r.FarClip` | `AutoClip` off | Mapped in code, NOT tested |

Not written by the V-Ray adapter, only by the Rhino viewport adapter: camera position, direction, up vector, roll and the asymmetric viewport frustum. Whether V-Ray derives these from the Rhino viewport is part of what needs testing.

Unit risk: `focus_distance` is written in model units; V-Ray's expected unit (scene units vs. metres) is unconfirmed.

## 5. Not mapped

| PhysCam / camera feature | Why it is not mapped |
|---|---|
| Optical tilt / Scheimpflug | PhysCam does not model it. Auto-vertical is a level camera plus a computed lens shift, not a tilt. |
| Exposure / white balance | No PhysCam data for it; not in the record. |
| Vignetting | No PhysCam data. |
| Bokeh / aperture shape | No PhysCam data. |
| Motion blur | No PhysCam data (only shutter speed is stored). |
| Lens distortion | No PhysCam data. |
| Camera type (physical vs. standard, etc.) | Not set by the adapter; the existing V-Ray camera type is left as is. |
| Camera position / orientation | Left to the Rhino viewport adapter; unverified that V-Ray follows it. |

Plug-in parameter names beyond the table above were not researched; the report does not assert that they exist.

## 6. Known risks to test

1. **Lens-shift semantics.** PhysCam's shift is a percentage of the effective frame (width for H, height for V). V-Ray's `horizontal_offset` / `vertical_offset` / lens shift semantics must be confirmed against a render. Forum posts say V-Ray lens shift does not behave like a real shift lens. The forum example uses `horizontal_shift`, which may be a different parameter from `horizontal_offset`.
2. **Asymmetric Rhino viewport frustum.** PhysCam's Rhino viewport adapter already sets the viewport to an asymmetric frustum. Whether V-Ray honours an asymmetric Rhino viewport frustum is untested. If it does, writing `horizontal_offset`/`vertical_offset` as well may double-apply the shift.
3. **User-data parameters.** Scene writes may not update the V-Ray UI and may be overwritten at render time (section 2).
4. **Parameter names and plug-in lookup form** (`"CameraPhysical"` vs `"/CameraPhysical"`, indexer vs `Plugin()`). The adapter tries both, but this is unverified.
5. **Overlap between `SettingsCamera` and `CameraPhysical`.** Which one is authoritative for the active camera type is unknown.

## 7. How to verify on Windows

1. Install V-Ray 6 or 7 for Rhino 8 on Windows. Record the exact version.
2. Build and load PhysCam in Rhino 8 (Windows). Note that the Windows build has not yet been tested in Rhino at all.
3. Run `PhysCamVRayProbe` and paste the full output into section 8 below. Check which mapping rows report "NOT FOUND" and the assembly name reported.
4. Create a camera, enable "Use V-Ray profile", run `PhysCamVRayApply`. Record every message it prints.
5. Render and compare against the PhysCam viewport safe frame for each of:
   - focal length / FOV
   - horizontal shift
   - vertical shift
   - auto-vertical camera
   - output size
   - depth-of-field focus distance (target point in focus; also check units)
   - clipping near/far
6. Also check the V-Ray UI (Asset Editor) shows the written values and that they survive a render.
7. Change a row's status to `Verified (V-Ray x.y, date)` only after that row passes. Record failures and the corrected parameter name or formula. If a name or formula changes, update `VrayAdapter.Mappings` and this table together.

## 8. Probe output

_Not yet collected. Paste `PhysCamVRayProbe` output from a Windows machine with V-Ray installed here._

```
(empty)
```
