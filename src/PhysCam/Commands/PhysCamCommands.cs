using System;
using System.Collections.Generic;
using System.Linq;
using PhysCam.Data;
using PhysCam.Model;
using PhysCam.Rendering;
using PhysCam.UI;
using PhysCam.Views;
using Rhino;
using Rhino.Commands;
using Rhino.Input;
using Rhino.Input.Custom;
using Rhino.UI;

namespace PhysCam.Commands
{
    /// <summary>Shared helpers for the scriptable PhysCam commands.</summary>
    internal static class CommandUtil
    {
        public static CameraStore Store(RhinoDoc doc) { return PhysCamPlugin.Instance.GetStore(doc); }

        /// <summary>Asks for a camera by name. Defaults to the camera selected in the panel.</summary>
        public static CameraRecord PickCamera(RhinoDoc doc, string prompt, out Result result)
        {
            CameraStore store = Store(doc);
            result = Result.Nothing;
            if (store.Cameras.Count == 0)
            {
                RhinoApp.WriteLine("PhysCam: this document has no cameras. Use PhysCamNew.");
                return null;
            }
            CameraRecord selected = store.Selected ?? store.Cameras[0];
            RhinoApp.WriteLine("PhysCam cameras: " + string.Join(", ", store.Cameras.Select(c => "\"" + c.Name + "\"")));
            var gs = new GetString();
            gs.SetCommandPrompt(prompt);
            gs.SetDefaultString(selected.Name);
            gs.AcceptNothing(true);
            GetResult gr = gs.GetLiteralString();
            if (gr == GetResult.Cancel) { result = Result.Cancel; return null; }
            string name = gr == GetResult.Nothing ? selected.Name : (gs.StringResult() ?? "").Trim().Trim('"');
            CameraRecord r = store.FindByName(name);
            if (r == null)
            {
                RhinoApp.WriteLine("PhysCam: no camera named \"" + name + "\".");
                result = Result.Failure;
                return null;
            }
            result = Result.Success;
            return r;
        }

        public static string PickNamedView(RhinoDoc doc, string prompt, out Result result)
        {
            result = Result.Nothing;
            List<string> names = NamedViewSync.ViewNames(doc);
            if (names.Count == 0) { RhinoApp.WriteLine("PhysCam: this document has no Named Views."); return null; }
            RhinoApp.WriteLine("Named Views: " + string.Join(", ", names.Select(n => "\"" + n + "\"")));
            var gs = new GetString();
            gs.SetCommandPrompt(prompt);
            GetResult gr = gs.GetLiteralString();
            if (gr != GetResult.String) { result = Result.Cancel; return null; }
            string name = (gs.StringResult() ?? "").Trim().Trim('"');
            if (doc.NamedViews.FindByName(name) < 0)
            {
                RhinoApp.WriteLine("PhysCam: no Named View called \"" + name + "\".");
                result = Result.Failure;
                return null;
            }
            result = Result.Success;
            return name;
        }

        public static bool AskYesNo(string prompt, bool defaultYes, out bool cancelled)
        {
            cancelled = false;
            var go = new GetOption();
            go.SetCommandPrompt(prompt);
            int yes = go.AddOption("Yes");
            go.AddOption("No");
            go.AcceptNothing(true);
            GetResult gr = go.Get();
            if (gr == GetResult.Nothing) return defaultYes;
            if (gr != GetResult.Option) { cancelled = true; return false; }
            return go.Option().Index == yes;
        }
    }

