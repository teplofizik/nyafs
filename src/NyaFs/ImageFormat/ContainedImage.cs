using System.Collections.Generic;
using NyaFs.ImageFormat.Types;

namespace NyaFs.ImageFormat
{
    /// <summary>
    /// An element found inside a composite container.
    /// <see cref="Kind"/>/<see cref="Format"/>/<see cref="Compression"/> are the *declared*
    /// type from the container metadata (may be <see cref="ImageKind.Unknown"/> when the
    /// container does not state the type). <see cref="Content"/> is the raw payload so the
    /// loader can either force-load it by declared type or re-run detection on it.
    /// </summary>
    public class ContainedImage
    {
        public readonly string Name;
        public readonly ImageKind Kind;
        public readonly string Format;
        public readonly CompressionType Compression;
        public readonly long Offset;
        public readonly long Size;
        public readonly byte[] Content;

        /// <summary>Range view of the payload (used instead of <see cref="Content"/> for large images).</summary>
        public readonly ImageData ContentData;

        /// <summary>Alternative payload start (bytes) to try when <see cref="Offset"/> does not
        /// point at a recognizable image, e.g. an MBR partition whose CHS and LBA fields disagree.</summary>
        public readonly long AltOffset;

        public readonly ImageInfo Info;
        public readonly string Description;
        public readonly ImageHash[] Hashes;
        public readonly bool External;

        /// <summary>Primary element of its kind (e.g. the main filesystem) for default editing.</summary>
        public readonly bool Primary;

        /// <summary>Element metadata options (for example partition type/table fields).</summary>
        public readonly Dictionary<string, string> Options;

        public ContainedImage(string Name, ImageKind Kind, string Format, long Offset, long Size, byte[] Content, CompressionType Compression = CompressionType.IH_COMP_NONE, ImageInfo Info = null, string Description = null, ImageHash[] Hashes = null, bool External = false, bool Primary = false, ImageData ContentData = null, long AltOffset = -1, Dictionary<string, string> Options = null)
        {
            this.Name = Name;
            this.Kind = Kind;
            this.Format = Format;
            this.Offset = Offset;
            this.Size = Size;
            this.Content = Content;
            this.ContentData = ContentData;
            this.AltOffset = AltOffset;
            this.Compression = Compression;
            this.Info = Info;
            this.Description = Description;
            this.Hashes = Hashes;
            this.External = External;
            this.Primary = Primary;
            this.Options = Options ?? new Dictionary<string, string>();
        }

        /// <summary>Range view of the payload, materializing a legacy byte[] payload if needed.</summary>
        public ImageData Open() => ContentData ?? ((Content != null) ? new ImageData(Content, Name) : null);

        public override string ToString() => $"{Name}: {Kind}/{Format ?? "?"} ({Size} bytes)";
    }
}
