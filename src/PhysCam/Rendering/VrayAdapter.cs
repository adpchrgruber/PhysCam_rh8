using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using PhysCam.Data;
using PhysCam.Model;
using Rhino.Display;

namespace PhysCam.Rendering
{
    /// <summary>
    /// Optional V-Ray for Rhino integration.
    ///
    /// PhysCam never references a V-Ray assembly at compile time. At run time this adapter looks for the public
    /// scripting entry point documented by Chaos ("V-Ray Script Access": namespace VRayForRhino, class VRay, with
    /// Scene / Plugin / Param / Value) and talks to it through reflection only. No V-Ray UI is automated.
    ///
    /// STATUS: EXPERIMENTAL / UNVERIFIED. This code was written against the public documentation without a V-Ray
    /// installation to test with (V-Ray for Rhino is Windows-only). Every parameter write is checked at run time and
    /// reported individually; nothing is claimed to work until it has been confirmed on a real installation.
    /// See docs/vray-compatibility.md.
    /// </summary>
    public sealed class VrayAdapter : ICameraRendererAdapter
    {
        const string EntryTypeName = "VRayForRhino.VRay";

        /// <summary>One PhysCam value mapped to a V-Ray scene plugin parameter.</summary>
        public sealed class Mapping
        {
            public string Plugin, Param, Description;
            public Func<CameraRecord, SolvedCamera, object> Value;
            public Func<CameraRecord, bool> When;
        }

        /// <summary>The complete mapping table. docs/vray-compatibility.md mirrors this list.</summary>
        public static readonly Mapping[] Mappings =
        {
            new Mapping { Plugin = "SettingsOutput", Param = "img_width", Description = "Output width (px)", Value = (r, s) => r.OutputWidth },
            new Mapping { Plugin = "SettingsOutput", Param = "img_height", Description = "Output height (px)", Value = (r, s) => r.OutputHeight },
            new Mapping { Plugin = "CameraPhysical", Param = "film_width", Description = "Effective film gate width (mm)", Value = (r, s) => s.GateWidth },
            new Mapping { Plugin = "CameraPhysical", Param = "focal_length", Description = "Focal length (mm)", Value = (r, s) => s.FocalLength },
            new Mapping { Plugin = "CameraPhysical", Param = "horizontal_offset", Description = "Horizontal film offset (fraction of frame width)", Value = (r, s) => s.EffectiveShiftHPercent / 100.0 },
            new Mapping { Plugin = "CameraPhysical", Param = "vertical_offset", Description = "Vertical film offset (fraction of frame height)", Value = (r, s) => s.EffectiveShiftVPercent / 100.0 },
            new Mapping { Plugin = "CameraPhysical", Param = "f_number", Description = "Aperture f-number", Value = (r, s) => r.VRay.FNumber },
            new Mapping { Plugin = "CameraPhysical", Param = "shutter_speed", Description = "Shutter speed (1/s)", Value = (r, s) => r.VRay.ShutterSpeed },
            new Mapping { Plugin = "CameraPhysical", Param = "ISO", Description = "Film speed (ISO)", Value = (r, s) => r.VRay.Iso },
            new Mapping { Plugin = "CameraPhysical", Param = "use_dof", Description = "Depth of field on/off", Value = (r, s) => r.VRay.DepthOfField },
            new Mapping { Plugin = "CameraPhysical", Param = "specify_focus", Description = "Use explicit focus distance", Value = (r, s) => true, When = r => r.VRay.FocusOnTarget },
            new Mapping { Plugin = "CameraPhysical", Param = "focus_distance", Description = "Focus distance = camera-to-target distance (model units)", Value = (r, s) => s.TargetDistance, When = r => r.VRay.FocusOnTarget },
            new Mapping { Plugin = "RenderView", Param = "clipping", Description = "Camera clipping on/off", Value = (r, s) => !r.AutoClip },
            new Mapping { Plugin = "RenderView", Param = "clipping_near", Description = "Near clipping distance", Value = (r, s) => r.NearClip, When = r => !r.AutoClip },
            new Mapping { Plugin = "RenderView", Param = "clipping_far", Description = "Far clipping distance", Value = (r, s) => r.FarClip, When = r => !r.AutoClip },
        };

