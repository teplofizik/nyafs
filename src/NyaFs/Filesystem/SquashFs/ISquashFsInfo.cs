namespace NyaFs.Filesystem.SquashFs
{
    /// <summary>
    /// Information a SquashFS reader can expose to the filesystem element layer.
    /// </summary>
    public interface ISquashFsInfo
    {
        /// <summary>Uncompressed data block size.</summary>
        uint BlockSize { get; }

        /// <summary>Compression algorithm used by the image.</summary>
        Types.SqCompressionType Compression { get; }

        /// <summary>True when the image stores multi-byte fields in big-endian order.</summary>
        bool IsBigEndian { get; }

        /// <summary>SquashFS major on-disk version (2, 3 or 4).</summary>
        int Version { get; }
    }
}
