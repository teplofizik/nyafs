using NyaFs.Filesystem.SquashFs.Types;

namespace NyaFs.Filesystem.SquashFs
{
    /// <summary>
    /// Writer for the original SquashFS 1.x format.  1.x has no fragments, uses
    /// 16-bit block lengths and packs the uid table index into the inode type
    /// (48 uids, 15 gids plus the "gid == uid" sentinel).
    /// </summary>
    public class SquashFs1Builder : SquashFs3Builder
    {
        public SquashFs1Builder(SqCompressionType Compression, uint BlockSize, bool BigEndian)
            : base(Compression, BlockSize, BigEndian, false, true)
        {
        }
    }
}
