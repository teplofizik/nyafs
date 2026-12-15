using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace NyaFs.ImageFormat.Elements.Fs
{

    public class LinuxFilesystem
    {
        public Filesystem.Universal.Filesystem Fs = new Filesystem.Universal.Filesystem();

        /// <summary>Canonical format reported by the loaded filesystem plugin (may be external).</summary>
        public string FilesystemFormat;

        private Filesystem.Universal.Identity.FsIdentityDatabase IdentityDatabase;

        /// <summary>
        /// User/group view backed by /etc/passwd and /etc/group of this filesystem.
        /// Lazy-loaded; it is not part of the filesystem format.
        /// </summary>
        public Filesystem.Universal.Identity.FsIdentityDatabase Identities
        {
            get
            {
                if (IdentityDatabase == null)
                    IdentityDatabase = new Filesystem.Universal.Identity.FsIdentityDatabase(Fs);

                return IdentityDatabase;
            }
        }

        public void ResetIdentityDatabase() => IdentityDatabase = null;

        private readonly Dictionary<string, string> PluginOptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public void SetFilesystemOption(string Format, string Name, string Value) =>
            PluginOptions[Format + "." + Name] = Value;

        public string GetFilesystemOption(string Format, string Name, string DefaultValue = null) =>
            PluginOptions.TryGetValue(Format + "." + Name, out string Value) ? Value : DefaultValue;

        /// <summary>
        /// Filesystem type
        /// </summary>
        public Filesystem.SquashFs.Types.SqCompressionType SquashFsCompression = Filesystem.SquashFs.Types.SqCompressionType.Gzip;

        /// <summary>Data block size used when writing SquashFS (power of two, 4 KiB..1 MiB).</summary>
        public uint SquashFsBlockSize = 0x20000;

        /// <summary>Write SquashFS with big-endian field encoding (4.0).</summary>
        public bool SquashFsBigEndian = false;

        /// <summary>SquashFS on-disk major version to preserve when writing (0/4 = 4.0, 2 or 3 = legacy).</summary>
        public int SquashFsVersion = 0;

        /// <summary>Write CramFS with big-endian field encoding.</summary>
        public bool CramFsBigEndian = false;

        /// <summary>Use 16-byte CramFS inodes (TVIP/U-Boot variant).</summary>
        public bool CramFsWideInodes = false;

        public bool EroFsFragments = false;
        public bool EroFsTailFragments = false;
        public bool EroFsSharedXattrs = false;
        public int EroFsCompressionLevel = 10;
        public readonly List<string> EroFsXattrPrefixes = new List<string>();

        /// <summary>El Torito boot image path inside the ISO tree (iso9660).</summary>
        public string IsoBootImage;

        /// <summary>El Torito boot load size in 512-byte sectors (0 = auto).</summary>
        public int IsoBootLoadSectors = 0;

        public ushort IsoBootLoadSegment = 0;
        public byte IsoBootMediaType = 0;
        public byte IsoBootSystemType = 0;
        public string IsoBootIdentifier = "NYAFS";

        /// <summary>Write UDF with a virtual allocation table (VAT).</summary>
        public bool UdfVat = false;

        /// <summary>JFFS2 data compression mode.</summary>
        public Filesystem.Jffs2.Jffs2Compression Jffs2Compression = Filesystem.Jffs2.Jffs2Compression.None;

        /// <summary>JFFS2 max data node/page size.</summary>
        public int Jffs2PageSize = 4096;

        /// <summary>JFFS2 erase-block size used for image padding.</summary>
        public int Jffs2EraseBlockSize = 0x10000;

        /// <summary>JFFS (v1) max data node size.</summary>
        public int JffsPageSize = 4096;

        /// <summary>JFFS (v1) erase-block size used for image padding.</summary>
        public int JffsEraseBlockSize = 0x10000;

        /// <summary>Write UDF with a sparable partition map.</summary>
        public bool UdfSparable = false;

        /// <summary>
        /// Compression for regular file data nodes when writing a UBIFS image.
        /// </summary>
        public Filesystem.UbiFs.Ubifs.UbifsCompression UbiFsCompression = Filesystem.UbiFs.Ubifs.UbifsCompression.None;

        /// <summary>Write a raw UBIFS volume instead of a UBI container.</summary>
        public bool UbiFsRaw = false;

        /// <summary>
        /// Compression for regular file data when writing an F2FS image (None disables it).
        /// </summary>
        public Filesystem.F2fs.F2fsCompression F2fsCompression = Filesystem.F2fs.F2fsCompression.None;

        /// <summary>log2 of the F2FS compression cluster size in blocks (2 = 16 KiB ... 8 = 1 MiB).</summary>
        public int F2fsCompressionClusterLog = 2;

        /// <summary>
        /// Target FAT type when writing a FAT image: 0 = auto (by size), 12 / 16 / 32.
        /// </summary>
        public int FatType = 0;

        /// <summary>
        /// Filesystem type
        /// </summary>
        public Types.FsType FilesystemType = Types.FsType.Unknown;

        /// <summary>
        /// Total filesystem size in bytes (e.g. block_size * block_count for MCU filesystems),
        /// or 0 if unknown. Used as the target size when writing back.
        /// </summary>
        public long FsSize = 0;

        /// <summary>
        /// False when the reader had to skip data it could not decode (for example an
        /// unknown JFFS2 compression id). Writers should not silently rebuild such an image.
        /// </summary>
        public bool ReadComplete = true;

        /// <summary>
        /// Image information, arch or supported os
        /// </summary>
        public Types.ImageInfo Info = new Types.ImageInfo();

        /// <summary>
        /// Is image loaded?
        /// </summary>
        public bool Loaded => Fs.Loaded || (FilesystemType != Types.FsType.Unknown);

        public void Dump() => Fs.Dump();

        public Dir GetDirectory(string Path) => Fs.GetDirectory(Path);

        public Dir GetParentDirectory(string Path) => Fs.GetParentDirectory(Path);

        public bool Exists(string Path) => Fs.Exists(Path);

        public FilesystemItem GetElement(string Path) => Fs.GetElement(Path);

        /// <summary>
        /// Delete specified element from filesystem
        /// </summary>
        /// <param name="Path">Path to delete</param>
        public void Delete(string Path) => Fs.Delete(Path);

        /// <summary>
        /// Calculate total amount of data over all files on filesystem (only content of regular files + text of symlinks)
        /// </summary>
        /// <returns>Total amount of data in filesystem</returns>
        public long GetContentSize() => GetDirSize(Fs.Root);

        /// <summary>
        /// Search filesystem items in dir by path with mask
        /// </summary>
        /// <param name="Dir">Directory for search</param>
        /// <param name="Mask">Search mask</param>
        /// <returns></returns>
        public string[] Search(Dir Dir, string Mask)
        {
            string pattern = "^" + Regex.Escape(Mask).Replace("\\*", ".*") + "$";

            return Search(Dir, I => Regex.IsMatch(I.Filename, pattern));
        }

        /// <summary>
        /// Search filesystem items by path with mask
        /// </summary>
        /// <param name="Mask"></param>
        /// <returns></returns>
        public string[] Search(string Mask) => Search(Fs.Root, Mask);

        /// <summary>
        /// Search elements by path
        /// </summary>
        /// <param name="Dir">Directory for search</param>
        /// <param name="Condition"></param>
        /// <returns></returns>
        public string[] Search(Dir Dir, Func<FilesystemItem,bool> Condition)
        {
            var Res = new List<string>();

            foreach (var I in Dir.Items)
            {
                switch (I.ItemType)
                {
                    case Filesystem.Universal.Types.FilesystemItemType.File:
                    case Filesystem.Universal.Types.FilesystemItemType.SymLink:
                        if (Condition(I))
                            Res.Add(I.Filename);
                        break;
                    case Filesystem.Universal.Types.FilesystemItemType.Directory:
                        if (Condition(I))
                            Res.Add(I.Filename);
                        else
                            Res.AddRange(Search(I as Dir, Condition));
                        break;
                }
            }

            return Res.ToArray();
        }

        /// <summary>
        /// Calculate total amount of data over all files in directory (only content of regular files + text of symlinks)
        /// </summary>
        /// <param name="Dir">Directory to calc sum of files size</param>
        /// <returns>Total amount of data in deirectory</returns>
        private long GetDirSize(Dir Dir)
        {
            long Res = 0;

            foreach (var I in Dir.Items)
            {
                switch(I.ItemType)
                {
                    case Filesystem.Universal.Types.FilesystemItemType.File:
                    case Filesystem.Universal.Types.FilesystemItemType.SymLink:
                        Res += I.Size;
                        break;
                    case Filesystem.Universal.Types.FilesystemItemType.Directory:
                        Res += GetDirSize(I as Dir);
                        break;
                }
            }

            return Res;
        }
    }
}
