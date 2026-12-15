using NyaFs.ImageFormat;
using NyaFs.Processor.Scripting.Configs;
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
            AddConfig(new AnyConfig(1));
        }

        public override ScriptStep Get(ScriptArgs Args)
        {
            string Path = null;
            HashKind? Hash = null;
            var Analyze = false;
            var Entropy = false;
            var Strings = false;
            var Magic = false;
            int SectorSize = 0;
            string Error = null;

            foreach (var Arg in Args.RawArgs)
            {
                if (Arg.StartsWith("--sector-size="))
                {
                    if (!Int32.TryParse(Arg.Substring("--sector-size=".Length), out SectorSize) || SectorSize <= 0)
                        Error = $"Invalid sector size: {Arg.Substring("--sector-size=".Length)}";
                }
                else if (Arg == "--hash")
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
                else if (Arg == "--analyze")
                    Analyze = Entropy = Strings = Magic = true;
                else if (Arg == "--entropy")
                    Entropy = true;
                else if (Arg == "--strings")
                    Strings = true;
                else if (Arg == "--magic")
                    Magic = true;
                else if (Path == null)
                    Path = Arg;
            }

            return new InspectScriptStep(Path, Hash, Error, Analyze, Entropy, Strings, Magic, SectorSize);
        }

        public class InspectScriptStep : ScriptStep
        {
            private string Path;
            private HashKind? Hash;
            private string Error;
            private bool Analyze;
            private bool Entropy;
            private bool Strings;
            private bool Magic;
            private int SectorSize;

            public InspectScriptStep(string Path, HashKind? Hash = null, string Error = null,
                bool Analyze = false, bool Entropy = false, bool Strings = false, bool Magic = false,
                int SectorSize = 0) : base("inspect")
            {
                this.Path = Path;
                this.Hash = Hash;
                this.Error = Error;
                this.Analyze = Analyze;
                this.Entropy = Entropy;
                this.Strings = Strings;
                this.Magic = Magic;
                this.SectorSize = SectorSize;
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
                if (SectorSize > 0)
                    Data.SectorSizeHint = SectorSize;
                var Inspector = new ImageInspector(Processor.Plugins);
                var Root = Inspector.Inspect(System.IO.Path.GetFileName(Filename), Data, Filename);

                Dump(Root, 0, Hash, Analyze, Entropy, Strings, Magic);

                Data.Dispose();

                return new ScriptStepResult(ScriptStepStatus.Ok, "Image inspected.");
            }

            private void Dump(ImageNode Node, int Indent, HashKind? Hash,
                bool Analyze, bool Entropy, bool Strings, bool Magic)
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

                var Data = Node.Source;
                if ((Data == null) && (Node.Raw != null))
                    Data = new ImageData(Node.Raw);

                if (Hash.HasValue && (Data != null))
                {
                    var Value = HashHelper.HashImageData(Data, Hash.Value);
                    if (Value != null)
                        Log.Write(0, $"{Pad}  {HashHelper.Name(Hash.Value)}={Value}");
                }

                if ((Analyze || Entropy || Strings || Magic) && (Data != null))
                {
                    var Stats = BlobAnalyzer.Analyze(Data);
                    if (Stats != null)
                    {
                        if (Analyze || Entropy)
                            Log.Write(0, $"{Pad}  entropy={Stats.Entropy:0.000} (sample {Stats.Sampled} bytes)");
                        if (Analyze || Strings)
                            Log.Write(0, $"{Pad}  strings={Stats.Strings}, printable={Stats.Printable:P1}");
                        if (Analyze || Magic)
                            Log.Write(0, $"{Pad}  magic={Stats.Magic}");
                    }
                }

                foreach (var Child in Node.Children)
                    Dump(Child, Indent + 1, Hash, Analyze, Entropy, Strings, Magic);
            }
        }
    }
}
