using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Types;
using System;

namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    /// <summary>
    /// APFS container reader and writer.
    ///
    /// The writer produces a fresh APFS container equivalent to
    /// <c>mkapfs</c>: 4096 byte blocks, the container and volume object maps, a
    /// catalog tree with the <c>root</c> and <c>private-dir</c> inodes,
    /// extent-reference and snapshot metadata trees and a valid checkpoint.
    ///
    /// Volume content is written as well: files and their data extents,
    /// directories, symlinks, character/block devices, fifos, sockets,
    /// ownership/mode bits, timestamps, inline extended attributes and hard
    /// links (one inode, several names, sibling link/map records).  With
    /// <c>split-volumes</c> every direct child directory of the universal root
    /// becomes a separate APFS volume; otherwise the container has a single
    /// volume.  Snapshots, clones and encryption are not supported.
    /// </summary>
    class ApfsFilesystemPlugin : Base.FilesystemPlugin
    {
        private const long MinimumSize = Filesystem.Apfs.ApfsFsBuilder.MinimumBytes;
        private const long MaximumSize = Filesystem.Apfs.ApfsFsBuilder.MaximumBytes;

        public ApfsFilesystemPlugin() : base("fs.apfs", "apfs", true, true, false)
        {
        }

        public override string DisplayName => "APFS";

        public override FsType FsType => FsType.Apfs;

        public override string[] Aliases => new[] { "apple-apfs" };

        public override Base.FilesystemOption[] Options => new[]
        {
            new Base.FilesystemOption("name", Base.FilesystemOptionType.String, "",
                "Volume name (up to 255 bytes)"),
            new Base.FilesystemOption("extent-blocks", Base.FilesystemOptionType.Integer, "0",
                "Split file data into extents of at most N blocks (0 = one extent)"),
            new Base.FilesystemOption("split-volumes", Base.FilesystemOptionType.Bool, "false",
                "Write every direct child directory as its own APFS volume")
        };

        public override bool DetectFilesystem(ImageData Image)
        {
            const int Need = 0x30;
            if (Image.Length < Need)
                return false;

            return Filesystem.Apfs.ApfsReader.IsApfs(Image.ReadArray(0, Need));
        }

        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.BaseFsReader(FsType.Apfs,
                new Filesystem.Apfs.ApfsReader(Data));

        public override Elements.Fs.Writer.Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            bool Split = SplitVolumes(Fs);
            long Size = (Fs.FsSize > 0) ? Fs.FsSize
                : Filesystem.Apfs.ApfsFsBuilder.ImageSize(Fs, Split);
            return new Elements.Fs.Writer.BaseFsWriter(
                new Filesystem.Apfs.ApfsFsBuilder(Size, Label(Fs), ExtentBlocks(Fs), Split));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            string Name = Label(Fs);
            bool Split = SplitVolumes(Fs);
            if (!Split && System.Text.Encoding.UTF8.GetByteCount(Name) > 255)
            {
                Log.Error(0, "APFS volume name is longer than 255 bytes");
                return false;
            }

            long Size = (Fs.FsSize > 0) ? Fs.FsSize
                : Filesystem.Apfs.ApfsFsBuilder.ImageSize(Fs, Split);
            if (Size < MinimumSize)
            {
                Log.Error(0, $"APFS volume is too small (at least {MinimumSize / 1024} KiB is required)");
                return false;
            }
            if (Size > MaximumSize)
            {
                Log.Error(0, $"APFS volume is limited to {MaximumSize} bytes");
                return false;
            }

            return new Filesystem.Apfs.ApfsFsBuilder(Size, Name, ExtentBlocks(Fs), Split)
                .CheckFilesystem(Fs);
        }

        private static string Label(LinuxFilesystem Fs) =>
            Fs.GetFilesystemOption("apfs", "name", "") ?? "";

        private static int ExtentBlocks(LinuxFilesystem Fs)
        {
            string Raw = Fs.GetFilesystemOption("apfs", "extent-blocks", "0");
            if (int.TryParse(Raw, out int Value) && (Value > 0))
                return Value;
            return 0;
        }

        private static bool SplitVolumes(LinuxFilesystem Fs) =>
            string.Equals(Fs.GetFilesystemOption("apfs", "split-volumes", "false"),
                "true", StringComparison.OrdinalIgnoreCase);
    }
}
