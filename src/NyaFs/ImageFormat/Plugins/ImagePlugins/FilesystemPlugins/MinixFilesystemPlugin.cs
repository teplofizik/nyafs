using NyaFs.ImageFormat.Elements.Fs;
using System;

namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    /// <summary>Minix v1/v2/v3 filesystem (14/30/60-character names).</summary>
    class MinixFilesystemPlugin : Base.FilesystemPlugin
    {
        public MinixFilesystemPlugin() : base("fs.minix", "minix", true, true, false)
        {
        }

        public override NyaFs.ImageFormat.Types.FsType FsType => NyaFs.ImageFormat.Types.FsType.Minix;

        public override string DisplayName => "Minix filesystem";

        public override string[] Aliases => new[] { "minix1", "minix2", "minix3" };

        public override Base.FilesystemOption[] Options => new[]
        {
            new Base.FilesystemOption("version", Base.FilesystemOptionType.Enum, "3",
                "Minix filesystem version", new[] { "1", "2", "3" }),
            new Base.FilesystemOption("names", Base.FilesystemOptionType.Integer, null,
                "Maximum file name length: 14 or 30 for v1/v2, 60 for v3"),
            new Base.FilesystemOption("inodes", Base.FilesystemOptionType.Integer, null,
                "Number of inodes (0 uses the mkfs.minix default)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            Filesystem.Minix.MinixReader.IsMinix(Image.Raw);

        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.BaseFsReader(Types.FsType.Minix, new Filesystem.Minix.MinixReader(Data));

        public override Elements.Fs.Writer.Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            int Version = VersionOf(Fs);
            int Names = NamesOf(Fs, Version);
            long Inodes = NumberOf(Fs, "inodes", 0);
            long Size = SizeOf(Fs);

            return new Elements.Fs.Writer.BaseFsWriter(
                new Filesystem.Minix.MinixFsBuilder(Version, Names, Size, Inodes));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            int Version = VersionOf(Fs);
            int Names = NamesOf(Fs, Version);

            // v1 stores uid in 16 bits and gid in 8 bits.
            if (!CheckUidGid(Fs, 0xFFFF, (Version == 1) ? 0xFFu : 0xFFFFu))
                return false;

            if (!CheckNameLength(Fs, Names))
                return false;

            long Blocks = SizeOf(Fs) / Filesystem.Minix.MinixFsBuilder.BlockSize;
            if (Blocks < 10)
            {
                Log.Error(0, "Minix image is too small (at least 10 blocks are required)");
                return false;
            }

            // v1 addresses zones with 16-bit numbers.
            if ((Version == 1) && (Blocks > 65535))
            {
                Log.Error(0, "Minix v1 images are limited to 65535 blocks (64 MiB)");
                return false;
            }

            long MaxFile = (Version == 1) ? 268966912L : 0x7FFFFFFFL;
            string TooBig = null;
            IterateAllFilesystem(Fs, I =>
            {
                if (TooBig == null)
                {
                    var File = I as Filesystem.Universal.Items.File;
                    if ((File?.Content != null) && (File.Content.Length > MaxFile))
                        TooBig = I.Filename;
                }
            });

            if (TooBig != null)
            {
                Log.Error(0, $"file '{TooBig}' is too large for Minix v{Version}");
                return false;
            }

            return true;
        }

        private static int VersionOf(LinuxFilesystem Fs)
        {
            int Version = (int)NumberOf(Fs, "version", 3);
            return ((Version >= 1) && (Version <= 3)) ? Version : 3;
        }

        private static int NamesOf(LinuxFilesystem Fs, int Version)
        {
            if (Version == 3)
                return 60;

            int Names = (int)NumberOf(Fs, "names", 30);
            return ((Names == 14) || (Names == 30)) ? Names : 30;
        }

        private static long NumberOf(LinuxFilesystem Fs, string Name, long Default)
        {
            string Value = Fs.GetFilesystemOption("minix", Name, null);
            long Parsed;
            if (!String.IsNullOrEmpty(Value) && Int64.TryParse(Value, out Parsed) && (Parsed >= 0))
                return Parsed;

            return Default;
        }

        /// <summary>Image size: FsSize when set, otherwise the content plus one MiB of slack.</summary>
        private static long SizeOf(LinuxFilesystem Fs)
        {
            if (Fs.FsSize > 0)
                return Fs.FsSize;

            long Content = Fs.GetContentSize();
            long Size = Content + Content / 2 + 1024L * 1024;
            if (Size < 1024L * 1024)
                Size = 1024L * 1024;

            // Round up to a whole MiB, like the other size defaults.
            return (Size + 0xFFFFF) & ~0xFFFFFL;
        }
    }
}
