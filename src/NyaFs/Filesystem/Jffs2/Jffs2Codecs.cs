using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace NyaFs.Filesystem.Jffs2
{
    /// <summary>
    /// A JFFS2 data decompressor. JFFS2 stores the compression id per inode in the
    /// <c>compr</c> byte; vendors may add private ids on top of the standard 0x00..0x07.
    /// </summary>
    public interface IJffs2Decompressor
    {
        byte Compr { get; }
        string Name { get; }
        byte[] Decompress(byte[] Raw, uint Dsize);
    }

    /// <summary>
    /// Registry of JFFS2 decompressors keyed by the inode <c>compr</c> byte. Standard
    /// codecs (none/copy/zero/rtime/zlib/lzo) are built in; plugins may register vendor
    /// codecs (for example Carlinkit's 0x16 = obfuscated zlib).
    /// </summary>
    public static class Jffs2Codecs
    {
        private static readonly object Sync = new object();
        private static readonly Dictionary<byte, IJffs2Decompressor> Codecs = new Dictionary<byte, IJffs2Decompressor>();

        static Jffs2Codecs()
        {
            Register(new CopyCodec(0x00, "none"));
            Register(new ZeroCodec());
            Register(new RtimeCodec());
            Register(new CopyCodec(0x04, "copy"));
            Register(new ZlibCodec());
            Register(new LzoCodec());
        }

        public static bool Register(IJffs2Decompressor Codec)
        {
            if (Codec == null)
                return false;

            lock (Sync)
                Codecs[Codec.Compr] = Codec;

            return true;
        }

        public static bool TryGet(byte Compr, out IJffs2Decompressor Codec)
        {
            lock (Sync)
                return Codecs.TryGetValue(Compr, out Codec);
        }

        /// <summary>
        /// Try to decode a data node. Returns false when no decompressor is registered for
        /// the id (the caller should report the filesystem as incomplete).
        /// </summary>
        public static bool TryDecompress(byte Compr, byte[] Raw, uint Dsize, out byte[] Data)
        {
            if (!TryGet(Compr, out var Codec))
            {
                Data = null;
                return false;
            }

            try
            {
                Data = Codec.Decompress(Raw, Dsize) ?? Array.Empty<byte>();
            }
            catch
            {
                Data = Array.Empty<byte>();
            }

            return true;
        }

        /// <summary>Standard zlib (JFFS2 0x06): two-byte header + deflate stream + adler32.</summary>
        public static byte[] Zlib(byte[] Raw, uint Dsize)
        {
            if ((Raw == null) || (Raw.Length <= 2))
                return Array.Empty<byte>();

            try
            {
                using (var Input = new MemoryStream(Raw, 2, Raw.Length - 2))
                using (var Deflate = new DeflateStream(Input, CompressionMode.Decompress))
                using (var Output = new MemoryStream())
                {
                    Deflate.CopyTo(Output);
                    return Output.ToArray();
                }
            }
            catch
            {
                return Array.Empty<byte>();
            }
        }

        /// <summary>RTIME (JFFS2 0x02).</summary>
        public static byte[] Rtime(byte[] Raw, uint Dsize)
        {
            var Result = new byte[Dsize];
            var Positions = new ushort[256];
            int OutPos = 0;
            int Pos = 0;

            try
            {
                while (OutPos < Result.Length)
                {
                    byte Value = Raw[Pos++];
                    Result[OutPos++] = Value;
                    int Repeat = Raw[Pos++];
                    int Back = Positions[Value];
                    Positions[Value] = (ushort)OutPos;

                    while (Repeat-- > 0)
                    {
                        Result[OutPos] = Result[Back++];
                        OutPos++;
                        if (OutPos >= Result.Length)
                            break;
                    }
                }
            }
            catch
            {
                return Array.Empty<byte>();
            }

            return Result;
        }

        private sealed class CopyCodec : IJffs2Decompressor
        {
            public CopyCodec(byte Compr, string Name)
            {
                this.Compr = Compr;
                this.Name = Name;
            }

            public byte Compr { get; }
            public string Name { get; }
            public byte[] Decompress(byte[] Raw, uint Dsize) => Raw ?? Array.Empty<byte>();
        }

        private sealed class ZeroCodec : IJffs2Decompressor
        {
            public byte Compr => 0x01;
            public string Name => "zero";
            public byte[] Decompress(byte[] Raw, uint Dsize) => new byte[Dsize];
        }

        private sealed class RtimeCodec : IJffs2Decompressor
        {
            public byte Compr => 0x02;
            public string Name => "rtime";
            public byte[] Decompress(byte[] Raw, uint Dsize) => Jffs2Codecs.Rtime(Raw, Dsize);
        }

        private sealed class ZlibCodec : IJffs2Decompressor
        {
            public byte Compr => 0x06;
            public string Name => "zlib";
            public byte[] Decompress(byte[] Raw, uint Dsize) => Jffs2Codecs.Zlib(Raw, Dsize);
        }

        private sealed class LzoCodec : IJffs2Decompressor
        {
            public byte Compr => 0x07;
            public string Name => "lzo";

            public byte[] Decompress(byte[] Raw, uint Dsize)
            {
                try { return NyaLZO.LZO1xDecompressor.Decompress(Raw); }
                catch { return Array.Empty<byte>(); }
            }
        }
    }
}
