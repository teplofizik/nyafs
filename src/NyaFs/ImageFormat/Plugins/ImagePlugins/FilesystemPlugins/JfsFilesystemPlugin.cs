namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    /// <summary>IBM JFS (classic inline-log format, superblock version 1).</summary>
    class JfsFilesystemPlugin : Base.FilesystemPlugin
    {
        private readonly string[] PluginAliases;
        private readonly int SuperblockVersion;

        public JfsFilesystemPlugin() : this("jfs", new[] { "ibm-jfs" }, 1)
        {
        }

        protected JfsFilesystemPlugin(string Format, string[] Aliases, int Version)
            : base("fs." + Format, Format, true, true, false)
        {
            PluginAliases = Aliases;
            SuperblockVersion = Version;
        }

        public override NyaFs.ImageFormat.Types.FsType FsType => NyaFs.ImageFormat.Types.FsType.Jfs;

        public override string[] Aliases => PluginAliases;

        public override bool DetectFilesystem(ImageData Image) =>
            (Image.Length >= 0x8000 + 256) &&
            Filesystem.Jfs.JfsReader.IsSuperblock(Image.ReadArray(0x8000, 256));

        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.BaseFsReader(Types.FsType.Jfs, new Filesystem.Jfs.JfsReader(Data));

        public override Elements.Fs.Writer.Writer GetFilesystemWriter(Elements.Fs.LinuxFilesystem Fs) =>
            new Elements.Fs.Writer.BaseFsWriter(new Filesystem.Jfs.JfsFsBuilder(Fs.FsSize, SuperblockVersion));
    }

    /// <summary>IBM JFS2 (Linux-native superblock version marker 2).</summary>
    class Jfs2FilesystemPlugin : JfsFilesystemPlugin
    {
        public Jfs2FilesystemPlugin() : base("jfs2", new[] { "jfs-2" }, 2)
        {
        }

        public override string DisplayName => "JFS2";
    }
}
