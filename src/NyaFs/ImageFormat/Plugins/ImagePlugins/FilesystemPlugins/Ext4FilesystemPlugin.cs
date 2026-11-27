using System;
using System.Collections.Generic;
using System.Text;
using NyaIO.Data;

namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    class Ext4FilesystemPlugin : Base.FilesystemPlugin
    {
        public override NyaFs.ImageFormat.Types.FsType FsType => NyaFs.ImageFormat.Types.FsType.Ext4;

        public Ext4FilesystemPlugin() : base("fs.ext4", "ext4", true, true, false)
        {

        }

        /// <summary>
        /// Is image contain this filesystem (ext with any ext4-only feature, e.g. extents)
        /// </summary>
        public override bool DetectFilesystem(ImageData Image) => ExtDetector.IsExt4(Image);

        /// <summary>
        /// Get reader
        /// </summary>
        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.BaseFsReader(Types.FsType.Ext4, new Filesystem.Ext2.Ext4FsReader(Data));

        public override Elements.Fs.Reader.Reader GetFilesystemReader(ImageData Data) =>
            new Elements.Fs.Reader.BaseFsReader(Types.FsType.Ext4, new Filesystem.Ext2.Ext4FsReader(Data.ToStore()));

        /// <summary>
        /// Get writer (ext3 layout + extents)
        /// </summary>
        public override Elements.Fs.Writer.Writer GetFilesystemWriter(Elements.Fs.LinuxFilesystem Fs) =>
            new Elements.Fs.Writer.BaseFsWriter(new Filesystem.Ext2.Ext4FsBuilder(DetectFixDiskSize(Fs)), S => new Filesystem.Ext2.Ext4FsBuilder(DetectFixDiskSize(Fs), new Filesystem.Universal.StreamStore(S, DetectFixDiskSize(Fs))));

        private uint DetectFixDiskSize(Elements.Fs.LinuxFilesystem Fs)
        {
            if (Fs.FsSize > 0)
                return (uint)Fs.FsSize;

            return
            Convert.ToUInt32(Fs.GetContentSize() * 2 + 0x100000).GetAligned(0x800000);
        }

        /// <summary>ext4 high uid/gid bits are not written by the builder, so 16-bit limit applies.</summary>
        public override bool CheckFilesystem(Elements.Fs.LinuxFilesystem Fs) => CheckUidGid(Fs, 0xFFFF, 0xFFFF);
    }
}
