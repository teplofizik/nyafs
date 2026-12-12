using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Types;
using NyaFs.Filesystem.Universal.Types;
using System;

namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    /// <summary>
    /// UFS2 (Berkeley Fast Filesystem, second on-disk format) reader and writer.
    ///
    /// The writer produces a fresh 8 KiB/1 KiB UFS2 volume (superblock at 65536,
    /// 256 byte inodes, 64-bit block pointers) using the same cylinder group layout
    /// <c>makefs -t ffs -o version=2</c> creates, so <c>fsck_ufs</c> and the FreeBSD
    /// FFS code can read it. UFS1 images are handled by <c>fs.ufs</c>.
    /// </summary>
    class Ufs2FilesystemPlugin : Base.FilesystemPlugin
    {
        private const long MinimumSize = Filesystem.Ufs.UfsFsBuilder.MinimumBytes;
        private const long MaximumSize = Filesystem.Ufs.UfsFsBuilder.MaximumBytes;

        public Ufs2FilesystemPlugin() : base("fs.ufs2", "ufs2", true, true, false)
        {
        }

        /// <summary>UFS2 is probed before UFS1 so a UFS2 image never falls back to fs.ufs.</summary>
        public override int Priority => 10;

        public override string DisplayName => "UFS2";

        public override FsType FsType => FsType.Ufs2;

        public override string[] Aliases => new[] { "ufs-2", "ffs2", "freebsd-ufs2" };

        public override Base.FilesystemOption[] Options => new[]
        {
            new Base.FilesystemOption("name", Base.FilesystemOptionType.String, "NYAUFS",
                "Volume name (up to 32 bytes)")
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            const int Need = Filesystem.Ufs.UfsSuperblock.OffsetUfs2 + Filesystem.Ufs.UfsSuperblock.Size;
            if (Image.Length < Need)
                return false;

            return Filesystem.Ufs.UfsReader.IsUfs2(Image.ReadArray(0, Need));
        }

        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.BaseFsReader(FsType.Ufs2,
                new Filesystem.Ufs.UfsReader(Data));

        public override Elements.Fs.Writer.Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            long Size = (Fs.FsSize > 0) ? Fs.FsSize : Filesystem.Ufs.UfsFsBuilder.ImageSize(Fs);
            return new Elements.Fs.Writer.BaseFsWriter(
                new Filesystem.Ufs.UfsFsBuilder(Size, Label(Fs), 2));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            string Name = Label(Fs);
            if (string.IsNullOrEmpty(Name))
            {
                Log.Error(0, "UFS2 volume name is empty");
                return false;
            }
            if (System.Text.Encoding.UTF8.GetByteCount(Name) > 32)
            {
                Log.Error(0, "UFS2 volume name is longer than 32 bytes");
                return false;
            }

            long Size = (Fs.FsSize > 0) ? Fs.FsSize : Filesystem.Ufs.UfsFsBuilder.ImageSize(Fs);
            if (Size < MinimumSize)
            {
                Log.Error(0, $"UFS2 volume is too small (at least {MinimumSize / (1024 * 1024)} MiB is required)");
                return false;
            }
            if (Size > MaximumSize)
            {
                Log.Error(0, $"UFS2 volume is limited to {MaximumSize} bytes");
                return false;
            }

            return new Filesystem.Ufs.UfsFsBuilder(Size, Name, 2).CheckFilesystem(Fs);
        }

        private static string Label(LinuxFilesystem Fs) =>
            Fs.GetFilesystemOption("ufs2", "name", "NYAUFS") ?? "NYAUFS";
    }
}
