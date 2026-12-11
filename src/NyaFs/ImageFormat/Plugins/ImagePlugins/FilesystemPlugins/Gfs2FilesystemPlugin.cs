using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Types;
using NyaFs.Filesystem.Universal.Types;
using System;

namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    /// <summary>
    /// GFS2 (Red Hat Global File System 2) reader and writer.
    ///
    /// The writer builds a fresh, single-node (lock_nolock) volume with one
    /// journal: the layout matches what mkfs.gfs2 creates for the same geometry,
    /// which fsck.gfs2 accepts.
    /// </summary>
    class Gfs2FilesystemPlugin : Base.FilesystemPlugin
    {
        private const long MinimumSize = Filesystem.Gfs2.Gfs2FsBuilder.MinimumBytes;
        private const long MaximumSize = Filesystem.Gfs2.Gfs2FsBuilder.MaximumBytes;

        public Gfs2FilesystemPlugin() : base("fs.gfs2", "gfs2", true, true, false)
        {
        }

        public override string DisplayName => "GFS2";

        public override FsType FsType => FsType.Gfs2;

        public override string[] Aliases => new[] { "redhat-gfs2" };

        public override Base.FilesystemOption[] Options => new[]
        {
            new Base.FilesystemOption("name", Base.FilesystemOptionType.String, "NYAGFS2",
                "Lock table / volume name (up to 63 bytes)")
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            const int Need = Filesystem.Gfs2.Gfs2Constants.SuperblockOffset + 272;
            if (Image.Length < Need)
                return false;

            return Filesystem.Gfs2.Gfs2Reader.IsGfs2(Image.ReadArray(0, Need));
        }

        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.BaseFsReader(FsType.Gfs2,
                new Filesystem.Gfs2.Gfs2Reader(Data));

        public override Elements.Fs.Writer.Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            long Size = (Fs.FsSize > 0) ? Fs.FsSize : Filesystem.Gfs2.Gfs2FsBuilder.ImageSize(Fs);
            return new Elements.Fs.Writer.BaseFsWriter(
                new Filesystem.Gfs2.Gfs2FsBuilder(Size, Label(Fs)));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            string Name = Label(Fs);
            if (string.IsNullOrEmpty(Name))
            {
                Log.Error(0, "GFS2 volume name is empty");
                return false;
            }
            if (System.Text.Encoding.UTF8.GetByteCount(Name) > 63)
            {
                Log.Error(0, "GFS2 volume name is longer than 63 bytes");
                return false;
            }

            long Size = (Fs.FsSize > 0) ? Fs.FsSize : Filesystem.Gfs2.Gfs2FsBuilder.ImageSize(Fs);
            if (Size < MinimumSize)
            {
                Log.Error(0, $"GFS2 volume is too small (at least {MinimumSize / (1024 * 1024)} MiB is required)");
                return false;
            }
            if (Size > MaximumSize)
            {
                Log.Error(0, $"GFS2 volume is limited to {MaximumSize} bytes");
                return false;
            }

            return new Filesystem.Gfs2.Gfs2FsBuilder(Size, Name).CheckFilesystem(Fs);
        }

        private static string Label(LinuxFilesystem Fs) =>
            Fs.GetFilesystemOption("gfs2", "name", "NYAGFS2") ?? "NYAGFS2";
    }
}
