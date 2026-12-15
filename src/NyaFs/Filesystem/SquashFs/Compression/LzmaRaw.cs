using System;
using System.IO;
using SevenZip.Compression.LZMA;

namespace NyaFs.Filesystem.SquashFs.Compression
{
    /// <summary>
    /// Raw LZMA blocks without the 13-byte LZMA-alone header.  Some vendor 3.x
    /// images (for example Netgear WNDR3700) store only the range-coded stream and
    /// use the fixed properties lc=3, lp=0, pb=2 with the block size as dictionary.
    /// </summary>
    internal class LzmaRaw : BaseCompressor
    {
        private readonly byte[] Properties;

        internal LzmaRaw(uint DictionarySize)
        {
            var Dictionary = Math.Max(DictionarySize, 4096u);
            Properties = new byte[5];
            Properties[0] = 0x5D; // lc=3, lp=0, pb=2
            Properties[1] = (byte)(Dictionary & 0xFF);
            Properties[2] = (byte)((Dictionary >> 8) & 0xFF);
            Properties[3] = (byte)((Dictionary >> 16) & 0xFF);
            Properties[4] = (byte)((Dictionary >> 24) & 0xFF);
        }

        internal override byte[] Compress(byte[] Data) => throw new NotSupportedException("Raw LZMA output is not supported.");

        internal override byte[] Decompress(byte[] Data) => Decompress(Data, 0x2000);

        /// <summary>
        /// Decode a raw LZMA stream.  <paramref name="ExpectedSize"/> is only used as
        /// the output limit; shorter streams (the last metadata block) are returned
        /// as-is.
        /// </summary>
        internal byte[] Decompress(byte[] Data, int ExpectedSize) => Decompress(Data, ExpectedSize, 0);

        /// <summary>
        /// Decode a raw LZMA stream.  <paramref name="ExpectedSize"/> is only used as
        /// the output limit; shorter streams (the last metadata block) are returned
        /// as-is.  <paramref name="Skip"/> skips a vendor prefix before the stream.
        /// </summary>
        internal byte[] Decompress(byte[] Data, int ExpectedSize, int Skip)
        {
            var Decoder = new Decoder();
            Decoder.SetDecoderProperties(Properties);

            using var Input = new MemoryStream(Data, Skip, Data.Length - Skip, false);
            using var Output = new MemoryStream();

            Decoder.Code(Input, Output, Data.Length - Skip, Math.Max(ExpectedSize, 0x1000), null);
            return Output.ToArray();
        }
    }
}
