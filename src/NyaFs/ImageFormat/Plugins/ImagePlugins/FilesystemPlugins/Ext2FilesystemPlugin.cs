using System;
using System.Collections.Generic;
using System.Text;
using NyaIO.Data;

namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    class Ext2FilesystemPlugin : Base.FilesystemPlugin
    {
        public override NyaFs.ImageFormat.Types.FsType FsType => NyaFs.ImageFormat.Types.FsType.Ext2;

        public Ext2FilesystemPlugin() : base("fs.ext2", "ext2", true, true, false)
        {

        }

        /// <summary>
        /// Is image contain this filesystem (ext without a journal and without ext4-only features)
        /// </summary>
        /// <param name="Image"></param>
        /// <returns></returns>
        public override bool DetectFilesystem(ImageData Image) => ExtDetector.IsExt2(Image);

        /// <summary>
        /// Get reader
        /// </summary>
        /// <returns></returns>
        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) => 
            new Elements.Fs.Reader.BaseFsReader(Types.FsType.Ext2, new Filesystem.Ext2.Ext2FsReader(Data));

        public override Elements.Fs.Reader.Reader GetFilesystemReader(ImageData Data) =>
            new Elements.Fs.Reader.BaseFsReader(Types.FsType.Ext2, new Filesystem.Ext2.Ext2FsReader(Data.ToStore()));

        /// <summary>
        /// Get writer
        /// </summary>
        /// <returns></returns>
        public override Elements.Fs.Writer.Writer GetFilesystemWriter(Elements.Fs.LinuxFilesystem Fs) =>
            new Elements.Fs.Writer.BaseFsWriter(new Filesystem.Ext2.Ext2FsBuilder(DetectFixDiskSize(Fs)), S => new Filesystem.Ext2.Ext2FsBuilder(DetectFixDiskSize(Fs), new Filesystem.Universal.StreamStore(S, DetectFixDiskSize(Fs))));

        private uint DetectFixDiskSize(Elements.Fs.LinuxFilesystem Fs)
        {
            if (Fs.FsSize > 0)
                return (uint)Fs.FsSize;

            return Convert.ToUInt32(Fs.GetContentSize() * 1.5).GetAligned(0x800000);
        }

        /// <summary>ext2/3 store uid/gid in 16-bit fields (ext4 high bits are not written here).</summary>
        public override bool CheckFilesystem(Elements.Fs.LinuxFilesystem Fs) => CheckUidGid(Fs, 0xFFFF, 0xFFFF);
    }
}
