namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    /// <summary>Read-only HFS (classic, Mac OS Standard) image reader.</summary>
    class HfsFilesystemPlugin : Base.FilesystemPlugin
    {
        public HfsFilesystemPlugin() : base("fs.hfs", "hfs", true, false, false)
        {
        }

        public override NyaFs.ImageFormat.Types.FsType FsType => NyaFs.ImageFormat.Types.FsType.Hfs;

        public override string[] Aliases => new[] { "hfs-classic", "macos-standard" };

        public override bool DetectFilesystem(ImageData Image) =>
            Filesystem.Hfs.HfsReader.IsHfs(Image.Raw);

        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.BaseFsReader(Types.FsType.Hfs, new Filesystem.Hfs.HfsReader(Data));
    }
}
