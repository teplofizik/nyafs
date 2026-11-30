using System;
using System.Collections.Generic;
using System.Text;
using NyaIO.Data;
using NyaFs.Filesystem.SquashFs;

namespace NyaFs.ImageFormat.Elements.Fs.Writer
{
    public class Writer
    {
        public virtual void WriteFs(LinuxFilesystem Fs)
        {

        }

        public virtual bool HasRawStreamData => RawStream != null;

        public virtual bool SupportsStreaming => false;

        /// <summary>Write the filesystem directly to a stream when the writer supports it.</summary>
        public virtual bool WriteFsTo(System.IO.Stream Output, LinuxFilesystem Fs)
        {
            WriteFs(Fs);
            if (!HasRawStreamData)
                return false;

            Output.Write(RawStream, 0, RawStream.Length);
            return true;
        }

        public virtual byte[] RawStream => null;

        protected static uint ConvertToUnixTimestamp(DateTime timestamp)
        {
            return Convert.ToUInt32(((DateTimeOffset)timestamp).ToUnixTimeSeconds());
        }

        public virtual bool CheckFilesystem(LinuxFilesystem Fs) => (Fs != null);

        internal static bool IsFilesystemSupported(Types.FsType Type)
        {
            switch (Type)
            {
                case Types.FsType.Cpio: 
                case Types.FsType.Ext2:
                case Types.FsType.SquashFs:
                case Types.FsType.CramFs:
                case Types.FsType.RomFs:
                case Types.FsType.Tar:
                    return true;
                default:
                    return false;
            }
        }

        internal static uint DetectFixDiskSize(LinuxFilesystem Fs, uint BlockSize) =>Convert.ToUInt32(Fs.GetContentSize() * 1.5).GetAligned(BlockSize);

        internal static Writer GetRawFilesystemWriter(LinuxFilesystem Fs)
        {
            switch(Fs.FilesystemType)
            {
                case Types.FsType.Cpio: return new CpioFsWriter();
                case Types.FsType.Ext2: return new Ext2FsWriter(DetectFixDiskSize(Fs, 0x800000));
                case Types.FsType.SquashFs:
                    if (Fs.SquashFsVersion == 1)
                        return new BaseFsWriter(new SquashFs1Builder(Fs.SquashFsCompression, Fs.SquashFsBlockSize, Fs.SquashFsBigEndian));
                    if (Fs.SquashFsVersion == 2)
                        return new BaseFsWriter(new SquashFs2Builder(Fs.SquashFsCompression, Fs.SquashFsBlockSize, Fs.SquashFsBigEndian));
                    if (Fs.SquashFsVersion == 3)
                        return new BaseFsWriter(new SquashFs3Builder(Fs.SquashFsCompression, Fs.SquashFsBlockSize, Fs.SquashFsBigEndian));
                    return new SquashFsWriter(Fs.SquashFsCompression, Fs.SquashFsBlockSize, Fs.SquashFsBigEndian);
                case Types.FsType.CramFs: return new CramFsWriter(Fs.CramFsBigEndian, Fs.CramFsWideInodes);
                case Types.FsType.RomFs: return new RomFsWriter();
                case Types.FsType.Tar: return new BaseFsWriter(new NyaFs.Filesystem.Tar.TarFsBuilder());
                case Types.FsType.Iso9660: return new BaseFsWriter(new NyaFs.Filesystem.Iso9660.Iso9660Builder());
                case Types.FsType.ExFat: return new ExFatWriter(ExFatWriter.GetSize(Fs));
                case Types.FsType.EroFs: return new EroFsWriter(Fs);
                case Types.FsType.Udf: return new UdfWriter();

                default: throw new InvalidOperationException($"Unsupported filesystem: {Fs.FilesystemType}");
            }
        }
    }
}
