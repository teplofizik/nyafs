using CrcSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using NyaIO.Data;

namespace NyaFs.ImageFormat.Compressors
{
    public static class Lzma
    {
        private static byte[] GetCompressionHeader(int CompressionLevel, long Length)
        {
            // 6D 00 00 80 00 [u64 Length]
            var Header = new byte[13];
            Header.WriteByte(0, 0x6D);
            Header.WriteByte(3, 0x80);
            Header.WriteUInt64(5, (ulong)Length);
            return Header;
        }

        public static byte[] CompressWithHeader(byte[] Data)
        {
            SevenZip.Compression.LZMA.Encoder encoder = new SevenZip.Compression.LZMA.Encoder();

            using (var input = new MemoryStream(Data))
            {
                using (var output = new MemoryStream())
                {
                    byte[] RawSize = new byte[8];
                    RawSize.WriteUInt64(0, (ulong)Data.Length);

                    encoder.WriteCoderProperties(output);
                    output.Write(RawSize, 0, RawSize.Length);

                    encoder.Code(input, output, input.Length, -1, null);
                    return output.ToArray();
                }
            }
        }

        /// <summary>
        /// CVITEK (and some other vendors) prefix the standard LZMA-alone stream with the
        /// ASCII marker "LZMA". The properties/size header follows at offset 4.
        /// </summary>
        public static bool IsVendorPrefixed(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 17))
                return false;

            if ((Data[0] != 0x4C) || (Data[1] != 0x5A) || (Data[2] != 0x4D) || (Data[3] != 0x41))
                return false;

            if (Data[4] > 224)
                return false;

            var Dictionary = Data[5] | (Data[6] << 8) | (Data[7] << 16) | (Data[8] << 24);
            return (Dictionary > 0) && (Dictionary <= 0x40000000);
        }

        public static byte[] Decompress(byte[] Data)
        {
            var Offset = IsVendorPrefixed(Data) ? 4 : 0;

            SevenZip.Compression.LZMA.Decoder decoder = new SevenZip.Compression.LZMA.Decoder();
            decoder.SetDecoderProperties(Data.ReadArray(Offset, 5));

            long outSize = (long)Data.ReadUInt64(Offset + 5);
            long inSize = Data.Length - Offset - 13;

            using (var input = new MemoryStream(Data.ReadArray(Offset + 13, inSize)))
            {
                using (var output = new MemoryStream())
                {
                    decoder.Code(input, output, input.Length, outSize, null);
                    return output.ToArray();
                }
            }
        }
    }
}
