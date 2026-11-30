using System;
using System.Collections.Generic;
using System.Text;
using NyaIO.Data;

namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    class SquashFsFilesystemPlugin : Base.FilesystemPlugin
    {
        public override NyaFs.ImageFormat.Types.FsType FsType => NyaFs.ImageFormat.Types.FsType.SquashFs;

        public SquashFsFilesystemPlugin() : base("fs.squashfs", "squashfs", true, true, true)
        {

        }

        /// <summary>
        /// Is image contain this filesystem
        /// </summary>
        /// <param name="Image"></param>
        /// <returns></returns>
        public override bool DetectFilesystem(ImageData Image)
        {
            if (Image.Length < 4)
                return false;

            var Magic = Image.ReadUInt32(0);
            var BigEndian = (Magic == 0x68737173u) || (Magic == 0x73687371u);
            var Lzma = (Magic == 0x71736873u) || (Magic == 0x73687371u);
            var Standard = (Magic == 0x73717368u) || (Magic == 0x68737173u);

            if (!Standard && !Lzma)
                return false;

            // A truncated header can still be identified by its magic.
            if (Image.Length < 0x20)
                return true;

            var Major = BigEndian ? Image.ReadUInt16BE(0x1C) : Image.ReadUInt16(0x1C);
            var Minor = BigEndian ? Image.ReadUInt16BE(0x1E) : Image.ReadUInt16(0x1E);

            // 4.0 is the current format; 1.x/2.x/3.x have a dedicated reader.
            if (Major == 4)
                return Minor == 0;

            return (Major == 1) || (Major == 2) || (Major == 3);
        }

        /// <summary>
        /// Get reader
        /// </summary>
        /// <returns></returns>
        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.SquashFsReader(Data);

        /// <summary>
        /// Get writer
        /// </summary>
        /// <returns></returns>
        public override Elements.Fs.Writer.Writer GetFilesystemWriter(Elements.Fs.LinuxFilesystem Fs)
        {
            if (Fs.SquashFsVersion == 1)
                return new Elements.Fs.Writer.BaseFsWriter(
                    new Filesystem.SquashFs.SquashFs1Builder(Fs.SquashFsCompression, Fs.SquashFsBlockSize, Fs.SquashFsBigEndian));

            if (Fs.SquashFsVersion == 2)
                return new Elements.Fs.Writer.BaseFsWriter(
                    new Filesystem.SquashFs.SquashFs2Builder(Fs.SquashFsCompression, Fs.SquashFsBlockSize, Fs.SquashFsBigEndian));

            if (Fs.SquashFsVersion == 3)
                return new Elements.Fs.Writer.BaseFsWriter(
                    new Filesystem.SquashFs.SquashFs3Builder(Fs.SquashFsCompression, Fs.SquashFsBlockSize, Fs.SquashFsBigEndian));

            return new Elements.Fs.Writer.BaseFsWriter(
                new Filesystem.SquashFs.SquashFsBuilder(Fs.SquashFsCompression, Fs.SquashFsBlockSize, Fs.SquashFsBigEndian));
        }

        /// <summary>squashfs stores names up to 255 bytes.</summary>
        public override bool CheckFilesystem(Elements.Fs.LinuxFilesystem Fs) => CheckNameLength(Fs, 255);
    }
}
