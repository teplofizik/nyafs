using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Types;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;

namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    /// <summary>
    /// OCFS2 (Oracle Cluster File System 2) reader and writer.
    ///
    /// The writer produces a "max-compat" volume (no incompatible features), the
    /// same shape mkfs.ocfs2 creates with sparse/inline-data/xattr/indexed-dirs
    /// and friends disabled, which fsck.ocfs2 accepts.
    /// </summary>
    class Ocfs2FilesystemPlugin : Base.FilesystemPlugin
    {
        private const long DefaultMinimumSize = Filesystem.Ocfs2.Ocfs2FsBuilder.MinimumBytes;
        private const long MaximumSize = Filesystem.Ocfs2.Ocfs2FsBuilder.MaximumBytes;

        public Ocfs2FilesystemPlugin() : base("fs.ocfs2", "ocfs2", true, true, false)
        {
        }

        public override string DisplayName => "OCFS2";

        public override FsType FsType => FsType.Ocfs2;

        public override string[] Aliases => new[] { "oracle-ocfs2" };

        public override Base.FilesystemOption[] Options => new[]
        {
            new Base.FilesystemOption("name", Base.FilesystemOptionType.String, "NYAOCFS2",
                "Volume label (up to 63 bytes)"),
            new Base.FilesystemOption("local-mount", Base.FilesystemOptionType.Bool, "false",
                "Set the LOCAL_MOUNT incompatible flag (single node, no cluster stack)")
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            int Probe = Filesystem.Ocfs2.Ocfs2Reader.SuperblockBlock * 4096 +
                        Filesystem.Ocfs2.Ocfs2Reader.DinodeSize;
            if (Image.Length < Filesystem.Ocfs2.Ocfs2Reader.SuperblockBlock * 512 +
                               Filesystem.Ocfs2.Ocfs2Reader.DinodeSize)
                return false;

            int Length = (int)Math.Min(Image.Length, Probe);
            return Filesystem.Ocfs2.Ocfs2Reader.IsOcfs2(Image.ReadArray(0, Length));
        }

        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.BaseFsReader(FsType.Ocfs2,
                new Filesystem.Ocfs2.Ocfs2Reader(Data));

        public override Elements.Fs.Writer.Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            long Size = (Fs.FsSize > 0) ? Fs.FsSize : Filesystem.Ocfs2.Ocfs2FsBuilder.ImageSize(Fs);
            return new Elements.Fs.Writer.BaseFsWriter(
                new Filesystem.Ocfs2.Ocfs2FsBuilder(Size, Label(Fs), LocalMount(Fs)));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            string Name = Label(Fs);
            if (string.IsNullOrEmpty(Name))
            {
                Log.Error(0, "OCFS2 volume label is empty");
                return false;
            }
            if (System.Text.Encoding.UTF8.GetByteCount(Name) > 63)
            {
                Log.Error(0, "OCFS2 volume label is longer than 63 bytes");
                return false;
            }

            long Size = (Fs.FsSize > 0) ? Fs.FsSize : Filesystem.Ocfs2.Ocfs2FsBuilder.ImageSize(Fs);
            if (Size < DefaultMinimumSize)
            {
                Log.Error(0, $"OCFS2 volume is too small (at least {DefaultMinimumSize / (1024 * 1024)} MiB is required)");
                return false;
            }
            if (Size > MaximumSize)
            {
                Log.Error(0, $"OCFS2 volume is limited to {MaximumSize} bytes");
                return false;
            }

            return new Filesystem.Ocfs2.Ocfs2FsBuilder(Size, Name, LocalMount(Fs)).CheckFilesystem(Fs);
        }

        private static string Label(LinuxFilesystem Fs) =>
            Fs.GetFilesystemOption("ocfs2", "name", "NYAOCFS2") ?? "NYAOCFS2";

        private static bool LocalMount(LinuxFilesystem Fs)
        {
            string Value = Fs.GetFilesystemOption("ocfs2", "local-mount", "false");
            return string.Equals(Value, "true", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(Value, "1", StringComparison.OrdinalIgnoreCase);
        }
    }
}
