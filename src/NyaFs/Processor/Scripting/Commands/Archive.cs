using NyaFs.Archives;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Types;
using NyaFs.Processor.Scripting.Helper;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace NyaFs.Processor.Scripting.Commands
{
    /// <summary>
    /// Work with ordinary archives (zip/tar/...): list entries, load selected files
    /// through the normal image pipeline, or extract an entry byte-for-byte.
    /// </summary>
    public class Archive : ScriptStepGenerator
    {
        public Archive() : base("archive")
        {
            AddConfig(new ScriptArgsConfig(0, new ScriptArgsParam[]
            {
                new Params.EnumScriptArgsParam("action", new[] { "list" }),
                new Params.LocalPathScriptArgsParam()
            }));
            AddConfig(new ScriptArgsConfig(1, new ScriptArgsParam[]
            {
                new Params.EnumScriptArgsParam("action", new[] { "load" }),
                new Params.LocalPathScriptArgsParam(),
                new Params.StringScriptArgsParam("entry")
            }));
            AddConfig(new ScriptArgsConfig(2, new ScriptArgsParam[]
            {
                new Params.EnumScriptArgsParam("action", new[] { "load" }),
                new Params.LocalPathScriptArgsParam(),
                new Params.StringScriptArgsParam("entry"),
                new Params.StringScriptArgsParam("type")
            }));
            AddConfig(new ScriptArgsConfig(3, new ScriptArgsParam[]
            {
                new Params.EnumScriptArgsParam("action", new[] { "load" }),
                new Params.LocalPathScriptArgsParam(),
                new Params.StringScriptArgsParam("entry"),
                new Params.StringScriptArgsParam("type"),
                new Params.StringScriptArgsParam("format")
            }));
            AddConfig(new ScriptArgsConfig(4, new ScriptArgsParam[]
            {
                new Params.EnumScriptArgsParam("action", new[] { "extract" }),
                new Params.LocalPathScriptArgsParam(),
                new Params.StringScriptArgsParam("entry"),
                new Params.LocalPathScriptArgsParam()
            }));
            AddConfig(new ScriptArgsConfig(5, new ScriptArgsParam[]
            {
                new Params.EnumScriptArgsParam("action", new[] { "loadall" }),
                new Params.LocalPathScriptArgsParam()
            }));
            AddConfig(new ScriptArgsConfig(6, new ScriptArgsParam[]
            {
                new Params.EnumScriptArgsParam("action", new[] { "loadall" }),
                new Params.LocalPathScriptArgsParam(),
                new Params.StringScriptArgsParam("filter")
            }));
        }

        public override ScriptStep Get(ScriptArgs Args)
        {
            var A = Args.RawArgs;
            switch (Args.ArgConfig)
            {
                case 0: return new ArchiveStep("list", A[1], null, null, null, null, null);
                case 1: return new ArchiveStep("load", A[1], A[2], null, null, null, null);
                case 2: return new ArchiveStep("load", A[1], A[2], A[3], null, null, null);
                case 3: return new ArchiveStep("load", A[1], A[2], A[3], A[4], null, null);
                case 4: return new ArchiveStep("extract", A[1], A[2], null, null, A[3], null);
                case 5: return new ArchiveStep("loadall", A[1], null, null, null, null, null);
                default: return new ArchiveStep("loadall", A[1], null, null, null, null, A[2]);
            }
        }

        public class ArchiveStep : ScriptStep
        {
            private const long MaxListDetectBytes = 256L * 1024 * 1024;
            private const long MaxLoadBytes = 1024L * 1024 * 1024;

            private readonly string Action;
            private readonly string ArchivePath;
            private readonly string Entry;
            private readonly string Type;
            private readonly string Format;
            private readonly string OutputPath;
            private readonly string Filter;

            public ArchiveStep(string Action, string ArchivePath, string Entry, string Type, string Format,
                string OutputPath, string Filter) : base("archive")
            {
                this.Action = Action.ToLowerInvariant();
                this.ArchivePath = ArchivePath;
                this.Entry = Entry;
                this.Type = Type;
                this.Format = Format;
                this.OutputPath = OutputPath;
                this.Filter = Filter;
            }

            public override ScriptStepResult Exec(ImageProcessor Processor)
            {
                var Filename = this.DetectFilePath(ArchivePath);
                if (Filename == null)
                    return new ScriptStepResult(ScriptStepStatus.Error, $"{ArchivePath} not found!");

                byte[] Data;
                try
                {
                    Data = File.ReadAllBytes(Filename);
                }
                catch (Exception E)
                {
                    return new ScriptStepResult(ScriptStepStatus.Error, "Cannot read archive: " + E.Message);
                }

                var DataView = new ImageData(Data, Filename);
                // Content detection must win over the file extension so specialized
                // archive plugins (higher priority) can claim e.g. a vendor ZIP.
                var Plugin = Processor.Plugins.DetectArchive(DataView)
                    ?? Processor.Plugins.ResolveArchiveByExtension(Filename);

                if (Plugin == null)
                {
                    var Supported = String.Join(", ", Processor.Plugins.GetArchives().Select(A => A.Format).OrderBy(F => F));
                    return new ScriptStepResult(ScriptStepStatus.Error,
                        "Cannot detect archive format! Supported: " + Supported);
                }

                string Error;
                using (var Archive = Plugin.Open(Data, out Error))
                {
                    if (Archive == null)
                        return new ScriptStepResult(ScriptStepStatus.Error,
                            String.IsNullOrEmpty(Error) ? "Cannot open archive!" : Error);

                    switch (Action)
                    {
                        case "list":
                            return List(Processor, Plugin, Archive);
                        case "load":
                            return Load(Processor, Archive);
                        case "extract":
                            return Extract(Archive);
                        case "loadall":
                            return LoadAll(Processor, Archive);
                        default:
                            return new ScriptStepResult(ScriptStepStatus.Error, "Unknown archive action: " + Action);
                    }
                }
            }

            private ScriptStepResult List(ImageProcessor Processor, ArchivePlugin Plugin, IArchive Archive)
            {
                var Entries = Archive.Entries.ToArray();
                Log.Write(0, $"{Plugin.Format} archive: {Entries.Length} entries");

                var Index = 0;
                foreach (var Item in Entries)
                {
                    var Prefix = $"[{Index++}] {Item.Name}";
                    if (Item.IsDirectory)
                    {
                        Log.Write(0, $"  {Prefix}/");
                        continue;
                    }

                    var Details = "";
                    if ((Item.Size >= 0) && (Item.Size <= MaxListDetectBytes))
                    {
                        var Content = Item.ReadContent();
                        if (Content != null)
                        {
                            try
                            {
                                var Node = new ImageInspector(Processor.Plugins)
                                    .Inspect(Item.Name, Content, Item.Name);
                                Details = "  " + Describe(Node);
                            }
                            catch
                            {
                            }
                        }
                    }
                    else if (Item.Size > MaxListDetectBytes)
                    {
                        Details = "  (large, not detected)";
                    }

                    Log.Write(0, $"  {Prefix}  {Item.Size}{Details}");
                }

                return new ScriptStepResult(ScriptStepStatus.Ok, "Archive listed.");
            }

            private ScriptStepResult Load(ImageProcessor Processor, IArchive Archive)
            {
                string Error;
                var Item = FindEntry(Archive, Entry, out Error);
                if (Item == null)
                    return new ScriptStepResult(ScriptStepStatus.Error, Error);

                if (Item.Size > MaxLoadBytes)
                    return new ScriptStepResult(ScriptStepStatus.Error, $"Entry is too large: {Item.Size} bytes");

                var Content = Item.ReadContent();
                if (Content == null)
                    return new ScriptStepResult(ScriptStepStatus.Error, "Cannot read archive entry: " + Item.Name);

                ImageKind Kind;
                string Hint;
                if (!TryGetKind(Type, out Kind, out Hint))
                    return new ScriptStepResult(ScriptStepStatus.Error, "Unknown image type: " + Type);
                if (!String.IsNullOrEmpty(Format))
                    Hint = Format;

                var Pipeline = new ImagePipeline(Processor.Plugins, Processor.GetBlob());
                bool Loaded;
                if ((Kind == ImageKind.Unknown) && String.IsNullOrEmpty(Hint))
                    Loaded = Pipeline.Load(Content, Item.Name);
                else
                    Loaded = Pipeline.Load(Content, Kind, Hint, Item.Name, !String.IsNullOrEmpty(Hint));

                if (!Loaded)
                    return new ScriptStepResult(ScriptStepStatus.Error, "Cannot detect or load image from " + Item.Name);

                return new ScriptStepResult(ScriptStepStatus.Ok, "Loaded " + Item.Name);
            }

            private ScriptStepResult Extract(IArchive Archive)
            {
                string Error;
                var Item = FindEntry(Archive, Entry, out Error);
                if (Item == null)
                    return new ScriptStepResult(ScriptStepStatus.Error, Error);

                var Content = Item.ReadContent();
                if (Content == null)
                    return new ScriptStepResult(ScriptStepStatus.Error, "Cannot read archive entry: " + Item.Name);

                try
                {
                    var OutPath = this.DetectFilePath(OutputPath) ?? OutputPath;
                    File.WriteAllBytes(OutPath, Content);
                    return new ScriptStepResult(ScriptStepStatus.Ok,
                        $"Extracted {Item.Name} ({Content.Length} bytes) to {OutPath}");
                }
                catch (Exception E)
                {
                    return new ScriptStepResult(ScriptStepStatus.Error, "Cannot write output: " + E.Message);
                }
            }

            private ScriptStepResult LoadAll(ImageProcessor Processor, IArchive Archive)
            {
                var LoadedFs = Processor.GetFs() != null;
                var LoadedKernel = Processor.GetKernel() != null;
                var LoadedDtb = Processor.GetDevTree() != null;
                var Count = 0;

                foreach (var Item in Archive.Entries)
                {
                    if (Item.IsDirectory || (Item.Reader == null))
                        continue;
                    if (!MatchesFilter(Item.Name, Filter))
                        continue;
                    if (Item.Size > MaxListDetectBytes)
                        continue;

                    var Content = Item.ReadContent();
                    if (Content == null)
                        continue;

                    ImageNode Tree;
                    try
                    {
                        Tree = new ImageInspector(Processor.Plugins).Inspect(Item.Name, Content, Item.Name);
                    }
                    catch
                    {
                        continue;
                    }

                    if (!HasKind(Tree, ImageKind.Filesystem) && !HasKind(Tree, ImageKind.Kernel) &&
                        !HasKind(Tree, ImageKind.Devtree))
                        continue;

                    if ((HasKind(Tree, ImageKind.Filesystem) && LoadedFs) ||
                        (HasKind(Tree, ImageKind.Kernel) && LoadedKernel) ||
                        (HasKind(Tree, ImageKind.Devtree) && LoadedDtb))
                    {
                        Log.Warning(0, $"Skipping {Item.Name}: this kind is already loaded (use `archive load` to select one)");
                        continue;
                    }

                    var Pipeline = new ImagePipeline(Processor.Plugins, Processor.GetBlob());
                    if (Pipeline.Load(Content, Item.Name))
                    {
                        Count++;
                        LoadedFs = Processor.GetFs() != null;
                        LoadedKernel = Processor.GetKernel() != null;
                        LoadedDtb = Processor.GetDevTree() != null;
                        Log.Write(0, "Loaded " + Item.Name);
                    }
                }

                return new ScriptStepResult(ScriptStepStatus.Ok, $"Loaded {Count} image(s) from archive.");
            }

            private static bool HasKind(ImageNode Node, ImageKind Kind)
            {
                if (Node == null)
                    return false;
                if (Node.Kind == Kind)
                    return true;

                foreach (var Child in Node.Children)
                    if (HasKind(Child, Kind))
                        return true;

                return false;
            }

            private static string Describe(ImageNode Node)
            {
                if (Node == null)
                    return "unknown";

                var Result = $"{Node.Kind}/{Node.Format ?? "?"}";
                if (Node.Compression != CompressionType.IH_COMP_NONE)
                    Result += $" comp={Node.Compression}";

                var Children = Node.Children
                    .Where(C => (C.Kind != ImageKind.Unknown) || !String.IsNullOrEmpty(C.Format))
                    .Select(C => $"{C.Kind}/{C.Format ?? "?"}")
                    .Distinct()
                    .ToArray();

                if (Children.Length > 0)
                    Result += " -> " + String.Join(", ", Children);

                return Result;
            }

            private static ArchiveEntry FindEntry(IArchive Archive, string Query, out string Error)
            {
                Error = null;
                var Items = Archive.Entries.Where(E => !E.IsDirectory).ToArray();

                if (String.IsNullOrEmpty(Query))
                {
                    Error = "Entry name is empty";
                    return null;
                }

                if (Query.StartsWith("#", StringComparison.Ordinal))
                {
                    int Index;
                    if (!Int32.TryParse(Query.Substring(1), out Index) || (Index < 0) || (Index >= Items.Length))
                    {
                        Error = "Entry index is out of range: " + Query;
                        return null;
                    }
                    return Items[Index];
                }

                var Exact = Items.FirstOrDefault(E =>
                    String.Equals(Normalize(E.Name), Normalize(Query), StringComparison.OrdinalIgnoreCase));
                if (Exact != null)
                    return Exact;

                if (Query.IndexOf('*') >= 0 || Query.IndexOf('?') >= 0)
                {
                    var Pattern = "^" + Regex.Escape(Normalize(Query)).Replace("\\*", ".*").Replace("\\?", ".") + "$";
                    var Matches = Items.Where(E => Regex.IsMatch(Normalize(E.Name), Pattern,
                        RegexOptions.IgnoreCase)).ToArray();
                    if (Matches.Length == 1)
                        return Matches[0];
                    if (Matches.Length > 1)
                    {
                        Error = "Entry pattern matches several files: " + String.Join(", ", Matches.Select(E => E.Name));
                        return null;
                    }
                }

                Error = "Entry not found: " + Query;
                return null;
            }

            private static bool MatchesFilter(string Name, string Filter)
            {
                if (String.IsNullOrEmpty(Filter) || (Filter == "*"))
                    return true;

                var Pattern = "^" + Regex.Escape(Normalize(Filter))
                    .Replace("\\*", ".*").Replace("\\?", ".") + "$";
                return Regex.IsMatch(Normalize(Name), Pattern, RegexOptions.IgnoreCase);
            }

            private static string Normalize(string Name) =>
                (Name ?? "").Replace('\\', '/').TrimStart('/');

            private static bool TryGetKind(string Type, out ImageKind Kind, out string Hint)
            {
                Kind = ImageKind.Unknown;
                Hint = null;

                if (String.IsNullOrEmpty(Type) ||
                    String.Equals(Type, "auto", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(Type, "detect", StringComparison.OrdinalIgnoreCase))
                    return true;

                switch (Type.ToLowerInvariant())
                {
                    case "kernel": Kind = ImageKind.Kernel; return true;
                    case "ramfs":
                    case "fs":
                    case "filesystem": Kind = ImageKind.Filesystem; return true;
                    case "devtree":
                    case "dtb": Kind = ImageKind.Devtree; return true;
                    case "all": Kind = ImageKind.Unknown; return true;
                    default: return false;
                }
            }
        }
    }
}


