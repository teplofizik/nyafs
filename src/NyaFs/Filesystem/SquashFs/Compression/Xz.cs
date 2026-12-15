using System;

namespace NyaFs.Filesystem.SquashFs.Compression
{
    internal class Xz : BaseCompressor
    {
        internal Xz()
        {

        }

        internal Xz(byte[] Raw, long Offset) : base(Raw, Offset, 8)
        {

        }

        /// <summary>
        /// Should be > 8KiB, and must be either the sum of a power of two, or the sum of two sequential powers of two (2n or 2n + 2n+1)
        /// u32 dictionary_size (0x00)
        /// </summary>
        internal uint DictionarySize
        {
            get { return ReadUInt32(0); }
            set { WriteUInt32(0, value); }
        }

        /// <summary>
        /// A bitfield describing the additional enabled filters attempted to better compress executable code. Flags:
        ///  0x01: x86
        ///  0x02: powerpc
        ///  0x04: ia64
        ///  0x08: arm
        ///  0x10: armthumb
        ///  0x20: sparc
        /// u32 executable_filters (0x04)
        /// </summary>
        internal ExecutableFilters ExecFilters
        {
            get { return (ExecutableFilters)ReadUInt32(4); }
            set { WriteUInt32(4, Convert.ToUInt32(value)); }
        }

        internal override byte[] Compress(byte[] data)
        {
            // One xz stream per SquashFS block. Keep the LZMA2 dictionary at the
            // block size (rounded up to a power of two) instead of NyaXZ's 1 MiB
            // default, so memory-constrained kernels never allocate more than the
            // block they are decoding.
            int DictionarySize = 4096;
            while (DictionarySize < data.Length)
                DictionarySize <<= 1;

            return NyaXZ.XzCompressor.Compress(data, DictionarySize);
        }

        internal override byte[] Decompress(byte[] data) => NyaXZ.XzDecompressor.Decompress(data);

        [Flags]
        internal enum ExecutableFilters
        {
            x86 = 0x01,
            powerpc = 0x02,
            ia64 = 0x04,
            arm = 0x08,
            armthumb = 0x10,
            sparc = 0x20
        }
    }
}
