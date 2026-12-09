using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.Filesystem.Universal.Types;
using System;

namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    /// <summary>HFS (classic, Mac OS Standard) volume reader and writer.</summary>
    class HfsFilesystemPlugin : Base.FilesystemPlugin
    {
        public HfsFilesystemPlugin() : base("fs.hfs", "hfs", true, true, false)
        {
        }

        public override string DisplayName => "HFS (Mac OS Standard)";

        public override NyaFs.ImageFormat.Types.FsType FsType => NyaFs.ImageFormat.Types.FsType.Hfs;

        public override string[] Aliases => new[] { "hfs-classic", "macos-standard" };

        public override Base.FilesystemOption[] Options => new[]
        {
            new Base.FilesystemOption("name", Base.FilesystemOptionType.String, "NYAHFS",
                "Volume name (up to 27 characters)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            Filesystem.Hfs.HfsReader.IsHfs(Image.Raw);

        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.BaseFsReader(Types.FsType.Hfs, new Filesystem.Hfs.HfsReader(Data));

        public override Elements.Fs.Writer.Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            string Name = Fs.GetFilesystemOption("hfs", "name", "NYAHFS");
            long Size = (Fs.FsSize > 0) ? Fs.FsSize : DefaultSize(Fs);
            return new Elements.Fs.Writer.BaseFsWriter(new Filesystem.Hfs.HfsFsBuilder(Size, Name));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            string Name = Fs.GetFilesystemOption("hfs", "name", "NYAHFS") ?? "NYAHFS";
            if (System.Text.Encoding.UTF8.GetByteCount(Name) > 27)
            {
                Log.Error(0, "HFS volume name is limited to 27 bytes");
                return false;
            }

            if (!CheckNameLength(Fs, 31))
                return false;

            string Unsupported = null;
            IterateAllFilesystem(Fs, I =>
            {
                if (Unsupported != null)
                    return;
                if ((I.ItemType != FilesystemItemType.File) &&
                    (I.ItemType != FilesystemItemType.Directory))
                    Unsupported = I.Filename;
            });

            if (Unsupported != null)
            {
                Log.Error(0, $"HFS classic has no entry for '{Unsupported}' (only files and directories)");
                return false;
            }

            long Size = (Fs.FsSize > 0) ? Fs.FsSize : DefaultSize(Fs);
            if (Size < 8 * 512)
            {
                Log.Error(0, "HFS volume is too small (at least 4 KiB are required)");
                return false;
            }

            return true;
        }

        private static long DefaultSize(LinuxFilesystem Fs)
        {
            long Content = Fs.GetContentSize();
            long Size = Content + Content / 2 + 1024L * 1024;
            if (Size < 1024L * 1024)
                Size = 1024L * 1024;

            return (Size + 0xFFFFF) & ~0xFFFFFL;
        }
    }
}
