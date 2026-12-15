using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Types;
using NyaFs.Filesystem.Universal.Types;
using System;

namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    /// <summary>
    /// UFS1 (Berkeley Fast Filesystem) reader and writer.
    ///
    /// The writer produces a fresh 8 KiB/1 KiB UFS1 volume with the same cylinder
    /// group layout <c>makefs -t ffs -o version=1</c> creates, so SleuthKit and the
    /// FreeBSD FFS code can read it. UFS2 volumes are handled by the separate <c>fs.ufs2</c> plugin.
    /// </summary>
    class UfsFilesystemPlugin : Base.FilesystemPlugin
    {
        private const long MinimumSize = Filesystem.Ufs.UfsFsBuilder.MinimumBytes;
        private const long MaximumSize = Filesystem.Ufs.UfsFsBuilder.MaximumBytes;

        public UfsFilesystemPlugin() : base("fs.ufs", "ufs", true, true, false)
        {
        }

        public override string DisplayName => "UFS1";

        public override FsType FsType => FsType.Ufs;

        public override string[] Aliases => new[] { "ufs1", "ffs", "freebsd-ufs" };

        public override Base.FilesystemOption[] Options => new[]
        {
            new Base.FilesystemOption("name", Base.FilesystemOptionType.String, "NYAUFS",
                "Volume name (up to 32 bytes)")
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            const int Need = Filesystem.Ufs.UfsSuperblock.Offset + Filesystem.Ufs.UfsSuperblock.Size;
            if (Image.Length < Need)
                return false;

            return Filesystem.Ufs.UfsReader.IsUfs1(Image.ReadArray(0, Need));
        }

        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.BaseFsReader(FsType.Ufs,
                new Filesystem.Ufs.UfsReader(Data));

        public override Elements.Fs.Writer.Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            long Size = (Fs.FsSize > 0) ? Fs.FsSize : Filesystem.Ufs.UfsFsBuilder.ImageSize(Fs);
            return new Elements.Fs.Writer.BaseFsWriter(
                new Filesystem.Ufs.UfsFsBuilder(Size, Label(Fs)));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            string Name = Label(Fs);
            if (string.IsNullOrEmpty(Name))
            {
                Log.Error(0, "UFS volume name is empty");
                return false;
            }
            if (System.Text.Encoding.UTF8.GetByteCount(Name) > 32)
            {
                Log.Error(0, "UFS volume name is longer than 32 bytes");
                return false;
            }

            long Size = (Fs.FsSize > 0) ? Fs.FsSize : Filesystem.Ufs.UfsFsBuilder.ImageSize(Fs);
            if (Size < MinimumSize)
            {
                Log.Error(0, $"UFS volume is too small (at least {MinimumSize / (1024 * 1024)} MiB is required)");
                return false;
            }
            if (Size > MaximumSize)
            {
                Log.Error(0, $"UFS volume is limited to {MaximumSize} bytes");
                return false;
            }

            return new Filesystem.Ufs.UfsFsBuilder(Size, Name).CheckFilesystem(Fs);
        }

        private static string Label(LinuxFilesystem Fs) =>
            Fs.GetFilesystemOption("ufs", "name", "NYAUFS") ?? "NYAUFS";
    }
}
