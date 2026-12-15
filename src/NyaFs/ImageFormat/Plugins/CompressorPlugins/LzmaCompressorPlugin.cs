using NyaFs.ImageFormat.Types;

namespace NyaFs.ImageFormat.Plugins.CompressorPlugins
{
    class LzmaCompressorPlugin : Base.CompressorPlugin
    {
        public LzmaCompressorPlugin() : base("compr.lzma", "lzma", CompressionType.IH_COMP_LZMA, true, true) { }

        public override bool DetectCompressor(ImageData Data)
        {
            if ((Data.Length >= 2) && (Data.ReadUInt16(0) == 0x005d))
                return true;

            if (Data.Length < 17)
                return false;

            if ((Data.ReadByte(0) != 0x4C) || (Data.ReadByte(1) != 0x5A) ||
                (Data.ReadByte(2) != 0x4D) || (Data.ReadByte(3) != 0x41))
                return false;

            if (Data.ReadByte(4) > 224)
                return false;

            var Dictionary = Data.ReadUInt32(5);
            return (Dictionary > 0) && (Dictionary <= 0x40000000);
        }

        public override byte[] Decompress(byte[] Data) => Compressors.Lzma.Decompress(Data);

        public override byte[] Compress(byte[] Data) => Compressors.Lzma.CompressWithHeader(Data);
    }
}
