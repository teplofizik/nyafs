namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    /// <summary>Read-only Minix v1/v2/v3 image reader.</summary>
    class MinixFilesystemPlugin : Base.FilesystemPlugin
    {
        public MinixFilesystemPlugin() : base("fs.minix", "minix", true, false, false)
        {
        }

        public override NyaFs.ImageFormat.Types.FsType FsType => NyaFs.ImageFormat.Types.FsType.Minix;

        public override string[] Aliases => new[] { "minix1", "minix2", "minix3" };

        public override bool DetectFilesystem(ImageData Image) =>
            Filesystem.Minix.MinixReader.IsMinix(Image.Raw);

        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.BaseFsReader(Types.FsType.Minix, new Filesystem.Minix.MinixReader(Data));
    }
}
