using NyaFs.ImageFormat;
using System;

namespace NyaFs.Processor.Scripting.Commands
{
    /// <summary>
    /// Drop an element of the loaded build plan. The element is not written on store;
    /// its container is rebuilt without it. Only containers that declare support for
    /// child dropping (see CompositeImagePlugin.CanDropChildren) are allowed.
    /// </summary>
    public class Drop : ScriptStepGenerator
    {
        public Drop() : base("drop")
        {
            AddConfig(new ScriptArgsConfig(0, new ScriptArgsParam[]
            {
                new Params.StringScriptArgsParam("path")
            }));
        }

        public override ScriptStep Get(ScriptArgs Args) => new DropScriptStep(Args.RawArgs[0]);

        public class DropScriptStep : ScriptStep
        {
            private readonly string Path;

            public DropScriptStep(string Path) : base("drop")
            {
                this.Path = Path;
            }

            public override ScriptStepResult Exec(ImageProcessor Processor)
            {
                var Blob = Processor.GetBlob();
                var Plan = Blob.BuildPlan;
                if ((Plan == null) || (Plan.Root == null))
                    return new ScriptStepResult(ScriptStepStatus.Error, "No build plan is loaded");

                if (Plan.Root.Options.ContainsKey("plan.layout") || (Plan.Root.Raw == null))
                    return new ScriptStepResult(ScriptStepStatus.Error,
                        "drop is supported only for loaded images, not for layout templates");

                var Node = Plan.Find(Path, true);
                if (Node == null)
                    return new ScriptStepResult(ScriptStepStatus.Error, $"Build plan node '{Path}' is not found");

                if (Node.Removed)
                    return new ScriptStepResult(ScriptStepStatus.Warning, $"'{Node.Path}' is already dropped");

                if (Node == Plan.Root)
                    return new ScriptStepResult(ScriptStepStatus.Error, "Cannot drop the root image");

                var Parent = Plan.ParentOf(Node);
                if (Parent == null)
                    return new ScriptStepResult(ScriptStepStatus.Error, $"Parent of '{Node.Path}' is not found");

                if (!Parent.DropChildren)
                    return new ScriptStepResult(ScriptStepStatus.Error,
                        $"Container '{Parent.Format ?? Parent.Container ?? Parent.Kind.ToString()}' does not support dropping children");

                if (!Plan.Remove(Node))
                    return new ScriptStepResult(ScriptStepStatus.Error, $"Cannot drop '{Node.Path}'");

                var Active = Processor.ActiveNode;
                if ((Active != null) && ((Active == Node) || IsDescendant(Plan, Node, Active)))
                    Processor.ActiveNode = null;

                if ((Node.Fs != null) && (Blob.GetFilesystem(0) == Node.Fs))
                    Blob.SetFilesystem(0, null);
                if ((Node.Kernel != null) && (Blob.GetKernel(0) == Node.Kernel))
                    Blob.SetKernel(0, null);
                if ((Node.Dtb != null) && (Blob.GetDevTree(0) == Node.Dtb))
                    Blob.SetDevTree(0, null);

                return new ScriptStepResult(ScriptStepStatus.Ok,
                    $"Dropped '{Node.Path}'; '{Parent.Name}' will be rebuilt without it");
            }

            private static bool IsDescendant(ImageBuildPlan Plan, ImageBuildNode Parent, ImageBuildNode Node)
            {
                while (Node != null)
                {
                    if (Node == Parent)
                        return true;

                    Node = Plan.ParentOf(Node);
                }

                return false;
            }
        }
    }
}
