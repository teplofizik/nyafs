using NyaFs.ImageFormat.Types;

namespace NyaFs.ImageFormat.Plugins.CompressorPlugins
{
    class LzoCompressorPlugin : Base.CompressorPlugin
    {
        // lzop magic: 89 4C 5A 4F 00 0D 0A 1A 0A (compression into lzop container not implemented yet)
        public LzoCompressorPlugin() : base("compr.lzo", "lzo", CompressionType.IH_COMP_LZO, true, true) { }

        public override bool DetectCompressor(ImageData Data)
        {
            if (Data.Length >= 4 && Data.ReadUInt32(0) == 0x4f5a4c89u)
                return true;

            // Vendor-modified lzop magic (e.g. Ingenic LSC camera rootfs_camera.cpio).
            if (Data.Length < 9)
                return false;

            return Data.ReadByte(0) == 0x93 && Data.ReadByte(1) == 0x4A &&
                Data.ReadByte(2) == 0x5A && Data.ReadByte(3) == 0x00 &&
                Data.ReadByte(4) == 0x00 && Data.ReadByte(5) == 0x0D &&
                Data.ReadByte(6) == 0x0A && Data.ReadByte(7) == 0x1A &&
                Data.ReadByte(8) == 0x0A;
        }

        public override byte[] Decompress(byte[] Data) => Compressors.LZO.Decompress(Data);

        public override byte[] Compress(byte[] Data) => Compressors.LZO.Compress(Data);
    }
}
