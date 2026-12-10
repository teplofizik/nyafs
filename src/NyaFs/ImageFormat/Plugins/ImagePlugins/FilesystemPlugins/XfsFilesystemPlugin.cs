namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    /// <summary>XFS (v4/v5) filesystem plugin: reader plus a v5 writer for fresh images.</summary>
    class XfsFilesystemPlugin : Base.FilesystemPlugin
    {
        public XfsFilesystemPlugin() : base("fs.xfs", "xfs", true, true, false)
        {
        }

        public override NyaFs.ImageFormat.Types.FsType FsType => NyaFs.ImageFormat.Types.FsType.Xfs;

        public override string DisplayName => "XFS";

        public override string[] Aliases => new[] { "xfs" };

        public override bool DetectFilesystem(ImageData Image) =>
            Filesystem.Xfs.XfsReader.IsXfs(Image.Raw);

        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.BaseFsReader(Types.FsType.Xfs, new Filesystem.Xfs.XfsReader(Data));

        public override Elements.Fs.Writer.Writer GetFilesystemWriter(Elements.Fs.LinuxFilesystem Fs) =>
            new Filesystem.Xfs.XfsWriter(Filesystem.Xfs.XfsWriter.ImageSize(Fs));

        public override bool CheckFilesystem(Elements.Fs.LinuxFilesystem Fs) =>
            new Filesystem.Xfs.XfsWriter(Filesystem.Xfs.XfsWriter.ImageSize(Fs)).CheckFilesystem(Fs);
    }
}
