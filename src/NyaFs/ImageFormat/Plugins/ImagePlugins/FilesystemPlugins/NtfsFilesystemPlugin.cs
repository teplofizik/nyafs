using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    /// <summary>NTFS filesystem plugin (read, and write of fresh images).</summary>
    class NtfsFilesystemPlugin : Base.FilesystemPlugin
    {
        public NtfsFilesystemPlugin() : base("fs.ntfs", "ntfs", true, true, false)
        {
        }

        public override NyaFs.ImageFormat.Types.FsType FsType => NyaFs.ImageFormat.Types.FsType.Ntfs;

        public override string DisplayName => "NTFS";

        public override string[] Aliases => new[] { "ntfs" };

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("label", FilesystemOptionType.String, "",
                "Volume label (up to 32 characters)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            Filesystem.Ntfs.NtfsReader.IsNtfs(Image.Raw);

        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.BaseFsReader(Types.FsType.Ntfs, new Filesystem.Ntfs.NtfsReader(Data));

        public override Elements.Fs.Writer.Writer GetFilesystemWriter(Elements.Fs.LinuxFilesystem Fs) =>
            new Filesystem.Ntfs.NtfsWriter(Filesystem.Ntfs.NtfsWriter.ImageSize(Fs), GetLabel(Fs));

        public override bool CheckFilesystem(Elements.Fs.LinuxFilesystem Fs)
        {
            string Label = GetLabel(Fs);
            if (System.Text.Encoding.UTF8.GetByteCount(Label) > 128)
            {
                Log.Error(0, "NTFS label is longer than 128 bytes");
                return false;
            }
            return new Filesystem.Ntfs.NtfsWriter(Filesystem.Ntfs.NtfsWriter.ImageSize(Fs), Label)
                .CheckFilesystem(Fs);
        }

        private static string GetLabel(Elements.Fs.LinuxFilesystem Fs) =>
            Fs.GetFilesystemOption("ntfs", "label", "") ?? "";
    }
}
