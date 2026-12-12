using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Types;
using System;

namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    /// <summary>
    /// APFS container reader and writer.
    ///
    /// The writer produces a fresh, empty, single-volume APFS container
    /// equivalent to <c>mkapfs</c>: 4096 byte blocks, the container and volume
    /// object maps, a catalog root holding the <c>root</c> and
    /// <c>private-dir</c> inodes, empty extent-reference and snapshot metadata
    /// trees and a valid checkpoint.
    ///
    /// Stage 1 supports reading the catalog (inodes, directories, file
    /// extents, symlinks and extended attributes) and writing an empty volume
    /// only.  Encryption, snapshots, clones and multiple volumes are rejected.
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
                "Volume name (up to 255 bytes)")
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
            long Size = (Fs.FsSize > 0) ? Fs.FsSize : Filesystem.Apfs.ApfsFsBuilder.ImageSize(Fs);
            return new Elements.Fs.Writer.BaseFsWriter(
                new Filesystem.Apfs.ApfsFsBuilder(Size, Label(Fs)));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            string Name = Label(Fs);
            if (System.Text.Encoding.UTF8.GetByteCount(Name) > 255)
            {
                Log.Error(0, "APFS volume name is longer than 255 bytes");
                return false;
            }

            long Size = (Fs.FsSize > 0) ? Fs.FsSize : Filesystem.Apfs.ApfsFsBuilder.ImageSize(Fs);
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

            return new Filesystem.Apfs.ApfsFsBuilder(Size, Name).CheckFilesystem(Fs);
        }

        private static string Label(LinuxFilesystem Fs) =>
            Fs.GetFilesystemOption("apfs", "name", "") ?? "";
    }
}
