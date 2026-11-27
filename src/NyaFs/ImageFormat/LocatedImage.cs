using NyaFs.ImageFormat.Types;

namespace NyaFs.ImageFormat
{
    /// <summary>
    /// A sub-image located by <see cref="ImageInspector.Locate"/>: its content plus the
    /// kind/format declared by the container (used to force-load when content detection fails).
    /// </summary>
    public class LocatedImage
    {
        /// <summary>Materialized payload (null for images too large for a byte[]).</summary>
        public readonly byte[] Content;

        /// <summary>Range view of the payload (always set).</summary>
        public readonly ImageData Data;

        public readonly ImageKind Kind;
        public readonly string Format;
        public readonly CompressionType Compression;
        public readonly ImageInfo Info;

        public long Length => (Data != null) ? Data.Length : (Content?.Length ?? 0);

        public LocatedImage(byte[] Content, ImageKind Kind, string Format, CompressionType Compression, ImageInfo Info = null)
            : this(new ImageData(Content), Content, Kind, Format, Compression, Info)
        {
        }

        public LocatedImage(ImageData Data, byte[] Content, ImageKind Kind, string Format, CompressionType Compression, ImageInfo Info = null)
        {
            this.Data = Data;
            this.Content = Content;
            this.Kind = Kind;
            this.Format = Format;
            this.Compression = Compression;
            this.Info = Info;
        }
    }
}
