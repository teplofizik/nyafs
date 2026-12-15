using System;
using System.Collections.Generic;
using NyaFs.ImageFormat.Plugins;
using NyaFs.ImageFormat.Plugins.Base;
using NyaFs.ImageFormat.Types;

namespace NyaFs.ImageFormat
{
    /// <summary>
    /// Plugin-driven recursive loading pipeline.
    ///
    /// For a given byte range it: detects compression (and recurses on the unpacked data),
    /// then composite containers, then kernel / filesystem / devicetree plugins.
    /// Anything unrecognized is preserved as <see cref="UnknownImage"/> for round-trip.
    ///
    /// A caller may pass a declared kind/format (from container metadata) as a hint: if content
    /// detection fails, the hint is used to force-load (e.g. a bare kernel image without magic).
    /// </summary>
    public class ImagePipeline
    {
        private readonly PluginRegistry Plugins;
        private readonly BaseImageBlob Blob;

        private bool PlanFsBound;
        private bool PlanKernelBound;
        private bool PlanDtbBound;

        // The blob keeps a single element per kind. Reusing it is only safe when the
        // plan contains exactly one node of that kind; otherwise every node must be
        // re-loaded on its own (e.g. a flash/disk layout with several filesystems).
        private int PlanFsCount;
        private int PlanKernelCount;
        private int PlanDtbCount;

        private const int MaxDepth = 32;

        public ImagePipeline(Processor.Scripting.ScriptPlugins Plugins, BaseImageBlob Blob)
            : this((PluginRegistry)Plugins, Blob)
        {
        }

        public ImagePipeline(PluginRegistry Plugins, BaseImageBlob Blob)
        {
            this.Plugins = Plugins;
            this.Blob = Blob;
        }

        public bool Load(byte[] Raw) =>
            Load(new ImageData(Raw), null);

        public bool Load(byte[] Raw, string SourceName, string ForceFormat = null) =>
            Load(new ImageData(Raw, SourceName), ForceFormat);

        public bool Load(ImageData Data, string ForceFormat = null)
        {
            var Ok = LoadElement(Data, "image", ImageKind.Unknown, null,
                null, 0, ForceFormat);
            if (Ok)
                CapturePlan(Data, ForceFormat);
            return Ok;
        }

        public bool Load(byte[] Raw, ImageKind HintKind, string HintFormat,
            string SourceName = null, bool ForceFormat = false) =>
            Load(new ImageData(Raw, SourceName), HintKind, HintFormat, ForceFormat);

        public bool Load(ImageData Data, ImageKind HintKind, string HintFormat,
            bool ForceFormat = false)
        {
            var Ok = LoadElement(Data, "sub", HintKind, HintFormat,
                null, 0, ForceFormat ? HintFormat : null);
            if (Ok)
                CapturePlan(Data, ForceFormat ? HintFormat : null);
            return Ok;
        }

        public bool Load(byte[] Raw, ImageKind HintKind, string HintFormat, ImageInfo Info) =>
            Load(new ImageData(Raw), HintKind, HintFormat, Info);

        public bool Load(ImageData Data, ImageKind HintKind, string HintFormat, ImageInfo Info)
        {
            var Ok = LoadElement(Data, "sub", HintKind, HintFormat, Info, 0);
            if (Ok)
                CapturePlan(Data, null);
            return Ok;
        }

        public bool LoadInto(byte[] Raw, ImageKind HintKind, string HintFormat, ImageInfo Info) =>
            LoadInto(new ImageData(Raw), HintKind, HintFormat, Info);

        public bool LoadInto(ImageData Data, ImageKind HintKind, string HintFormat, ImageInfo Info) =>
            LoadElement(Data, "plan", HintKind, HintFormat, Info, 0);

        private void CapturePlan(ImageData Data, string ForceFormat)
        {
            try
            {
                var Tree = new ImageInspector(Plugins).Inspect("image", Data, Data.SourceName, ForceFormat);

                // A plan keeps byte[] payloads per node; only build it when the whole
                // image could be materialized (otherwise loading/editing is still fine,
                // but a byte-identical rebuild is not supported).
                if (Tree.Raw == null)
                {
                    Blob.BuildPlan = null;
                    return;
                }

                var Plan = ImageBuildPlan.From(Tree);
                PlanFsBound = false;
                PlanKernelBound = false;
                PlanDtbBound = false;
                PlanFsCount = CountKind(Plan.Root, ImageKind.Filesystem);
                PlanKernelCount = CountKind(Plan.Root, ImageKind.Kernel);
                PlanDtbCount = CountKind(Plan.Root, ImageKind.Devtree);
                LoadPlanObjects(Plan.Root);
                Blob.BuildPlan = Plan;
            }
            catch
            {
                Blob.BuildPlan = null;
            }
        }

