using System;

namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    /// <summary>XFS (v4/v5) filesystem plugin: reader plus a v5 writer for fresh images.</summary>
    class XfsFilesystemPlugin : Base.FilesystemPlugin
    {
        private static readonly Base.FilesystemOption[] XfsOptions =
        {
            new Base.FilesystemOption("name", Base.FilesystemOptionType.String, "",
                "Volume label (up to 12 bytes, stored in sb_fname)"),
            new Base.FilesystemOption("sparse", Base.FilesystemOptionType.Bool, "false",
                "Enable the v5 sparse-inode feature (XFS_SB_FEAT_INCOMPAT_SPINODES)")
        };

        public XfsFilesystemPlugin() : base("fs.xfs", "xfs", true, true, false)
        {
        }

        public override NyaFs.ImageFormat.Types.FsType FsType => NyaFs.ImageFormat.Types.FsType.Xfs;

        public override string DisplayName => "XFS";

        public override string[] Aliases => new[] { "xfs" };

        public override Base.FilesystemOption[] Options => XfsOptions;

        public override bool TryApplyOption(Elements.Fs.LinuxFilesystem Fs, string Name, string Value, out string Error)
        {
            // FilesystemPlanOptions forwards the fully qualified key; Set/plugin
            // callers already strip the format prefix.
            if ((Name != null) && Name.StartsWith("xfs.", StringComparison.OrdinalIgnoreCase))
                Name = Name.Substring(4);

            if (string.Equals(Name, "name", StringComparison.OrdinalIgnoreCase) &&
                (System.Text.Encoding.UTF8.GetByteCount(Value ?? "") > 12))
            {
                Error = "XFS volume label is longer than 12 bytes";
                return false;
            }

            return base.TryApplyOption(Fs, Name, Value, out Error);
        }

        private static bool IsOn(string Value) =>
            (Value != null) &&
            (Value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
             Value.Equals("1", StringComparison.OrdinalIgnoreCase) ||
             Value.Equals("on", StringComparison.OrdinalIgnoreCase) ||
             Value.Equals("yes", StringComparison.OrdinalIgnoreCase));

        private static Filesystem.Xfs.XfsWriter CreateWriter(Elements.Fs.LinuxFilesystem Fs)
        {
            bool Sparse = IsOn(Fs?.GetFilesystemOption("xfs", "sparse"));
            string Label = Fs?.GetFilesystemOption("xfs", "name") ?? "";
            return new Filesystem.Xfs.XfsWriter(Filesystem.Xfs.XfsWriter.ImageSize(Fs), 0, Sparse, Label);
        }

        public override bool DetectFilesystem(ImageData Image) =>
            Filesystem.Xfs.XfsReader.IsXfs(Image.Raw);

        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.BaseFsReader(Types.FsType.Xfs, new Filesystem.Xfs.XfsReader(Data));

        public override Elements.Fs.Writer.Writer GetFilesystemWriter(Elements.Fs.LinuxFilesystem Fs) =>
            CreateWriter(Fs);

        public override bool CheckFilesystem(Elements.Fs.LinuxFilesystem Fs) =>
            CreateWriter(Fs).CheckFilesystem(Fs);
    }
}
