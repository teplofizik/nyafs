namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    /// <summary>Read-only NTFS image reader.</summary>
    class NtfsFilesystemPlugin : Base.FilesystemPlugin
    {
        public NtfsFilesystemPlugin() : base("fs.ntfs", "ntfs", true, false, false)
        {
        }

        public override NyaFs.ImageFormat.Types.FsType FsType => NyaFs.ImageFormat.Types.FsType.Ntfs;

        public override string[] Aliases => new[] { "ntfs" };

        public override bool DetectFilesystem(ImageData Image) =>
            Filesystem.Ntfs.NtfsReader.IsNtfs(Image.Raw);

        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.BaseFsReader(Types.FsType.Ntfs, new Filesystem.Ntfs.NtfsReader(Data));
    }
}