        public static readonly string[] ProbedPlugins = { "CameraPhysical", "SettingsCamera", "RenderView", "SettingsOutput" };

        public string Name { get { return "V-Ray"; } }

        static Type FindEntryType()
        {
            try
            {
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type t = null;
                    try { t = asm.GetType(EntryTypeName, false); } catch { }
                    if (t != null) return t;
                }
            }
            catch { }
            return null;
        }

        public bool IsAvailable { get { return FindEntryType() != null; } }

        public string Status
        {
            get
            {
                return IsAvailable
                    ? "V-Ray scripting interface detected. Mapping is EXPERIMENTAL and unverified - check the result of each Apply."
                    : "V-Ray for Rhino not detected in this session (it is Windows-only). Settings are stored with the camera but not applied.";
            }
        }

        public bool AppliesOnActivate(CameraRecord record)
        {
            return record.VRay != null && record.VRay.Enabled && record.VRay.ApplyOnActivate;
        }

        public AdapterResult Apply(CameraStore store, CameraRecord record, SolvedCamera solved, RhinoView view)
        {
            var result = new AdapterResult();
            Type entry = FindEntryType();
            if (entry == null) return result.Fail("V-Ray for Rhino is not loaded.");

            object scene;
            try { scene = GetMember(entry, null, "Scene"); }
            catch (Exception ex) { return result.Fail("Could not reach VRay.Scene: " + Unwrap(ex)); }
            if (scene == null) return result.Fail("VRay.Scene returned nothing.");

            int ok = 0, failed = 0;
            TryInvoke(scene, "BeginChange");
            try
            {
                foreach (Mapping m in Mappings)
                {
                    if (m.When != null && !m.When(record)) continue;
                    object value = m.Value(record, solved);
                    string error;
                    if (SetParam(scene, m.Plugin, m.Param, value, out error)) ok++;
                    else { failed++; result.Note(m.Plugin + "." + m.Param + " not set (" + error + ")"); }
                }
            }
            finally { TryInvoke(scene, "EndChange"); }
            TryInvokeStatic(entry, "RefreshUI");

            result.Success = failed == 0;
            result.Note(ok + " parameter(s) written, " + failed + " failed. Values written to the V-Ray scene may be overridden by the V-Ray UI at render time - verify in the Asset Editor.");
            return result;
        }

        /// <summary>Lists the camera-related parameters V-Ray actually exposes in this session, for the compatibility report.</summary>
        public string Probe()
        {
            var sb = new StringBuilder();
            Type entry = FindEntryType();
            if (entry == null) return "V-Ray for Rhino scripting interface (" + EntryTypeName + ") is not loaded in this Rhino session.";
            sb.AppendLine("V-Ray scripting interface: " + entry.Assembly.FullName);
            foreach (string member in new[] { "Version", "VRayVersion" })
            {
                try { sb.AppendLine(member + ": " + GetMember(entry, null, member)); } catch { }
            }
            object scene;
            try { scene = GetMember(entry, null, "Scene"); }
            catch (Exception ex) { return sb + "Could not reach VRay.Scene: " + Unwrap(ex); }

            foreach (string pluginName in ProbedPlugins)
            {
                object plugin = GetPlugin(scene, pluginName);
                if (plugin == null) { sb.AppendLine("[" + pluginName + "] not found"); continue; }
                sb.AppendLine("[" + pluginName + "]");
                IEnumerable names = null;
                try { names = GetMember(plugin.GetType(), plugin, "ParamNames") as IEnumerable; } catch { }
                if (names == null) { sb.AppendLine("  (ParamNames not available)"); continue; }
                foreach (object n in names)
                {
                    string name = Convert.ToString(n, CultureInfo.InvariantCulture);
                    string value = "?", type = "?";
                    try
                    {
                        object param = plugin.GetType().InvokeMember("Param", BindingFlags.InvokeMethod | BindingFlags.Public | BindingFlags.Instance, null, plugin, new object[] { name });
                        if (param != null)
                        {
                            try { value = Convert.ToString(GetMember(param.GetType(), param, "Value"), CultureInfo.InvariantCulture); } catch { }
                            try { type = Convert.ToString(GetMember(param.GetType(), param, "TypeAsString"), CultureInfo.InvariantCulture); } catch { }
                        }
                    }
                    catch { }
                    sb.AppendLine("  " + name + " : " + type + " = " + value);
                }
            }
            sb.AppendLine();
            sb.AppendLine("PhysCam mapping table:");
            foreach (Mapping m in Mappings)
            {
                object plugin = GetPlugin(scene, m.Plugin);
                bool exists = false;
                if (plugin != null)
                {
                    try { exists = plugin.GetType().InvokeMember("Param", BindingFlags.InvokeMethod | BindingFlags.Public | BindingFlags.Instance, null, plugin, new object[] { m.Param }) != null; } catch { }
                }
                sb.AppendLine("  " + m.Plugin + "." + m.Param + " -> " + (exists ? "parameter exists" : "NOT FOUND"));
            }
            return sb.ToString();
        }

