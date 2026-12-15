using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Composite;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Plugins;
using NyaFs.Processor.Scripting.Configs;
using NyaFs.Processor.Scripting.Helper;

namespace NyaFs.Processor.Scripting.Commands
{
    /// <summary>
    /// layout export {image} {schema.yaml} - export the build layout of a loaded image
    /// (slots, kinds, formats, options; immutable raw leaves are referenced by sha256).
    /// layout validate {schema.yaml} - parse the layout and check the format plugin.
    /// </summary>
    public class Layout : ScriptStepGenerator
    {
        public Layout() : base("layout")
        {
            AddConfig(new ScriptArgsConfig(0, new ScriptArgsParam[] {
                new Params.EnumScriptArgsParam("action", new[] { "export" }),
                new Params.StringScriptArgsParam("image"),
                new Params.LocalPathScriptArgsParam()
            }));

            AddConfig(new ScriptArgsConfig(1, new ScriptArgsParam[] {
                new Params.EnumScriptArgsParam("action", new[] { "validate" }),
                new Params.LocalPathScriptArgsParam()
            }));
            AddConfig(new AnyConfig(2));
        }

        public override ScriptStep Get(ScriptArgs Args)
        {
            if (Args.ArgConfig == 0)
                return new LayoutStep("export", Args.RawArgs[1], Args.RawArgs[2]);

            if (Args.ArgConfig == 1)
                return new LayoutStep("validate", Args.RawArgs[1], null);

            var A = Args.RawArgs;
            if (A.Length < 2)
                return new LayoutStep("error", null, null, false, 0, "layout requires an action");

            if (A[0].Equals("validate", StringComparison.OrdinalIgnoreCase))
            {
                if (A.Length != 2)
                    return new LayoutStep("error", null, null, false, 0, "layout validate expects one file");
                return new LayoutStep("validate", A[1], null);
            }

            if (!A[0].Equals("export", StringComparison.OrdinalIgnoreCase))
                return new LayoutStep("error", null, null, false, 0, $"Unknown layout action '{A[0]}'");

            if (A.Length < 3)
                return new LayoutStep("error", null, null, false, 0, "layout export expects <image> <schema.yaml>");

            bool RawExport = false;
            int SectorSize = 0;
            for (int I = 3; I < A.Length; I++)
            {
                if (A[I].Equals("--raw", StringComparison.OrdinalIgnoreCase))
                    RawExport = true;
                else if (A[I].StartsWith("--sector-size=", StringComparison.OrdinalIgnoreCase))
                {
                    var Text = A[I].Substring("--sector-size=".Length);
                    if (!Int32.TryParse(Text, out SectorSize) ||
                        ((SectorSize != 512) && (SectorSize != 1024) && (SectorSize != 2048) && (SectorSize != 4096)))
                        return new LayoutStep("error", null, null, false, 0, $"Invalid sector size '{Text}'");
                }
                else
                    return new LayoutStep("error", null, null, false, 0, $"Unknown layout option '{A[I]}'");
            }

            return new LayoutStep("export", A[1], A[2], RawExport, SectorSize, null);
        }

        public class LayoutStep : ScriptStep
        {
            private readonly string Action;
            private readonly string Input;
            private readonly string Output;
            private readonly bool RawExport;
            private readonly int SectorSize;
            private readonly string ArgError;

            public LayoutStep(string Action, string Input, string Output, bool RawExport = false,
                int SectorSize = 0, string ArgError = null) : base("layout")
            {
                this.Action = Action;
                this.Input = Input;
                this.Output = Output;
                this.RawExport = RawExport;
                this.SectorSize = SectorSize;
                this.ArgError = ArgError;
            }

            public override ScriptStepResult Exec(ImageProcessor Processor)
            {
                if (ArgError != null)
                    return new ScriptStepResult(ScriptStepStatus.Error, ArgError);

                return (Action == "export") ? Export(Processor) : Validate(Processor);
            }

            private ScriptStepResult Export(ImageProcessor Processor)
            {
                var Filename = this.DetectFilePath(Input);
                if (Filename == null)
                    return new ScriptStepResult(ScriptStepStatus.Error, $"{Input} not found!");

                ImageNode Tree;
                using (var Data = ImageData.OpenFile(Filename))
                {
                    if (SectorSize > 0)
                        Data.SectorSizeHint = SectorSize;
                    Tree = new ImageInspector(Processor.Plugins).Inspect(System.IO.Path.GetFileName(Filename), Data, Filename);
                }

                var OutPath = System.IO.Path.GetFullPath(Output);
                var BlobDir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(OutPath) ?? ".",
                    System.IO.Path.GetFileName(OutPath) + ".blobs");
                var FilesDir = OutPath + ".files";
                var Document = FromTree(Tree, BlobDir, FilesDir, Processor.Plugins, RawExport);

