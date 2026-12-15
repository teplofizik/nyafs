using NyaIO.Data;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NyaFs.ImageFormat.Elements.Fs.Reader
{
    public class SquashFsReader : BaseFsReader
    {
        public SquashFsReader(string Filename) : this(File.ReadAllBytes(Filename))
        {

        }

        public SquashFsReader(byte[] Data) : base(Types.FsType.SquashFs, CreateReader(Data)) { }

        private static Filesystem.Universal.IFilesystemReader CreateReader(byte[] Data)
        {
            if ((Data != null) && (Data.Length >= 0x20))
            {
                var BigEndian = Filesystem.SquashFs.SquashFsReader.DetectBigEndian(Data);
                var Major = BigEndian ? Data.ReadUInt16BE(0x1C) : Data.ReadUInt16(0x1C);

                if ((Major == 1) || (Major == 2) || (Major == 3))
                    return new Filesystem.SquashFs.SquashFs3Reader(Data);
            }

            return new Filesystem.SquashFs.SquashFsReader(Data);
        }

        /// <summary>
        /// ��⠥� � 䠩����� ��⥬� �� cpio-䠩��
        /// </summary>
        /// <param name="Dst"></param>
        public override void ReadToFs(LinuxFilesystem Dst)
        {
            base.ReadToFs(Dst);

            if (FsReader is Filesystem.SquashFs.ISquashFsInfo Info)
            {
                Dst.SquashFsBlockSize = Info.BlockSize;
                Dst.SquashFsBigEndian = Info.IsBigEndian;
                Dst.SquashFsVersion = Info.Version;

                var Compression = Info.Compression;
                if (Compression == Filesystem.SquashFs.Types.SqCompressionType.Lzo)
                {
                    Dst.SquashFsCompression = Filesystem.SquashFs.Types.SqCompressionType.Gzip;
                    Log.Warning(0, "LZO compression of loaded squashfs filesystem can not be used on writing. Compression is changed to default gzip compression.");
                }
                else
                    Dst.SquashFsCompression = Compression;
            }
        }
    }
}
