using NyaFs.Filesystem.SquashFs.Types;

namespace NyaFs.Filesystem.SquashFs
{
    /// <summary>
    /// Writer for the SquashFS 2.x on-disk format.  2.x has no LZMA variant, so
    /// the image is always gzip-compressed; the 32-bit block list and fragment
    /// layout are shared with the 3.x builder.
    /// </summary>
    public class SquashFs2Builder : SquashFs3Builder
    {
        public SquashFs2Builder(SqCompressionType Compression, uint BlockSize, bool BigEndian)
            : base(Compression, BlockSize, BigEndian, true)
        {
        }
    }
}
