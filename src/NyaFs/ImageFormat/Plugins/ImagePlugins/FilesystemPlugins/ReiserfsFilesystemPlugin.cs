using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Types;
using System;

namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    /// <summary>
    /// ReiserFS 3.6 reader and writer.
    ///
    /// The writer produces a fresh 3.6 volume with 4 KiB blocks, the r5 name
    /// hash, the standard 8192-block journal and the superblock at 64 KiB.
    /// </summary>
    class ReiserfsFilesystemPlugin : Base.FilesystemPlugin
    {
        private const long MinimumSize = Filesystem.Reiserfs.ReiserfsFsBuilder.MinimumBytes;
        private const long MaximumSize = Filesystem.Reiserfs.ReiserfsFsBuilder.MaximumBytes;

        public ReiserfsFilesystemPlugin() : base("fs.reiserfs", "reiserfs", true, true, false)
        {
        }

        public override string DisplayName => "ReiserFS";

        public override FsType FsType => FsType.Reiserfs;

        public override string[] Aliases => new[] { "reiserfs3", "reiserfs-3.6" };

        public override Base.FilesystemOption[] Options => new[]
        {
            new Base.FilesystemOption("name", Base.FilesystemOptionType.String, "",
                "Volume label (up to 16 bytes)")
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            const int Need = Filesystem.Reiserfs.ReiserfsFormat.SuperblockOffset +
                             Filesystem.Reiserfs.ReiserfsFormat.SuperblockSize;
            if (Image.Length < Need)
                return false;

            return Filesystem.Reiserfs.ReiserfsReader.IsReiserfs(Image.ReadArray(0, Need));
        }

        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.BaseFsReader(FsType.Reiserfs,
                new Filesystem.Reiserfs.ReiserfsReader(Data));

        public override Elements.Fs.Writer.Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            long Size = (Fs.FsSize > 0) ? Fs.FsSize : Filesystem.Reiserfs.ReiserfsFsBuilder.ImageSize(Fs);
            return new Elements.Fs.Writer.BaseFsWriter(
                new Filesystem.Reiserfs.ReiserfsFsBuilder(Size, Label(Fs)));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            string Name = Label(Fs);
            if (System.Text.Encoding.UTF8.GetByteCount(Name) > 16)
            {
                Log.Error(0, "ReiserFS volume label is longer than 16 bytes");
                return false;
            }

            long Size = (Fs.FsSize > 0) ? Fs.FsSize : Filesystem.Reiserfs.ReiserfsFsBuilder.ImageSize(Fs);
            if (Size < MinimumSize)
            {
                Log.Error(0, $"ReiserFS volume is too small (at least {MinimumSize / (1024 * 1024)} MiB is required)");
                return false;
            }
            if (Size > MaximumSize)
            {
                Log.Error(0, $"ReiserFS volume is limited to {MaximumSize} bytes");
                return false;
            }

            return new Filesystem.Reiserfs.ReiserfsFsBuilder(Size, Name).CheckFilesystem(Fs);
        }

        private static string Label(LinuxFilesystem Fs) =>
            Fs.GetFilesystemOption("reiserfs", "name", "") ?? "";
    }
}
