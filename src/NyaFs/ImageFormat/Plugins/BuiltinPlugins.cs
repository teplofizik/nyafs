using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Archives;
using NyaFs.ImageFormat.Plugins.CompressorPlugins;
using NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins;
using NyaFs.ImageFormat.Plugins.ImagePlugins.KernelPlugins;

namespace NyaFs.ImageFormat.Plugins
{
    /// <summary>
    /// Built-in plugins, registered by default by <see cref="Processor.ImageProcessor"/>.
    /// Kept in one place so detection/loading logic lives in the plugins, not in central switches.
    /// </summary>
    internal static class BuiltinPlugins
    {
        public static readonly Base.CompositeImagePlugin[] Images = new Base.CompositeImagePlugin[]
        {
            new ImagePlugins.CompositeImagePlugins.CImgImagePlugin(),
            new ImagePlugins.CompositePlugins.AndroidPlugin(),
            new ImagePlugins.CompositeImagePlugins.VendorBootPlugin(),
            new ImagePlugins.CompositeImagePlugins.FitPlugin(),
            new ImagePlugins.CompositeImagePlugins.LegacyImagePlugin(),
            new ImagePlugins.CompositeImagePlugins.DiskImagePlugin(),
            new ImagePlugins.CompositeImagePlugins.UbiImagePlugin()
        };

        public static readonly Base.FilesystemPlugin[] Filesystems = new Base.FilesystemPlugin[]
        {
            new CpioFilesystemPlugin(),
            new CramFsFilesystemPlugin(),
            new Ext4FilesystemPlugin(),
            new Ext3FilesystemPlugin(),
            new Ext2FilesystemPlugin(),
            new RomFsFilesystemPlugin(),
            new SquashFsFilesystemPlugin(),
            new TarFilesystemPlugin(),
            new UbifsFilesystemPlugin(),
            new FatFilesystemPlugin(),
            new F2fsFilesystemPlugin(),
            new Iso9660FilesystemPlugin(),
            new ExFatFilesystemPlugin(),
            new EroFsFilesystemPlugin(),
            new UdfFilesystemPlugin(),
            new Yaffs2FilesystemPlugin(),
            new Jffs2FilesystemPlugin(),
            new YaffsFilesystemPlugin(),
            new JffsFilesystemPlugin(),
            new XfsFilesystemPlugin(),
            new JfsFilesystemPlugin(),
            new Jfs2FilesystemPlugin(),
            new MinixFilesystemPlugin(),
            new NtfsFilesystemPlugin(),
            new HfsFilesystemPlugin(),
            new HfsPlusFilesystemPlugin(),
            new Ocfs2FilesystemPlugin(),
            new Gfs2FilesystemPlugin(),
            new UfsFilesystemPlugin(),
            new Ufs2FilesystemPlugin(),
            new ReiserfsFilesystemPlugin(),
            new ApfsFilesystemPlugin()
        };

        public static readonly Base.KernelPlugin[] Kernels = new Base.KernelPlugin[]
        {
            new ZImageKernelPlugin(),
            new ImageKernelPlugin(),
            new RawKernelPlugin()
        };

        public static readonly Base.DevtreePlugin[] Dtbs = new Base.DevtreePlugin[]
        {
            new ImagePlugins.DtbPlugins.DtbPlugin(),
            new ImagePlugins.DtbPlugins.DtsPlugin()
        };

        public static readonly Base.CompressorPlugin[] Compressors = new Base.CompressorPlugin[]
        {
            new GzipCompressorPlugin(),
            new Bz2CompressorPlugin(),
            new Lz4CompressorPlugin(),
            new LzmaCompressorPlugin(),
            new LzoCompressorPlugin(),
            new XzCompressorPlugin(),
            new ZStdCompressorPlugin()
        };

        public static readonly ArchivePlugin[] Archives = new ArchivePlugin[]
        {
            new ZipArchivePlugin(),
            new TarArchivePlugin()
        };
    }
}
