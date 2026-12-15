using NyaFs.ImageFormat.Elements.Fs;
using System;

namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    /// <summary>
    /// YAFFS version 1 raw NAND reader/writer. Tags are stored in the classic
    /// 16-byte spare area, so detection scores YAFFS1 tags against the common
    /// page/OOB candidates.
    /// </summary>
    class YaffsFilesystemPlugin : Base.FilesystemPlugin
    {
        public YaffsFilesystemPlugin() : base("fs.yaffs", "yaffs", true, true, false)
        {
        }

        public override NyaFs.ImageFormat.Types.FsType FsType => NyaFs.ImageFormat.Types.FsType.Yaffs;

        public override string[] Aliases => new[] { "yaffs1" };

        public override bool DetectFilesystem(ImageData Image) =>
            Filesystem.Yaffs.YaffsReader.IsYaffs(Image.Raw);

        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.BaseFsReader(Types.FsType.Yaffs, new Filesystem.Yaffs.YaffsReader(Data));

        public override Elements.Fs.Writer.Writer GetFilesystemWriter(Elements.Fs.LinuxFilesystem Fs) =>
            new Elements.Fs.Writer.YaffsWriter();
    }
}