        private static int CountKind(ImageBuildNode Node, ImageKind Kind)
        {
            if (Node == null)
                return 0;

            var Result = (Node.Kind == Kind) ? 1 : 0;
            foreach (var Child in Node.Children)
                Result += CountKind(Child, Kind);

            return Result;
        }

        private void LoadPlanObjects(ImageBuildNode Node)
        {
            if (Node == null)
                return;

            foreach (var Child in Node.Children)
                LoadPlanObjects(Child);

            if ((Node.Raw == null) || (Node.Kind == ImageKind.Unknown))
                return;

            // The container's primary filesystem is the same object as the blob FS:
            // default edits (no `use`) then target this plan node, while secondary
            // filesystems are loaded separately and selected with `use`.
            if ((Node.Kind == ImageKind.Filesystem) && (Blob.GetFilesystem(0) != null) &&
                !string.IsNullOrEmpty(Blob.PrimaryFsName) &&
                string.Equals(Node.Name, Blob.PrimaryFsName, StringComparison.Ordinal))
            {
                Node.Fs = Blob.GetFilesystem(0);
                PlanFsBound = true;
                return;
            }

            if ((Node.Kind == ImageKind.Filesystem) && (PlanFsCount == 1) && !PlanFsBound && (Blob.GetFilesystem(0) != null))
            {
                Node.Fs = Blob.GetFilesystem(0);
                PlanFsBound = true;
                return;
            }
            if ((Node.Kind == ImageKind.Kernel) && (PlanKernelCount == 1) && !PlanKernelBound && (Blob.GetKernel(0) != null))
            {
                Node.Kernel = Blob.GetKernel(0);
                PlanKernelBound = true;
                return;
            }
            if ((Node.Kind == ImageKind.Devtree) && (PlanDtbCount == 1) && !PlanDtbBound && (Blob.GetDevTree(0) != null))
            {
                Node.Dtb = Blob.GetDevTree(0);
                PlanDtbBound = true;
                return;
            }

            var Temp = new BaseImageBlob();
            var Pipeline = new ImagePipeline(Plugins, Temp);
            try
            {
                if (!Pipeline.LoadInto(Node.Raw, Node.Kind, Node.Format, Node.Info))
                    return;
            }
            catch
            {
                return;
            }

            Node.Fs = Temp.GetFilesystem(0);
            Node.Kernel = Temp.GetKernel(0);
            Node.Dtb = Temp.GetDevTree(0);


        }

        internal static bool ShouldTry(CompositeImagePlugin Image, ImageData Data, string ForceFormat)
        {
            if (!String.IsNullOrEmpty(ForceFormat))
                return MatchesFormat(Image, ForceFormat);

            if ((Image.DetectCapabilities & DetectionCapabilities.Extension) != 0)
            {
                var Extension = String.IsNullOrEmpty(Data.SourceName)
                    ? null : System.IO.Path.GetExtension(Data.SourceName);
                if (!String.IsNullOrEmpty(Extension))
                {
                    foreach (var Candidate in Image.Extensions)
                        if (String.Equals(Candidate, Extension, StringComparison.OrdinalIgnoreCase))
                            return true;
                }
            }

            return ((Image.DetectCapabilities & DetectionCapabilities.Magic) != 0) &&
                Image.DetectImage(Data);
        }

        internal static bool MatchesFormat(CompositeImagePlugin Image, string Format)
        {
            if (String.Equals(Image.Format, Format, StringComparison.OrdinalIgnoreCase) ||
                String.Equals(Image.Name, Format, StringComparison.OrdinalIgnoreCase))
                return true;

            foreach (var Alias in Image.Aliases)
                if (String.Equals(Alias, Format, StringComparison.OrdinalIgnoreCase))
                    return true;

            return false;
        }

