using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Composite;
using NyaFs.Processor.Scripting.Helper;
using NyaFs.Processor.Scripting.Configs;
using System;

namespace NyaFs.Processor.Scripting.Commands
{
    /// <summary>
    /// Direct partition table editing on a loaded raw disk image:
    ///   disk add {name} {size} [offset=...] [align=...] [file=...] [type options...]
    ///   disk remove {name}
    ///   disk resize {name} {size}
    ///   disk move {name} {offset}
    /// Supported for loaded MBR and GPT disks (not layout plans).
    /// </summary>
    public class Disk : ScriptStepGenerator
    {
        public Disk() : base("disk")
        {
            AddConfig(new AnyConfig(0));
        }

        public override ScriptStep Get(ScriptArgs Args) => new DiskScriptStep(Args.RawArgs);

        public class DiskScriptStep : ScriptStep
        {
            private readonly string[] Args;

            public DiskScriptStep(string[] Args) : base("disk")
            {
                this.Args = Args;
            }

            public override ScriptStepResult Exec(ImageProcessor Processor)
            {
                if ((Args == null) || (Args.Length == 0))
                    return Error("Usage: disk add <name> <size> [options], disk remove <name>, disk resize <name> <size>, disk move <name> <offset>");

                var Request = new DiskEditRequest();
                string Action = Args[0].Trim().ToLowerInvariant();
                switch (Action)
                {
                    case "add":
                        {
                            if (Args.Length < 3)
                                return Error("Usage: disk add <name> <size> [offset=...] [align=...] [file=...] [type options...]");
                            Request.Action = "add";
                            Request.Name = Args[1].Trim();
                            Request.SizeText = Args[2].Trim();
                            for (int I = 3; I < Args.Length; I++)
                            {
                                string Arg = Args[I];
                                int Eq = Arg.IndexOf('=');
                                if (Eq <= 0)
                                    return Error($"Invalid add option '{Arg}' (expected key=value)");
                                string Key = Arg.Substring(0, Eq).Trim().ToLowerInvariant();
                                string Value = Arg.Substring(Eq + 1).Trim();
                                if (Key == "offset")
                                    Request.OffsetText = Value;
                                else if (Key == "align")
                                    Request.AlignText = Value;
                                else if (Key == "file")
                                {
                                    var Resolved = this.DetectFilePath(Value);
                                    if (Resolved == null)
                                        return Error($"File '{Value}' not found!");
                                    Request.FilePath = Resolved;
                                }
                                else
                                    Request.Options[Key] = Value;
                            }
                            break;
                        }
                    case "remove":
                    case "rm":
                    case "delete":
                        if (Args.Length != 2)
                            return Error("Usage: disk remove <name>");
                        Request.Action = "remove";
                        Request.Name = Args[1].Trim();
                        break;
                    case "resize":
                        if (Args.Length != 3)
                            return Error("Usage: disk resize <name> <size>");
                        Request.Action = "resize";
                        Request.Name = Args[1].Trim();
                        Request.SizeText = Args[2].Trim();
                        break;
                    case "move":
                        if (Args.Length != 3)
                            return Error("Usage: disk move <name> <offset>");
                        Request.Action = "move";
                        Request.Name = Args[1].Trim();
                        Request.OffsetText = Args[2].Trim();
                        break;
                    default:
                        return Error($"Unknown disk action '{Args[0]}' (supported: add, remove, resize, move)");
                }

                var Plan = Processor.GetBlob().BuildPlan;
                if ((Plan == null) || (Plan.Root == null))
                    return Error("No build plan is loaded");

                if (!DiskImageEditor.Apply(Plan.Root, Processor.Plugins, Request,
                    out var ApplyError, out var RemovedNode, out var Message))
                    return new ScriptStepResult(ScriptStepStatus.Error, ApplyError);

                if (RemovedNode != null)
                    CleanupRemoved(Processor, Plan, RemovedNode);

                return new ScriptStepResult(ScriptStepStatus.Ok, Message);
            }

            private static void CleanupRemoved(ImageProcessor Processor, ImageBuildPlan Plan,
                ImageBuildNode Node)
            {
                var Active = Processor.ActiveNode;
                if (Active != null)
                {
                    bool Under;
                    if (Active == Node)
                        Under = true;
                    else if (!String.IsNullOrEmpty(Node.Path))
                        Under = Active.Path.StartsWith(Node.Path + "/", StringComparison.OrdinalIgnoreCase);
                    else
                        Under = false;
                    if (Under)
                        Processor.ActiveNode = null;
                }

                var Blob = Processor.GetBlob();
                if ((Node.Fs != null) && (Blob.GetFilesystem(0) == Node.Fs))
                    Blob.SetFilesystem(0, null);
                if ((Node.Kernel != null) && (Blob.GetKernel(0) == Node.Kernel))
                    Blob.SetKernel(0, null);
                if ((Node.Dtb != null) && (Blob.GetDevTree(0) == Node.Dtb))
                    Blob.SetDevTree(0, null);
            }

            private static ScriptStepResult Error(string Message) =>
                new ScriptStepResult(ScriptStepStatus.Error, Message);
        }
    }
}
