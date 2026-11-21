namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    /// <summary>Read-only XFS (v4/v5) image reader.</summary>
    class XfsFilesystemPlugin : Base.FilesystemPlugin
    {
        public XfsFilesystemPlugin() : base("fs.xfs", "xfs", true, false, false)
        {
        }

        public override NyaFs.ImageFormat.Types.FsType FsType => NyaFs.ImageFormat.Types.FsType.Xfs;

        public override bool DetectFilesystem(ImageData Image) =>
            Filesystem.Xfs.XfsReader.IsXfs(Image.Raw);

        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.BaseFsReader(Types.FsType.Xfs, new Filesystem.Xfs.XfsReader(Data));
    }
}
