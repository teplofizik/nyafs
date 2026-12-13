using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;

namespace NyaFs.ImageFormat.Plugins.ImagePlugins.FilesystemPlugins
{
    /// <summary>HFS+ / HFSX (Mac OS Extended) volume reader and writer.</summary>
    class HfsPlusFilesystemPlugin : Base.FilesystemPlugin
    {
        private const long DefaultMinimumSize = 32L * 1024 * 1024;
        private const long MaximumSize = 2L * 1024 * 1024 * 1024;
        private const int MaxInlineXattr = 3700;

        public HfsPlusFilesystemPlugin() : base("fs.hfsplus", "hfsplus", true, true, false)
        {
        }

        public override string DisplayName => "HFS+ (Mac OS Extended)";

        public override NyaFs.ImageFormat.Types.FsType FsType => NyaFs.ImageFormat.Types.FsType.HfsPlus;

        public override string[] Aliases => new[] { "hfs+", "macos-extended", "hfsx" };

        public override Base.FilesystemOption[] Options => new[]
        {
            new Base.FilesystemOption("name", Base.FilesystemOptionType.String, "NYAHFSPLUS",
                "Volume name (up to 255 UTF-16 units)"),
            new Base.FilesystemOption("case-sensitive", Base.FilesystemOptionType.Bool, "false",
                "Write an HFSX volume (case sensitive, signature HX)")
        };

        public override bool DetectFilesystem(ImageData Image) =>
            Filesystem.Hfs.HfsPlusReader.IsHfsPlus(Image.Raw);

        public override Elements.Fs.Reader.Reader GetFilesystemReader(byte[] Data) =>
            new Elements.Fs.Reader.BaseFsReader(Types.FsType.HfsPlus,
                new Filesystem.Hfs.HfsPlusReader(Data));

        public override Elements.Fs.Writer.Writer GetFilesystemWriter(LinuxFilesystem Fs)
        {
            string Name = Fs.GetFilesystemOption("hfsplus", "name", "NYAHFSPLUS");
            bool CaseSensitive = IsTrue(Fs.GetFilesystemOption("hfsplus", "case-sensitive", "false"));
            long Size = (Fs.FsSize > 0) ? Fs.FsSize : DefaultSize(Fs);
            return new Elements.Fs.Writer.BaseFsWriter(
                new Filesystem.Hfs.HfsPlusFsBuilder(Size, Name, CaseSensitive));
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            string Name = Fs.GetFilesystemOption("hfsplus", "name", "NYAHFSPLUS") ?? "NYAHFSPLUS";
            if (!Filesystem.Hfs.HfsPlusUnicode.IsValidName(Name, out string NameError))
            {
                Log.Error(0, "HFS+ volume name is invalid: " + NameError);
                return false;
            }

            long Size = (Fs.FsSize > 0) ? Fs.FsSize : DefaultSize(Fs);
            if (Size < 1024 * 1024)
            {
                Log.Error(0, "HFS+ volume is too small (at least 1 MiB is required)");
                return false;
            }
            if (Size > MaximumSize)
            {
                Log.Error(0, $"HFS+ volume is limited to {MaximumSize} bytes");
                return false;
            }

            bool CaseSensitive = IsTrue(Fs.GetFilesystemOption("hfsplus", "case-sensitive", "false"));
            string Error = null;
            CheckDirectory(Fs.Fs.Root, CaseSensitive, ref Error);

            if (Error != null)
            {
                Log.Error(0, Error);
                return false;
            }

            return true;
        }

        private static void CheckDirectory(Filesystem.Universal.Items.Dir Dir,
            bool CaseSensitive, ref string Error)
        {
            if (Error != null)
                return;

            var Names = new List<string>();
            foreach (var Item in Dir.Items)
            {
                if (Error != null)
                    return;

                if ((Item.ItemType == FilesystemItemType.Unknown) ||
                    (Item.ItemType == FilesystemItemType.HardLink))
                {
                    Error = $"HFS+ has no entry for '{Item.Filename}'";
                    return;
                }

                string Short = Item.ShortFilename;
                if (!Filesystem.Hfs.HfsPlusUnicode.IsValidName(Short, out string NameError))
                {
                    Error = $"name '{Short}' cannot be stored in HFS+: {NameError}";
                    return;
                }

                // HFS+ hard links are indirect-node files: directories can never be linked.
                if ((Item.ItemType == FilesystemItemType.Directory) && Item.HardlinkId.HasValue)
                {
                    Error = $"directory '{Short}' cannot be hard linked on HFS+";
                    return;
                }

                foreach (var Existing in Names)
                {
                    if (Filesystem.Hfs.HfsPlusUnicode.Compare(Existing, Short, CaseSensitive) == 0)
                    {
                        Error = $"HFS+ duplicate name '{Short}' in one directory" +
                            (CaseSensitive ? "" : " (case insensitive volume)");
                        return;
                    }
                }
                Names.Add(Short);

                foreach (var Xattr in Item.Xattrs)
                {
                    if (string.IsNullOrEmpty(Xattr.Key) ||
                        (Xattr.Key.Length > Filesystem.Hfs.HfsPlusUnicode.MaxAttrNameLength))
                    {
                        Error = $"xattr name '{Xattr.Key}' is too long for HFS+ (max " +
                            $"{Filesystem.Hfs.HfsPlusUnicode.MaxAttrNameLength} UTF-16 units)";
                        return;
                    }
                    if ((Xattr.Value != null) && (Xattr.Value.Length > MaxInlineXattr))
                    {
                        Error = $"xattr '{Xattr.Key}' on '{Short}' is {Xattr.Value.Length} bytes; " +
                            $"inline HFS+ attributes are limited to {MaxInlineXattr} bytes";
                        return;
                    }
                }

                if (Item is Filesystem.Universal.Items.Char CharItem)
                {
                    if ((CharItem.Major > 0xFF) || (CharItem.Minor > 0xFFFFFF))
                    {
                        Error = $"device '{Short}' numbers are too large for HFS+";
                        return;
                    }
                }
                else if (Item is Filesystem.Universal.Items.Block BlockItem)
                {
                    if ((BlockItem.Major > 0xFF) || (BlockItem.Minor > 0xFFFFFF))
                    {
                        Error = $"device '{Short}' numbers are too large for HFS+";
                        return;
                    }
                }

                if (Item is Filesystem.Universal.Items.Dir SubDir)
                    CheckDirectory(SubDir, CaseSensitive, ref Error);
            }
        }

        private static bool IsTrue(string Value) =>
            string.Equals(Value, "true", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Value, "1", StringComparison.OrdinalIgnoreCase);

        private static long DefaultSize(LinuxFilesystem Fs)
        {
            long Content = Fs.GetContentSize();
            long Size = Content + 1024L * 1024;
            if (Size < DefaultMinimumSize)
                Size = DefaultMinimumSize;

            return (Size + 0xFFF) & ~0xFFFL;
        }
    }
}
