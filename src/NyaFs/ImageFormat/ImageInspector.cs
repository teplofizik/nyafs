using System;
using System.Collections.Generic;
using NyaFs.ImageFormat.Types;
using NyaFs.ImageFormat.Plugins;

namespace NyaFs.ImageFormat
{
    /// <summary>
    /// Recursively inspects an image and builds a tree of all discoverable sub-images,
    /// each with a stable <see cref="ImageNode.Path"/>.
    ///
    /// Traversal order matches the loading pipeline: compression (transparent, keeps the path)
    /// then composite containers (adds a path segment per contained element), then leaf
    /// kernel / filesystem / devicetree detection. Elements whose type is declared by the
    /// container keep that declared kind even if content detection fails.
    /// </summary>
    public class ImageInspector
    {
        private readonly PluginRegistry Plugins;
        private const int MaxDepth = 32;

        public ImageInspector(Processor.Scripting.ScriptPlugins Plugins)
            : this((PluginRegistry)Plugins)
        {
        }

        private bool HasEarlyComposite(ImageData Data)
        {
            foreach (var Image in Plugins.GetImages())
            {
                if (!Image.DetectBeforeCompression)
                    continue;
                try { if (Image.DetectImage(Data)) return true; } catch { }
            }
            return false;
        }

        public ImageInspector(PluginRegistry Plugins)
        {
            this.Plugins = Plugins;
        }

        public ImageNode Inspect(string Name, byte[] Raw, string SourceName = null, string ForceFormat = null) =>
            Inspect(Name, new ImageData(Raw, SourceName), SourceName, ForceFormat);

        public ImageNode Inspect(string Name, ImageData Data, string SourceName = null, string ForceFormat = null)
        {
            var Root = new ImageNode { Name = Name, Path = "" };
            Build(Root, Data, Data.Length, ImageKind.Unknown, null, null, 0, ForceFormat);
            return Root;
        }

        /// <summary>
        /// Locate a sub-image by its stable path (as printed by <see cref="Inspect"/>).
        /// Empty path (or ".") means the whole image.
        /// </summary>
        public LocatedImage Locate(byte[] Raw, string SubPath) =>
            Locate(new ImageData(Raw), SubPath);

        public LocatedImage Locate(ImageData Data, string SubPath)
        {
            var Target = (SubPath ?? "").Trim('/');
            if (Target == ".") Target = "";

            return LocateNode(Data, Target, ImageKind.Unknown, null, null);
        }

        private static byte[] Materialize(ImageData Data) =>
            (Data == null) || !Data.CanMaterialize ? null : Data.Materialize();

        private LocatedImage LocateNode(ImageData Data, string Target, ImageKind HintKind, string HintFormat, Types.ImageInfo HintInfo)
        {
            if (Target.Length == 0)
                return new LocatedImage(Data, Materialize(Data), HintKind, HintFormat, CompressionType.IH_COMP_NONE, HintInfo);

            // Compression is transparent: unpack and search inside.
            var Compressor = HasEarlyComposite(Data) ? null : Plugins.DetectCompressor(Data);
            if ((Compressor != null) && Data.CanMaterialize)
            {
                byte[] Unpacked = null;
                try { Unpacked = Compressor.Decompress(Data.ReadArray(0, Data.Length)); } catch { }

                if (Unpacked != null)
                {
                    var Res = LocateNode(new ImageData(Unpacked), Target, HintKind, HintFormat, HintInfo);
                    if (Res != null)
                        return new LocatedImage(Res.Data, Res.Content, Res.Kind, Res.Format,
                            (Res.Compression == CompressionType.IH_COMP_NONE) ? Compressor.Compression : Res.Compression, Res.Info);
                }
            }

            // Composite container: match the first path segment.
            foreach (var Image in Plugins.GetImages())
            {
                bool Detected;
                try { Detected = Image.DetectImage(Data); } catch { Detected = false; }
                if (!Detected)
                    continue;

                var Idx = Target.IndexOf('/');
                var Head = (Idx < 0) ? Target : Target.Substring(0, Idx);
                var Rest = (Idx < 0) ? "" : Target.Substring(Idx + 1);

                if ((Head == "all") || (Head == Image.Format))
                    return LocateNode(Data, Rest, HintKind, HintFormat, HintInfo);

                var Used = new HashSet<string>();
                foreach (var CI in Image.GetImages(Data))
                {
                    if (!Matches(CI, Unique(CI.Name, Used), Head, Image.Format))
                        continue;

                    var Child = SelectChild(Data, CI);
                    if (Child == null)
                        return null;

                    return LocateNode(Child, Rest, CI.Kind, CI.Format, CI.Info);
                }

                return null;
            }

            return null;
        }

        /// <summary>Child range view, falling back to the MBR CHS-derived start when needed.</summary>
        private ImageData SelectChild(ImageData Data, ContainedImage CI)
        {
            var Child = CI.Open();
            if (Child == null)
                return null;

            if ((CI.Kind == ImageKind.Unknown) && (CI.AltOffset >= 0) && !LooksRecognized(Child))
            {
                var Alt = Data.Window(CI.AltOffset, CI.Size);
                if (LooksRecognized(Alt))
                    return Alt;
            }

            return Child;
        }

        private bool LooksRecognized(ImageData Data)
        {
            if (Data == null)
                return false;

            if (Plugins.DetectComposite(Data) != null)
                return true;

            return Plugins.DetectImage(Data).IsKnown;
        }

