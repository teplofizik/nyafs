using System;
using System.IO;
using ICSharpCode.SharpZipLib.Zip.Compression.Streams;

namespace NyaFs.Filesystem.CramFs.Compression
{
    internal static class Gzip
    {
        internal static byte[] Compress(byte[] data)
        {
            using (var resultStream = new MemoryStream())
            {
                using (var zipStream = new DeflaterOutputStream(resultStream) { IsStreamOwner = false })
                {
                    zipStream.Write(data, 0, data.Length);
                }
                return resultStream.ToArray();
            }
        }

        internal static byte[] Decompress(byte[] data)
        {
            using (var compressedStream = new MemoryStream(data))
            using (var zipStream = new InflaterInputStream(compressedStream) { IsStreamOwner = false })
            using (var resultStream = new MemoryStream())
            {
                zipStream.CopyTo(resultStream);
                return resultStream.ToArray();
            }
        }

    }
}
