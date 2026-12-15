using NyaFs.ImageFormat.Elements.Fs;
using System;

namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    /// <summary>JFFS version 1 (Axis) raw MTD image reader/writer.</summary>
    class JffsFilesystemPlugin : Base.FilesystemPlugin
    {
        public JffsFilesystemPlugin() : base("fs.jffs", "jffs", true, true, false)
        {
        }

        public override NyaFs.ImageFormat.Types.FsType FsType => NyaFs.ImageFormat.Types.FsType.Jffs;

        public override string[] Aliases => new[] { "jffs1" };

        public override NyaFs.ImageFormat.Plugins.Base.FilesystemOption[] Options => new[]
        {
            new NyaFs.ImageFormat.Plugins.Base.FilesystemOption("pagesize", NyaFs.ImageFormat.Plugins.Base.FilesystemOptionType.Size, "4096", "Maximum data node size"),
            new NyaFs.ImageFormat.Plugins.Base.FilesystemOption("eraseblock", NyaFs.ImageFormat.Plugins.Base.FilesystemOptionType.Size, "64K", "Erase-block size")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            Filesystem.Jffs.JffsReader.IsJffs(Image.Raw);

        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.BaseFsReader(Types.FsType.Jffs, new Filesystem.Jffs.JffsReader(Data));

        public override Elements.Fs.Writer.Writer GetFilesystemWriter(Elements.Fs.LinuxFilesystem Fs) =>
            new Elements.Fs.Writer.JffsWriter(Fs);
    }
}