        /// <summary>
        /// Whether the composite plugin actually implements a byte[] reader. The default
        /// <see cref="CompositeImagePlugin"/> methods return null, so materializing the image
        /// (a copy for windowed children) just to get null would waste memory.
        /// </summary>
        private static readonly System.Collections.Generic.Dictionary<(Type Type, string Name), bool> ByteReaderCache =
            new System.Collections.Generic.Dictionary<(Type Type, string Name), bool>();

        private static bool HasByteReader(CompositeImagePlugin Plugin, string Name)
        {
            var T = Plugin.GetType();
            lock (ByteReaderCache)
            {
                var Key = (T, Name);
                if (ByteReaderCache.TryGetValue(Key, out var Cached))
                    return Cached;

                var Method = T.GetMethod(Name, new[] { typeof(byte[]) });
                var Result = (Method != null) && (Method.DeclaringType != typeof(CompositeImagePlugin));
                ByteReaderCache[Key] = Result;
                return Result;
            }
        }

        private bool LooksRecognized(ImageData Data)
        {
            if (Data == null)
                return false;

            if (Plugins.DetectComposite(Data) != null)
                return true;

            return Plugins.DetectImage(Data).IsKnown;
        }

        private bool LoadElement(ImageData Data, string Container, ImageKind HintKind, string HintFormat,
            ImageInfo HintInfo, int Depth, string ForceFormat = null)
        {
            if (Depth > MaxDepth)
                return false;

            if (Data == null)
                return false;

            // 1) Compression: unpack and re-run detection on the payload.
            // A composite plugin may opt out of this step when its first member is a
            // compressed stream but the container also contains trailing data.
            var EarlyComposite = false;
            foreach (var Image in Plugins.GetImages())
            {
                if (!Image.DetectBeforeCompression)
                    continue;
                try
                {
                    if (ShouldTry(Image, Data, ForceFormat) && Image.DetectImage(Data))
                    {
                        EarlyComposite = true;
                        break;
                    }
                }
                catch { }
            }

            var Compressor = EarlyComposite ? null : Plugins.DetectCompressor(Data);
            if ((Compressor != null) && Data.CanMaterialize)
            {
                byte[] Unpacked = null;
                try { Unpacked = Compressor.Decompress(Data.ReadArray(0, Data.Length)); } catch { }

                if (Unpacked != null)
                {
                    Blob.Elements.Add(new LoadedElement(ImageKind.Unknown, Compressor.CompressorName, Compressor.Compression, Container, Compressor.CompressorName));
                    return LoadElement(new ImageData(Unpacked, Data.SourceName), Container + ":" + Compressor.CompressorName, HintKind, HintFormat, HintInfo, Depth + 1);
                }
            }

            // Kernel/DTB readers still take a byte[]; filesystem readers get the range view.
            byte[] Raw = null;
            bool RawTried = false;
            byte[] GetRaw()
            {
                if (RawTried)
                    return Raw;
                RawTried = true;
                if (!Data.CanMaterialize)
                    return null;
                try { Raw = Data.Materialize(); } catch { Raw = null; }
                return Raw;
            }

            // 2) Composite containers.
            foreach (var Image in Plugins.GetImages())
            {
                bool ShouldLoad;
                try { ShouldLoad = ShouldTry(Image, Data, ForceFormat); } catch { ShouldLoad = false; }
                if (!ShouldLoad)
                    continue;

                bool Any = false;

                foreach (var Option in Image.ReadOptions(Data))
                    Blob.SetContainerOption(Image.Format, Option.Key, Option.Value);

                // Re-run the pipeline on elements whose type is not declared in the container.
                foreach (var Contained in Image.GetImages(Data))
                {
                    if (Contained.Primary && (Blob.PrimaryFsName == null))
                        Blob.PrimaryFsName = Contained.Name;

                    if (((Contained.Kind == ImageKind.Unknown) || Contained.External) && (Contained.Open() != null))
                    {
                        Blob.Elements.Add(new LoadedElement(ImageKind.Unknown, Contained.Format, Contained.Compression, Container, Image.Name + "/" + Contained.Name));

                        var Child = Contained.Open();

                        // Some MBR images have a stale LBA field while the CHS start still
                        // points at the real partition; fall back to it when the declared
                        // offset holds nothing recognizable.
                        if ((Contained.Kind == ImageKind.Unknown) && (Contained.AltOffset >= 0) &&
                            !LooksRecognized(Child))
                        {
                            var Alt = Data.Window(Contained.AltOffset, Contained.Size);
                            if (LooksRecognized(Alt))
                                Child = Alt;
                        }

                        if (LoadElement(Child, Container + "/" + Image.Name + "/" + Contained.Name, Contained.Kind, Contained.Format, Contained.Info, Depth + 1))
                            Any = true;
                    }
                }

                var KernelReader = HasByteReader(Image, "GetKernelReader") ? Image.GetKernelReader(GetRaw()) : null;
                if (KernelReader != null)
                {
                    var Dst = GetKernel();
                    try { KernelReader.ReadToKernel(Dst); } catch { }
                    if (Dst.Loaded)
                    {
                        Blob.Elements.Add(new LoadedElement(ImageKind.Kernel, Image.Format, CompressionType.IH_COMP_NONE, Container, Image.Name));
                        Any = true;
                    }
                }

                var FsReader = HasByteReader(Image, "GetFilesystemReader") ? Image.GetFilesystemReader(GetRaw()) : null;
                if (FsReader != null)
                {
                    var Dst = GetFs();
                    try { FsReader.ReadToFs(Dst); } catch { }
                    if (Dst.Loaded)
                    {
                        Blob.Elements.Add(new LoadedElement(ImageKind.Filesystem, Image.Format, CompressionType.IH_COMP_NONE, Container, Image.Name));
                        Any = true;
                    }
                }

                var DtbReader = HasByteReader(Image, "GetDtbReader") ? Image.GetDtbReader(GetRaw()) : null;
                if (DtbReader != null)
                {
                    var Dst = GetDtb();
                    try { DtbReader.ReadToDevTree(Dst); } catch { }
                    if (Dst.Loaded)
                    {
                        Blob.Elements.Add(new LoadedElement(ImageKind.Devtree, Image.Format, CompressionType.IH_COMP_NONE, Container, Image.Name));
                        Any = true;
                    }
                }

                if (!Any && Image.PreserveUnknownChildren && (Image.GetImages(Data).Length > 0))
                    Any = true;

                if (Any)
                    return true;
            }

            // 3) Kernel.
            foreach (var KernelPlugin in Plugins.GetKernels())
            {
                bool Detected;
                try { Detected = KernelPlugin.DetectKernel(Data); } catch { Detected = false; }
                if (!Detected)
                    continue;

                var Reader = KernelPlugin.GetKernelReader(GetRaw());
                if (Reader != null)
                {
                    var Dst = GetKernel();
                    try { Reader.ReadToKernel(Dst); } catch { }
                    Dst.KernelFormat = KernelPlugin.Format;
                    ApplyInfo(Dst.Info, HintInfo);
                    if (Dst.Loaded)
                    {
                        Blob.Elements.Add(new LoadedElement(ImageKind.Kernel, KernelPlugin.Format, Dst.Info.Compression, Container, KernelPlugin.Format));
                        return true;
                    }
                }
            }

            // 4) Filesystem.
            foreach (var FsPlugin in Plugins.GetFilesystems())
            {
                bool Detected;
                try { Detected = FsPlugin.DetectFilesystem(Data); } catch { Detected = false; }
                if (!Detected)
                    continue;

                Elements.Fs.Reader.Reader Reader = null;
                try { Reader = FsPlugin.GetFilesystemReader(Data); } catch { Reader = null; }
                if (Reader != null)
                {
                    var Dst = GetFs();
                    try { Reader.ReadToFs(Dst); } catch { }
                    Dst.FilesystemFormat = FsPlugin.Format;
                    ApplyInfo(Dst.Info, HintInfo);
                    if (Dst.Loaded)
                    {
                        Blob.Elements.Add(new LoadedElement(ImageKind.Filesystem, FsPlugin.Format, Dst.Info.Compression, Container, FsPlugin.Format));
                        return true;
                    }
                }
            }

            // 5) Device tree.
            foreach (var DtbPlugin in Plugins.GetDtbs())
            {
                bool Detected;
                try { Detected = DtbPlugin.DetectDevtree(Data); } catch { Detected = false; }
                if (!Detected)
                    continue;

                var Reader = DtbPlugin.GetDevtreeReader(GetRaw());
                if (Reader != null)
                {
                    var Dst = GetDtb();
                    try { Reader.ReadToDevTree(Dst); } catch { }
                    Dst.DevtreeFormat = DtbPlugin.Format;
                    ApplyInfo(Dst.Info, HintInfo);
                    if (Dst.Loaded)
                    {
                        Blob.Elements.Add(new LoadedElement(ImageKind.Devtree, DtbPlugin.Format, Dst.Info.Compression, Container, DtbPlugin.Format));
                        return true;
                    }
                }
            }

            // 6) Forced load by declared kind (content detection failed but the type is known).
            // The reader is provided by the plugins (no hardcoded format switches here).
            if (HintKind == ImageKind.Kernel)
            {
                var Plugin = ((HintFormat != null) ? Plugins.GetKernelByFormat(HintFormat) : null)
                          ?? Plugins.GetKernelByFormat("raw");

                var Reader = Plugin?.GetKernelReader(GetRaw());
                if (Reader != null)
                {
                    var Dst = GetKernel();
                    try { Reader.ReadToKernel(Dst); } catch { }
                    Dst.KernelFormat = Plugin.Format;
                    ApplyInfo(Dst.Info, HintInfo);
                    if (Dst.Loaded)
                    {
                        Blob.Elements.Add(new LoadedElement(ImageKind.Kernel, Plugin.Format, Dst.Info.Compression, Container, Plugin.Format));
                        return true;
                    }
                }
            }

            if (HintKind == ImageKind.Filesystem)
            {
                var Plugin = (HintFormat != null) ? Plugins.ResolveFilesystem(HintFormat) : null;

                Elements.Fs.Reader.Reader Reader = null;
                try { Reader = Plugin?.GetFilesystemReader(Data); } catch { Reader = null; }
                if (Reader != null)
                {
                    var Dst = GetFs();
                    try { Reader.ReadToFs(Dst); } catch { }
                    Dst.FilesystemFormat = Plugin.Format;
                    ApplyInfo(Dst.Info, HintInfo);
                    if (Dst.Loaded)
                    {
                        Blob.Elements.Add(new LoadedElement(ImageKind.Filesystem, Plugin.Format, Dst.Info.Compression, Container, Plugin.Format));
                        return true;
                    }
                }
            }

            if (HintKind == ImageKind.Devtree)
            {
                var Plugin = ((HintFormat != null) ? Plugins.GetDtbByFormat(HintFormat) : null)
                          ?? Plugins.GetDtbByFormat("dtb");

                var Reader = Plugin?.GetDevtreeReader(GetRaw());
                if (Reader != null)
                {
                    var Dst = GetDtb();
                    try { Reader.ReadToDevTree(Dst); } catch { }
                    Dst.DevtreeFormat = Plugin.Format;
                    ApplyInfo(Dst.Info, HintInfo);
                    if (Dst.Loaded)
                    {
                        Blob.Elements.Add(new LoadedElement(ImageKind.Devtree, Plugin.Format, Dst.Info.Compression, Container, Plugin.Format));
                        return true;
                    }
                }
            }

            // 7) Unknown: preserve for round-trip.
            Blob.Unknown.Add(new UnknownImage(Container, Data.Offset, Data.Length));
            return false;
        }