    public class PhysCamPanelCommand : Command
    {
        public override string EnglishName { get { return "PhysCam"; } }
        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            Panels.OpenPanel(typeof(PhysCamPanel).GUID);
            return Result.Success;
        }
    }

    public class PhysCamNewCommand : Command
    {
        public override string EnglishName { get { return "PhysCamNew"; } }
        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            CameraStore store = CommandUtil.Store(doc);
            var gs = new GetString();
            gs.SetCommandPrompt("Camera name");
            gs.SetDefaultString(store.UniqueName("PhysCam"));
            gs.AcceptNothing(true);
            var link = new OptionToggle(false, "No", "Yes");
            gs.AddOptionToggle("CreateNamedView", ref link);
            string name = store.UniqueName("PhysCam");
            while (true)
            {
                GetResult gr = gs.GetLiteralString();
                if (gr == GetResult.Option) continue;
                if (gr == GetResult.Cancel) return Result.Cancel;
                if (gr == GetResult.String) name = gs.StringResult();
                break;
            }
            CameraRecord r = CameraController.CreateFromView(store, doc.Views.ActiveView, name);
            CameraController.RecordUndoForNew(doc, store, EnglishName, r);   // Undo removes the camera record with its helpers
            RhinoApp.WriteLine("PhysCam: created \"" + r.Name + "\" from the active viewport.");
            if (link.CurrentValue)
            {
                string message;
                if (NamedViewSync.CreateLinked(store, r, out message))
                    RhinoApp.WriteLine("PhysCam: created linked Named View \"" + r.LinkedViewName + "\".");
                if (message != null) RhinoApp.WriteLine("PhysCam: " + message);
                store.RaiseChanged();
            }
            return Result.Success;
        }
    }

    public class PhysCamActivateCommand : Command
    {
        public override string EnglishName { get { return "PhysCamActivate"; } }
        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            Result res;
            CameraRecord r = CommandUtil.PickCamera(doc, "Camera to look through", out res);
            if (r == null) return res;
            foreach (string m in CameraController.Activate(CommandUtil.Store(doc), r, doc.Views.ActiveView))
                RhinoApp.WriteLine("PhysCam: " + m);
            return Result.Success;
        }
    }

    public class PhysCamImportNamedViewCommand : Command
    {
        public override string EnglishName { get { return "PhysCamImportNamedView"; } }
        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            Result res;
            string name = CommandUtil.PickNamedView(doc, "Named View to import as PhysCam", out res);
            if (name == null) return res;
            CameraStore store = CommandUtil.Store(doc);
            string message;
            CameraRecord r = NamedViewSync.Import(store, name, out message);
            if (message != null) RhinoApp.WriteLine("PhysCam: " + message);
            if (r == null) return Result.Failure;
            CameraController.RecordUndoForNew(doc, store, EnglishName, r);
            CameraController.Add(store, r);
            RhinoApp.WriteLine("PhysCam: imported Named View \"" + name + "\" as camera \"" + r.Name + "\" (linked, in sync).");
            return Result.Success;
        }
    }

    public class PhysCamPushCommand : Command
    {
        public override string EnglishName { get { return "PhysCamPush"; } }
        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            Result res;
            CameraRecord r = CommandUtil.PickCamera(doc, "Camera to push to its Named View", out res);
            if (r == null) return res;
            CameraStore store = CommandUtil.Store(doc);
            string detail, message;
            SyncState state = NamedViewSync.Evaluate(doc, r, out detail);
            if (state == SyncState.NotLinked)
            {
                bool cancelled;
                if (!CommandUtil.AskYesNo("\"" + r.Name + "\" has no Named View. Create one?", true, out cancelled) || cancelled) return Result.Cancel;
                if (!NamedViewSync.CreateLinked(store, r, out message)) { RhinoApp.WriteLine("PhysCam: " + message); return Result.Failure; }
            }
            else if (state == SyncState.NamedViewMissing)
            {
                RhinoApp.WriteLine("PhysCam: " + detail);
                bool cancelled;
                if (!CommandUtil.AskYesNo("Re-create Named View \"" + r.LinkedViewName + "\"?", true, out cancelled) || cancelled) return Result.Cancel;
                if (!NamedViewSync.WriteNamedView(store, r, r.LinkedViewName, out message)) { RhinoApp.WriteLine("PhysCam: " + message); return Result.Failure; }
            }
            else
            {
                if (state == SyncState.InSync) { RhinoApp.WriteLine("PhysCam: already in sync."); return Result.Nothing; }
                if (state == SyncState.NamedViewChangedExternally || state == SyncState.LinkUnresolved)
                {
                    // Never overwrite an externally edited Named View without an explicit answer.
                    RhinoApp.WriteLine("PhysCam: " + detail);
                    bool cancelled;
                    if (!CommandUtil.AskYesNo("Overwrite Named View \"" + r.LinkedViewName + "\" with the camera?", false, out cancelled) || cancelled) return Result.Cancel;
                }
                if (!NamedViewSync.Push(store, r, out message)) { RhinoApp.WriteLine("PhysCam: " + message); return Result.Failure; }
            }
            if (message != null) RhinoApp.WriteLine("PhysCam: " + message);
            RhinoApp.WriteLine("PhysCam: pushed \"" + r.Name + "\" to Named View \"" + r.LinkedViewName + "\".");
            doc.Modified = true;
            store.RaiseChanged();
            return Result.Success;
        }
    }

    public class PhysCamPullCommand : Command
    {
        public override string EnglishName { get { return "PhysCamPull"; } }
        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            Result res;
            CameraRecord r = CommandUtil.PickCamera(doc, "Camera to update from its Named View", out res);
            if (r == null) return res;
            CameraStore store = CommandUtil.Store(doc);
            string detail, message;
            SyncState state = NamedViewSync.Evaluate(doc, r, out detail);
            if (state == SyncState.NotLinked || state == SyncState.NamedViewMissing)
            {
                RhinoApp.WriteLine("PhysCam: " + (detail ?? "this camera has no Named View."));
                return Result.Failure;
            }
            if (state == SyncState.InSync) { RhinoApp.WriteLine("PhysCam: already in sync."); return Result.Nothing; }
            if (state != SyncState.NamedViewChangedExternally || (detail != null && detail.StartsWith("Both")))
            {
                RhinoApp.WriteLine("PhysCam: " + detail);
                bool cancelled;
                if (!CommandUtil.AskYesNo("Replace the camera's position, lens and shift with the Named View?", false, out cancelled) || cancelled) return Result.Cancel;
            }
            CameraController.RecordUndo(doc, store, EnglishName, r);   // snapshot before the pull so Undo restores the record
            if (!NamedViewSync.Pull(store, r, out message)) { RhinoApp.WriteLine("PhysCam: " + message); return Result.Failure; }
            if (message != null) RhinoApp.WriteLine("PhysCam: " + message);
            CameraController.Commit(store, r, true);
            RhinoApp.WriteLine("PhysCam: pulled Named View \"" + r.LinkedViewName + "\" into \"" + r.Name + "\".");
            return Result.Success;
        }
    }

    /// <summary>Explicit reconcile: reports the link state of every camera. Read-only apart from adopting renames into PhysCam's own records.</summary>
    public class PhysCamAuditCommand : Command
    {
        public override string EnglishName { get { return "PhysCamAudit"; } }

        internal static List<string> Audit(CameraStore store, RhinoDoc doc)
        {
            var lines = new List<string>();
            if (store.Cameras.Count == 0) { lines.Add("PhysCam audit: no cameras."); return lines; }
            lines.Add("PhysCam audit (" + store.Cameras.Count + " camera(s)):");
            bool adopted = false;
            foreach (CameraRecord r in store.Cameras)
            {
                string oldName = r.LinkedViewName;
                if (NamedViewSync.AdoptRename(doc, r))
                {
                    adopted = true;
                    lines.Add("  " + r.Name + ": Named View was renamed \"" + oldName + "\" -> \"" + r.LinkedViewName + "\"; link updated.");
                }
                string detail;
                SyncState state = NamedViewSync.Evaluate(doc, r, out detail);
                lines.Add("  " + r.Name + ": " + NamedViewSync.Describe(state)
                    + (r.IsLinked ? " [" + r.LinkedViewName + "]" : "") + (detail != null ? " - " + detail : ""));
            }
            if (adopted) doc.Modified = true;
            lines.Add("No Named View was modified. Use Push / Pull / Relink to resolve differences.");
            return lines;
        }

        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            CameraStore store = CommandUtil.Store(doc);
            foreach (string line in Audit(store, doc)) RhinoApp.WriteLine(line);
            store.RaiseChanged();
            return Result.Success;
        }
    }

    public class PhysCamDeleteCommand : Command
    {
        public override string EnglishName { get { return "PhysCamDelete"; } }
        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            Result res;
            CameraRecord r = CommandUtil.PickCamera(doc, "Camera to delete", out res);
            if (r == null) return res;
            bool alsoView = false;
            if (r.IsLinked)
            {
                bool cancelled;
                alsoView = CommandUtil.AskYesNo("Also delete linked Named View \"" + r.LinkedViewName + "\"? <No>", false, out cancelled);
                if (cancelled) return Result.Cancel;
            }
            string name = r.Name;
            CameraStore store = CommandUtil.Store(doc);
            CameraController.RecordUndo(doc, store, EnglishName, r);   // Undo brings the record back with its helpers
            CameraController.Delete(store, r, alsoView);
            RhinoApp.WriteLine("PhysCam: deleted \"" + name + "\"" + (alsoView ? " and its Named View." : r.IsLinked ? "; the Named View was kept." : "."));
            return Result.Success;
        }
    }

    public class PhysCamAutoVerticalCommand : Command
    {
        public override string EnglishName { get { return "PhysCamAutoVertical"; } }
        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            Result res;
            CameraRecord r = CommandUtil.PickCamera(doc, "Camera to toggle auto verticals on", out res);
            if (r == null) return res;
            CameraStore store = CommandUtil.Store(doc);
            CameraController.RecordUndo(doc, store, EnglishName, r);   // snapshot before the change
            r.AutoVertical = !r.AutoVertical;
            CameraController.Commit(store, r, true);
            SolvedCamera s = CameraSolver.Solve(r);
            if (s.Warning != null) RhinoApp.WriteLine("PhysCam: " + s.Warning);
            else if (r.AutoVertical)
                RhinoApp.WriteLine("PhysCam: \"" + r.Name + "\" levelled; effective vertical shift " + s.EffectiveShiftVPercent.ToString("+0.00;-0.00;0.00") + "% (lens shift, not optical tilt).");
            else RhinoApp.WriteLine("PhysCam: auto verticals off for \"" + r.Name + "\".");
            return Result.Success;
        }
    }

    public class PhysCamVRayProbeCommand : Command
    {
        public override string EnglishName { get { return "PhysCamVRayProbe"; } }
        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            foreach (string line in RendererAdapters.VRay.Probe().Split('\n')) RhinoApp.WriteLine(line.TrimEnd('\r'));
            return Result.Success;
        }
    }

    public class PhysCamVRayApplyCommand : Command
    {
        public override string EnglishName { get { return "PhysCamVRayApply"; } }
        protected override Result RunCommand(RhinoDoc doc, RunMode mode)
        {
            if (!RendererAdapters.VRay.IsAvailable)
            {
                RhinoApp.WriteLine("PhysCam: " + RendererAdapters.VRay.Status);
                return Result.Nothing;
            }
            Result res;
            CameraRecord r = CommandUtil.PickCamera(doc, "Camera to send to V-Ray", out res);
            if (r == null) return res;
            AdapterResult result = RendererAdapters.VRay.Apply(CommandUtil.Store(doc), r, CameraSolver.Solve(r), doc.Views.ActiveView);
            foreach (string m in result.Messages) RhinoApp.WriteLine("PhysCam V-Ray: " + m);
            return result.Success ? Result.Success : Result.Failure;
        }
    }
}