                System.IO.File.WriteAllText(OutPath, Document.ToYaml());
                return new ScriptStepResult(ScriptStepStatus.Ok,
                    $"Layout is exported to {Output} ({Document.Children.Count} slot(s)).");
            }

            private ScriptStepResult Validate(ImageProcessor Processor)
            {
                var Filename = this.DetectFilePath(Input);
                if (Filename == null)
                    return new ScriptStepResult(ScriptStepStatus.Error, $"{Input} not found!");

                var Document = PlanDocument.Load(Filename, out var Error);
                if (Document == null)
                    return new ScriptStepResult(ScriptStepStatus.Error, $"Cannot parse layout: {Error}");

                if (String.IsNullOrEmpty(Document.Format))
                    return new ScriptStepResult(ScriptStepStatus.Error, "Layout has no format");

                PlanDocument.SetDocumentSource(Document.Options, Filename);

                var Plugin = Processor.Plugins.ResolveImage(Document.Format);
                if (Plugin == null)
                {
                    var FsPlugin = Processor.Plugins.ResolveFilesystem(Document.Format);
                    if (FsPlugin == null)
                        return new ScriptStepResult(ScriptStepStatus.Error,
                            $"Unknown container or filesystem format '{Document.Format}'");

                    var FsData = FilesystemImageBuilder.Build(Document, Processor.Plugins, out Error);
                    if (FsData == null)
                        return new ScriptStepResult(ScriptStepStatus.Error, $"Invalid layout: {Error}");

                    return new ScriptStepResult(ScriptStepStatus.Ok,
                        $"Layout is valid: {Document.Format}, {FsData.Length} bytes.");
                }

                if (!Plugin.SupportLayout)
                    return new ScriptStepResult(ScriptStepStatus.Error, $"Format '{Plugin.Format}' does not support layout");

                var Root = Plugin.CreatePlan(Document, out Error);
                if (Root == null)
                    return new ScriptStepResult(ScriptStepStatus.Error, $"Invalid layout: {Error}");

                if (!Plugin.ValidateLayout(Root, Processor.Plugins, out Error))
                    return new ScriptStepResult(ScriptStepStatus.Error, $"Invalid layout: {Error}");

                return new ScriptStepResult(ScriptStepStatus.Ok,
                    $"Layout is valid: {Root.Format}, {Root.Children.Count} slot(s).");
            }
        }

        private static PlanDocument FromTree(ImageNode Root, string BlobDir, string FilesDir,
            PluginRegistry Plugins, bool RawExport = false)
        {
            var Doc = new PlanDocument
            {
                Schema = PlanDocument.CurrentSchema,
                Format = Root.Format ?? Root.Container ?? ""
            };

            foreach (var Option in Root.Options)
                Doc.Options[Option.Key] = Option.Value;

            if (TryExportFilesystem(Root, FilesDir, Plugins, "root", out var RootDir, out var RootCompression))
            {
                Doc.Content = new PlanContent { Dir = RootDir, Compression = RootCompression };
                Doc.Size = (Root.Size > 0) ? Root.Size : (long?)null;
                return Doc;
            }

            foreach (var Child in Root.Children)
                Doc.Children.Add(FromNode(Child, BlobDir, FilesDir, Plugins, RawExport));

            return Doc;
        }

        private static PlanElement FromNode(ImageNode Node, string BlobDir, string FilesDir,
            PluginRegistry Plugins, bool RawExport = false)
        {
            var E = new PlanElement
            {
                Name = Node.Name,
                Kind = Node.Kind,
                Format = Node.Format,
                Offset = (Node.Offset >= 0) ? Node.Offset : (long?)null,
                Size = (Node.Size > 0) ? Node.Size : (long?)null
            };

            foreach (var Option in Node.Options)
                E.Options[Option.Key] = Option.Value;

            if (!RawExport && TryExportFilesystem(Node, FilesDir, Plugins, Node.Path, out var ContentDir, out var Compression))
            {
                E.Content = new PlanContent { Dir = ContentDir, Compression = Compression };
            }
            else
            {
                var Raw = Node.Raw;
                if ((Raw == null) && (Node.Source != null) && Node.Source.CanMaterialize)
                {
                    try { Raw = Node.Source.Materialize(); } catch { Raw = null; }
                }

                if (Raw != null)
                {
                    var Sha = Sha256Hex(Raw);
                    System.IO.Directory.CreateDirectory(BlobDir);
                    var BlobPath = System.IO.Path.Combine(BlobDir, Sha);
                    if (!System.IO.File.Exists(BlobPath))
                        System.IO.File.WriteAllBytes(BlobPath, Raw);

                    E.Immutable = true;
                    E.Content = new PlanContent { File = System.IO.Path.GetFullPath(BlobPath) };
                }
            }

            foreach (var Child in Node.Children)
                E.Children.Add(FromNode(Child, BlobDir, FilesDir, Plugins, RawExport));

            return E;
        }

