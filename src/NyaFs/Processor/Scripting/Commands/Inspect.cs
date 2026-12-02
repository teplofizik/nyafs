using NyaFs.ImageFormat;
using NyaFs.Processor.Scripting.Helper;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.Processor.Scripting.Commands
{
    /// <summary>
    /// inspect {localfile} - recursively list all discoverable sub-images of a file with
    /// their stable paths (usable later to load a specific sub-image).
    /// </summary>
    public class Inspect : ScriptStepGenerator
    {
        public Inspect() : base("inspect")
        {
            AddConfig(new ScriptArgsConfig(0, new ScriptArgsParam[] {
                new Params.LocalPathScriptArgsParam()
            }));
            AddConfig(new ScriptArgsConfig(1, new ScriptArgsParam[] {
                new Params.LocalPathScriptArgsParam(),
                new Params.StringScriptArgsParam("option")
            }));
        }

        public override ScriptStep Get(ScriptArgs Args)
        {
            string Path = null;
            HashKind? Hash = null;
            string Error = null;

            foreach (var Arg in Args.RawArgs)
            {
                if (Arg == "--hash")
                {
                    Hash = HashKind.Sha256;
                }
                else if (Arg.StartsWith("--hash="))
                {
                    if (!HashHelper.TryParse(Arg.Substring("--hash=".Length), out var Kind))
                        Error = $"Unknown hash algorithm: {Arg.Substring("--hash=".Length)}";
                    else
                        Hash = Kind;
                }
                else if (Arg == "--sha256")
                    Hash = HashKind.Sha256;
                else if (Arg == "--sha1")
                    Hash = HashKind.Sha1;
                else if (Arg == "--md5")
                    Hash = HashKind.Md5;
                else if (Path == null)
                    Path = Arg;
            }

            return new InspectScriptStep(Path, Hash, Error);
        }

        public class InspectScriptStep : ScriptStep
        {
            private string Path;
            private HashKind? Hash;
            private string Error;

            public InspectScriptStep(string Path, HashKind? Hash = null, string Error = null) : base("inspect")
            {
                this.Path = Path;
                this.Hash = Hash;
                this.Error = Error;
            }

            public override ScriptStepResult Exec(ImageProcessor Processor)
            {
                if (Error != null)
                    return new ScriptStepResult(ScriptStepStatus.Error, Error);

                if (Path == null)
                    return new ScriptStepResult(ScriptStepStatus.Error, "inspect requires a file path");

                var Filename = this.DetectFilePath(Path);
                if (Filename == null)
                    return new ScriptStepResult(ScriptStepStatus.Error, $"{Path} not found!");

                var Data = ImageData.OpenFile(Filename);
                var Inspector = new ImageInspector(Processor.Plugins);
                var Root = Inspector.Inspect(System.IO.Path.GetFileName(Filename), Data, Filename);

                Dump(Root, 0, Hash);

                Data.Dispose();

                return new ScriptStepResult(ScriptStepStatus.Ok, "Image inspected.");
            }

            private void Dump(ImageNode Node, int Indent, HashKind? Hash)
            {
                var Pad = new string(' ', Indent * 2);
                var Label = (Node.Path.Length == 0) ? $"{Node.Name} (root)" : Node.Path;

                var Info = $"{Node.Kind}/{Node.Format ?? "?"}";
                if (Node.Compression != ImageFormat.Types.CompressionType.IH_COMP_NONE)
                    Info += $" comp={Node.Compression}";
                if (Node.Children.Count > 0)
                    Info += Node.DropChildren ? " drop=yes" : " drop=no";

                Log.Write(0, $"{Pad}{Label}  [{Info}] {Node.Size} bytes");

                if (!String.IsNullOrEmpty(Node.Description))
                    Log.Write(0, $"{Pad}  {Node.Description}");

                if (Node.Options.Count > 0)
                {
                    var Options = new List<string>();
                    foreach (var Option in Node.Options)
                        Options.Add($"{Option.Key}={Option.Value}");
                    Log.Write(0, $"{Pad}  {String.Join(", ", Options)}");
                }

                if (Hash.HasValue)
                {
                    var Data = Node.Source;
                    if ((Data == null) && (Node.Raw != null))
                        Data = new ImageData(Node.Raw);

                    if (Data != null)
                    {
                        var Value = HashHelper.HashImageData(Data, Hash.Value);
                        if (Value != null)
                            Log.Write(0, $"{Pad}  {HashHelper.Name(Hash.Value)}={Value}");
                    }
                }

                foreach (var Child in Node.Children)
                    Dump(Child, Indent + 1, Hash);
            }
        }
    }
}
