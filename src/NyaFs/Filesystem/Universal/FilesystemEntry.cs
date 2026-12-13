using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.Filesystem.Universal
{
    public class FilesystemEntry
    {
        public readonly Types.FilesystemItemType NodeType;
        public readonly string Path;
        public readonly uint User;
        public readonly uint Group;
        public readonly uint Mode;
        public readonly uint Size;

        public readonly string ShortName;

        /// <summary>Extended attributes (full name -> raw value), or null when not reported.</summary>
        public Dictionary<string, byte[]> Xattrs;

        /// <summary>
        /// Creation (birth) time reported by the filesystem, or <see cref="DateTime.MinValue"/>
        /// when the format does not store one. Readers that only have a change time (for example
        /// ext2/3/4 ctime) leave this at the default so writers can derive it themselves.
        /// </summary>
        public DateTime Created = DateTime.MinValue;

        /// <summary>
        /// Last modification time reported by the filesystem, or <see cref="DateTime.MinValue"/>
        /// when the format does not store one.
        /// </summary>
        public DateTime Modified = DateTime.MinValue;

        /// <summary>
        /// On-disk inode identity (inode/CNID number), or <c>null</c> when the format does not
        /// report one. Two names that resolve to the same <see cref="InodeId"/> with a
        /// <see cref="LinkCount"/> greater than one are hard links of a single file.
        /// </summary>
        public ulong? InodeId;

        /// <summary>
        /// On-disk link count of the inode. <c>1</c> (the default) means "a single name" and
        /// <c>0</c> means "not reported" (treated like one); anything greater than one means the
        /// inode is referenced by that many directory entries.
        /// </summary>
        public uint LinkCount = 1;

        public FilesystemEntry(Types.FilesystemItemType NodeType, string Path, uint User, uint Group, uint Mode, uint Size)
        {
            this.NodeType = NodeType;
            this.Path = Path;
            this.User = User;
            this.Group = Group;
            this.Mode = Mode;
            this.Size = Size;

            var Idx = Path.LastIndexOf('/');
            ShortName = (Idx > 0) ? Path.Substring(Idx + 1) : Path;
        }

        public override string ToString() => $"{StrNodeType} {Path} {User}:{Group} {Helper.FsHelper.ConvertModeToString(Mode)} {Size} bytes";

        public UInt32 HexMode => Mode & 0xFFFU;

        private string StrNodeType
        {
            get
            {
                switch(NodeType)
                {
                    case Types.FilesystemItemType.Fifo: return "FIFO";
                    case Types.FilesystemItemType.Character: return "CHAR";
                    case Types.FilesystemItemType.Block: return "BLK ";
                    case Types.FilesystemItemType.Directory: return "DIR ";
                    case Types.FilesystemItemType.SymLink: return "LINK";
                    case Types.FilesystemItemType.File: return "FILE";
                    case Types.FilesystemItemType.Socket: return "SOCK";
                    case Types.FilesystemItemType.Unknown:
                    default:
                        return "----";
                }
            }
        }
    }
}