        /// <summary>
        /// Filesystem leaves are exported as an editable directory (plus the
        /// packaging compression) instead of an immutable blob. If extraction is
        /// not possible (special nodes, unknown reader), the caller falls back
        /// to an immutable content.file.
        /// </summary>
        private static bool TryExportFilesystem(ImageNode Node, string FilesDir, PluginRegistry Plugins,
            string RelPath, out string DirPath, out string Compression)
        {
            DirPath = null;
            Compression = null;

            if ((Node == null) || Node.IsContainer || (Node.Raw == null) ||
                (Node.Kind != ImageKind.Filesystem) || String.IsNullOrEmpty(Node.Format))
                return false;

            var Data = Node.Raw;
            if (Node.Compression != NyaFs.ImageFormat.Types.CompressionType.IH_COMP_NONE)
            {
                var Compressor = Plugins?.GetCompressors()
                    .FirstOrDefault(C => C.Compression == Node.Compression);
                if (Compressor == null)
                    return false;

                try { Data = Compressor.Decompress(Data); }
                catch { return false; }

                if (Data == null)
                    return false;
            }

            var Plugin = Plugins?.ResolveFilesystem(Node.Format);
            var Reader = Plugin?.GetFilesystemReader(Data);
            if (Reader == null)
                return false;

            var Fs = new LinuxFilesystem { FilesystemFormat = Node.Format };
            try { Reader.ReadToFs(Fs); }
            catch { return false; }

            var Rel = String.IsNullOrEmpty(RelPath) ? "root" : RelPath.Replace('\\', '/');
            var Target = System.IO.Path.Combine(FilesDir, Rel.Replace('/', System.IO.Path.DirectorySeparatorChar));

            try
            {
                if (System.IO.Directory.Exists(Target))
                    System.IO.Directory.Delete(Target, true);
                System.IO.Directory.CreateDirectory(Target);

                if (!WriteDirectory(Fs.Fs.Root, Target))
                    return false;
            }
            catch
            {
                return false;
            }

            DirPath = System.IO.Path.GetFileName(FilesDir) + "/" + Rel;
            if (Node.Compression != NyaFs.ImageFormat.Types.CompressionType.IH_COMP_NONE)
                Compression = PlanCompression.NameOf(Node.Compression);

            return true;
        }

        private static bool WriteDirectory(Filesystem.Universal.Items.Dir Dir, string Target)
        {
            foreach (var Item in Dir.Items)
            {
                var Name = Item.ShortFilename;
                if (String.IsNullOrEmpty(Name) ||
                    (Name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0))
                    return false;

                var Full = System.IO.Path.Combine(Target, Name);

                if (Item is Filesystem.Universal.Items.Dir SubDir)
                {
                    System.IO.Directory.CreateDirectory(Full);
                    if (!WriteDirectory(SubDir, Full))
                        return false;
                }
                else if (Item is Filesystem.Universal.Items.File File)
                {
                    System.IO.File.WriteAllBytes(Full, File.Content ?? Array.Empty<byte>());
                }
                else if (Item is Filesystem.Universal.Items.SymLink Link)
                {
#if NETSTANDARD2_0
                    return false;
#else
                    System.IO.File.CreateSymbolicLink(Full, Link.Target);
#endif
                }
                else
                {
                    // Device/FIFO/socket nodes cannot be represented on the host
                    // filesystem reliably; keep the immutable blob instead.
                    return false;
                }
            }

            return true;
        }

        private static string Sha256Hex(byte[] Data)
        {
            using (var Sha = SHA256.Create())
            {
                var Hash = Sha.ComputeHash(Data);
                var Sb = new System.Text.StringBuilder(Hash.Length * 2);
                foreach (var B in Hash)
                    Sb.Append(B.ToString("x2"));
                return Sb.ToString();
            }
        }
    }
}