        // ------------------------------------------------------------------ reflection helpers

        static object GetPlugin(object scene, string name)
        {
            Type t = scene.GetType();
            // Documented forms: VRay.Scene["SettingsOutput"] (C#) and Scene.Plugin("/SettingsOutput") (script).
            foreach (string candidate in new[] { name, "/" + name })
            {
                try
                {
                    PropertyInfo indexer = t.GetProperty("Item", new[] { typeof(string) });
                    if (indexer != null)
                    {
                        object p = indexer.GetValue(scene, new object[] { candidate });
                        if (p != null) return p;
                    }
                }
                catch { }
                try
                {
                    object p = t.InvokeMember("Plugin", BindingFlags.InvokeMethod | BindingFlags.Public | BindingFlags.Instance, null, scene, new object[] { candidate });
                    if (p != null) return p;
                }
                catch { }
            }
            return null;
        }

        static bool SetParam(object scene, string pluginName, string paramName, object value, out string error)
        {
            error = null;
            object plugin = GetPlugin(scene, pluginName);
            if (plugin == null) { error = "plugin not found"; return false; }
            object param;
            try
            {
                param = plugin.GetType().InvokeMember("Param", BindingFlags.InvokeMethod | BindingFlags.Public | BindingFlags.Instance, null, plugin, new object[] { paramName });
            }
            catch (Exception ex) { error = Unwrap(ex); return false; }
            if (param == null) { error = "parameter not found"; return false; }

            try
            {
                PropertyInfo valueProp = param.GetType().GetProperty("Value");
                if (valueProp == null || !valueProp.CanWrite) { error = "parameter value is read-only"; return false; }
                object current = null;
                try { current = valueProp.GetValue(param, null); } catch { }
                object converted = value;
                if (current != null && value != null && current.GetType() != value.GetType())
                    converted = Convert.ChangeType(value, current.GetType(), CultureInfo.InvariantCulture);
                valueProp.SetValue(param, converted, null);
                return true;
            }
            catch (Exception ex) { error = Unwrap(ex); return false; }
        }

        static object GetMember(Type type, object instance, string name)
        {
            BindingFlags flags = BindingFlags.Public | (instance == null ? BindingFlags.Static : BindingFlags.Instance);
            PropertyInfo p = type.GetProperty(name, flags);
            if (p != null) return p.GetValue(instance, null);
            FieldInfo f = type.GetField(name, flags);
            if (f != null) return f.GetValue(instance);
            return type.InvokeMember(name, flags | BindingFlags.InvokeMethod, null, instance, new object[0]);
        }

        static void TryInvoke(object instance, string method)
        {
            try { instance.GetType().InvokeMember(method, BindingFlags.InvokeMethod | BindingFlags.Public | BindingFlags.Instance, null, instance, new object[0]); }
            catch { }
        }

        static void TryInvokeStatic(Type type, string method)
        {
            try { type.InvokeMember(method, BindingFlags.InvokeMethod | BindingFlags.Public | BindingFlags.Static, null, null, new object[0]); }
            catch { }
        }

        static string Unwrap(Exception ex)
        {
            while (ex is TargetInvocationException && ex.InnerException != null) ex = ex.InnerException;
            return ex.Message;
        }
    }
}