        private void Build(ImageNode Node, ImageData Data, long Size, ImageKind HintKind, string HintFormat,
            Types.ImageInfo HintInfo, int Depth, string ForceFormat = null)
        {
            Node.Size = Size;
            if (Node.Info == null)
                Node.Info = HintInfo;

            if ((Node.Raw == null) && (Node.Source == null))
            {
                // Keep byte[] payloads for plans without copying: a memory-backed
                // sub-range (child window) is kept as a view, because copying every
                // child at once would double the image size. Readers that need bytes
                // call ImageData.Materialize() only when they actually load it.
                var Backing = Data.RawOrNull;
                var IsWindow = (Backing != null) &&
                    ((Data.Offset != 0) || (Data.Length != Backing.Length));

                if (Data.CanMaterialize && !IsWindow)
                    Node.Raw = Data.Raw;
                else
                    Node.Source = Data;
            }

            if (Depth > MaxDepth)
                return;

            // Compression is packaging: unpack transparently and keep the same path.
            var Compressor = HasEarlyComposite(Data) ? null : Plugins.DetectCompressor(Data);
            if ((Compressor != null) && Data.CanMaterialize)
            {
                byte[] Unpacked = null;
                try { Unpacked = Compressor.Decompress(Data.ReadArray(0, Data.Length)); } catch { }

                if (Unpacked != null)
                {
                    Node.Compression = Compressor.Compression;
                    Build(Node, new ImageData(Unpacked, Data.SourceName), Unpacked.Length, HintKind, HintFormat, HintInfo, Depth);
                    return;
                }
            }

            // Composite container.
            foreach (var Image in Plugins.GetImages())
            {
                bool ShouldLoad;
                try { ShouldLoad = ImagePipeline.ShouldTry(Image, Data, ForceFormat); } catch { ShouldLoad = false; }
                if (!ShouldLoad)
                    continue;

                Node.Kind = ImageKind.Unknown;
                Node.Format = Image.Format;
                Node.Container = Image.Format;
                Node.DropChildren = Image.CanDropChildren(Data);

                foreach (var Option in Image.ReadOptions(Data))
                    Node.Options[Option.Key] = Option.Value;
                Node.Description = Image.ReadDescription(Data);
                Node.DefaultConfiguration = Image.ReadDefaultConfiguration(Data);
                Node.Configurations.AddRange(Image.ReadConfigurations(Data));

                var Used = new HashSet<string>();
                var Contained = Image.GetImages(Data);
                foreach (var CI in Contained)
                {
                    var ChildData = SelectChild(Data, CI);
                    var Child = new ImageNode
                    {
                        Name = Unique(CI.Name, Used),
                        Container = Image.Format,
                        Raw = CI.Content,
                        Info = CI.Info,
                        Description = CI.Description,
                        Offset = CI.Offset,
                        Size = (CI.Size >= 0) ? CI.Size : 0
                    };
                    Child.Path = (Node.Path.Length == 0) ? Child.Name : Node.Path + "/" + Child.Name;
                    foreach (var Option in CI.Options)
                        Child.Options[Option.Key] = Option.Value;
                    Child.Hashes.AddRange(CI.Hashes ?? new ImageHash[0]);

                    var ChildSize = (CI.Size >= 0) ? CI.Size : (ChildData?.Length ?? 0);
                    if (ChildData != null)
                        Build(Child, ChildData, ChildSize, CI.Kind, CI.Format, CI.Info, Depth + 1);
                    else
                    {
                        Child.Kind = CI.Kind;
                        Child.Format = CI.Format;
                        Child.Size = ChildSize;
                    }

                    Node.Children.Add(Child);
                }

                return;
            }

            // Leaf detection: kernel / filesystem.
            var Detected = Plugins.DetectImage(Data);
            if (Detected.IsKnown)
            {
                Node.Kind = Detected.Kind;
                Node.Format = Detected.Format;
                return;
            }

            // Plain devicetree.
            if ((Data.Length >= 4) && (Data.ReadUInt32(0) == 0xedfe0dd0u))
            {
                Node.Kind = ImageKind.Devtree;
                Node.Format = "dtb";
                return;
            }

            // Fall back to the kind declared by the container, if any.
            Node.Kind = HintKind;
            Node.Format = HintFormat;
        }

        private bool Matches(ContainedImage Image, string ActualName, string Head, string Container)
        {
            if (ActualName == Head)
                return true;

            if (Head == Image.Format)
                return true;

            switch (Image.Kind)
            {
                case ImageKind.Kernel:
                    if ((Head == "kernel") || (Head == "zimage") || (Head == "image"))
                        return true;
                    break;
                case ImageKind.Devtree:
                    if ((Head == "devtree") || (Head == "dtb") || (Head == "fdt"))
                        return true;
                    break;
                case ImageKind.Filesystem:
                    if ((Head == "filesystem") || (Head == "fs") || (Head == "ramfs") || (Head == "ramdisk"))
                        return true;
                    break;
            }

            if ((Image.Kind == ImageKind.Unknown) && (Image.Open() != null))
            {
                foreach (var Plugin in Plugins.GetImages())
                {
                    if (Plugin.Format != Head)
                        continue;
                    try
                    {
                        if (Plugin.DetectImage(Image.Open()))
                            return true;
                    }
                    catch { }
                }
            }

            return false;
        }

        private static string Unique(string Name, HashSet<string> Used)
        {
            if (string.IsNullOrEmpty(Name))
                Name = "element";

            var Res = Name;
            int i = 1;
            while (!Used.Add(Res))
                Res = Name + "#" + (i++);

            return Res;
        }
    }
}