        private static void ApplyInfo(ImageInfo Dst, ImageInfo Source)
        {
            if (Source == null)
                return;

            Dst.Architecture = Source.Architecture;
            Dst.OperatingSystem = Source.OperatingSystem;
            Dst.Type = Source.Type;
            Dst.Compression = Source.Compression;
            Dst.Name = Source.Name;
            Dst.DataLoadAddress = Source.DataLoadAddress;
            Dst.EntryPointAddress = Source.EntryPointAddress;
        }

        private Elements.Kernel.LinuxKernel GetKernel()
        {
            var Dst = Blob.GetKernel(0);
            if (Dst == null)
            {
                Dst = new Elements.Kernel.LinuxKernel();
                Blob.SetKernel(0, Dst);
            }
            return Dst;
        }

        private Elements.Fs.LinuxFilesystem GetFs()
        {
            var Dst = Blob.GetFilesystem(0);
            if (Dst == null)
            {
                Dst = new Elements.Fs.LinuxFilesystem();
                Blob.SetFilesystem(0, Dst);
            }
            return Dst;
        }

        private Elements.Dtb.DeviceTree GetDtb()
        {
            var Dst = Blob.GetDevTree(0);
            if (Dst == null)
            {
                Dst = new Elements.Dtb.DeviceTree();
                Blob.SetDevTree(0, Dst);
            }
            return Dst;
        }
    }
}
