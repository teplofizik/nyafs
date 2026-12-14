using NyaFs.Filesystem.Universal;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NyaIO.Data;

namespace NyaFs.Filesystem.Ext2
{
    public class Ext2FsReader : Ext2FsBase, Universal.IFilesystemReader, Universal.IRootFsInfo, Universal.IRootXattrs
    {
        public Ext2FsReader(byte[] Data) : base(Data) { }

        public Ext2FsReader(IRandomAccessStore Store) : base(Store) { }

        public Ext2FsReader(string Filename) : this(System.IO.File.ReadAllBytes(Filename)) { }

        private uint GetNodeSize(Types.ExtINode N)
        {
            switch(N.NodeType)
            {
                case Types.ExtINodeType.REG:
                case Types.ExtINodeType.LINK:
                    return N.SizeLo;
                default:
                    return 0;
            }
        }

        /// <summary>
        /// Read file by path
        /// </summary>
        /// <param name="Path">Path to file</param>
        /// <returns>Content of file or null if file is not exists</returns>
        public byte[] Read(string Path)
        {
            var Node = GetINodeByPath(Path);

            if (Node != null)
            {
                if (Node.NodeType == Types.ExtINodeType.REG)
                    return GetINodeContent(Node);
                else
                    return null;
            }
            else
                return null;
        }

        /// <summary>
        /// Read device information
        /// </summary>
        /// <param name="Path">Path to device</param>
        /// <returns>Device numbers (major/minor)</returns>
        public Universal.Types.DeviceInfo ReadDevice(string Path)
        {
            var Node = GetINodeByPath(Path);

            if (Node != null)
            {
                if ((Node.NodeType == Types.ExtINodeType.CHAR) || (Node.NodeType == Types.ExtINodeType.BLOCK))
                {
                    var Raw = Node.Block[0];
                    // ext2/3/4 store device numbers with old_encode_dev: (major << 8) | minor
                    var Major = (Raw >> 8) & 0xFFF;
                    var Minor = Raw & 0xFF;
                    return new Universal.Types.DeviceInfo(Major, Minor); // TODO
                }
                else
                    return null;
            }
            else
                return null;
        }

        /// <summary>
        /// Read link content by path
        /// </summary>
        /// <param name="Path">Path to symlink</param>
        /// <returns>Link</returns>
        public string ReadLink(string Path)
        {
            var Node = GetINodeByPath(Path);

            if (Node != null)
            {
                if (Node.NodeType == Types.ExtINodeType.LINK)
                    return UTF8Encoding.UTF8.GetString(GetINodeContent(Node));
                else
                    return null;
            }
            else
                return null;
        }

        /// <summary>
        /// Read directory content
        /// </summary>
        /// <param name="Path">Path to directory</param>
        /// <returns>Array of entries</returns>
        public FilesystemEntry[] ReadDir(string Path)
        {
            var DirNode = GetINodeByPath(Path);

            if (DirNode != null)
            {
                var Res = new List<FilesystemEntry>();
                var Entries = GetDirEntries(DirNode);

                foreach(var E in Entries)
                {
                    if ((E.Name == ".") || (E.Name == "..")) continue;

                    var N = GetINode(E.INode);

                    var Entry = new Universal.FilesystemEntry(N.FsNodeType, Universal.Helper.FsHelper.CombinePath(Path, E.Name), N.UID, N.GID, N.Mode, GetNodeSize(N));
                    Entry.Modified = Universal.Helper.FsHelper.ConvertFromUnixTimestamp(N.MTime);
                    Entry.InodeId = N.Index;
                    Entry.LinkCount = N.LinksCount;
                    // ext4 stores the creation time in the inode extra area (i_crtime, 0x90);
                    // ext2/ext3 have no birth time.
                    if (INodeSize >= 0x94)
                    {
                        var ExtraIsize = N.GetUInt16(0x80);
                        var Crtime = N.GetUInt32(0x90);
                        if ((ExtraIsize >= 0x14) && (Crtime != 0))
                            Entry.Created = Universal.Helper.FsHelper.ConvertFromUnixTimestamp(Crtime);
                    }
                    var X = ParseXattrs(N);
                    if (X != null)
                        Entry.Xattrs = X;

                    Res.Add(Entry);
                }

                return Res.ToArray();
            }
            else
                return null;
        }

        private static string XattrPrefix(byte Index)
        {
            switch (Index)
            {
                case 1: return "user.";
                case 2: return "system.posix_acl_access";
                case 3: return "system.posix_acl_default";
                case 4: return "trusted.";
                case 6: return "security.";
                case 7: return "system.";
                default: return null;
            }
        }

        public Dictionary<string, byte[]> GetRootXattrs() => ParseXattrs(GetRootDir());

        /// <summary>
        /// ext4 EA-inode value (e_value_inum): the value is stored as file data of a
        /// separate inode, e_value_size is the value length.
        /// </summary>
        private byte[] ReadXattrInode(uint Inum, uint Size)
        {
            if (Size > Int32.MaxValue)
                return null;

            var N = GetINode(Inum);
            if (N == null)
                return null;

            var Data = GetINodeContent(N);
            if (Data == null)
                return null;

            int Len = Convert.ToInt32(Size);
            if (Data.Length == Len)
                return Data;

            var Res = new byte[Len];
            Array.Copy(Data, Res, Math.Min(Data.Length, Len));
            return Res;
        }

        private Dictionary<string, byte[]> ParseXattrs(Types.ExtINode N)
        {
            Dictionary<string, byte[]> Res = null;
            ParseInlineXattrs(N, ref Res);
            ParseBlockXattrs(N, ref Res);
            return Res;
        }

        /// <summary>
        /// Inline (ibody) xattrs: header at 0x80 + i_extra_isize, entries after
        /// the 4-byte magic, values addressed relative to the first entry.
        /// </summary>
        private void ParseInlineXattrs(Types.ExtINode N, ref Dictionary<string, byte[]> Res)
        {
            if (INodeSize <= 0xA2)
                return;

            int ExtraIsize = Convert.ToInt32(N.GetUInt16(0x80));
            int HeaderOff = 0x80 + ExtraIsize;
            int End = Convert.ToInt32(INodeSize);

            if ((ExtraIsize < 4) || (HeaderOff + 4 > End))
                return;

            if (N.GetUInt32(HeaderOff) != 0xEA020000)
                return;

            int First = HeaderOff + 4;
            int Off = First;

            while (Off + 16 <= End)
            {
                if (N.GetUInt32(Off) == 0)
                    break;

                int NameLen = N.GetByte(Off);
                int Index = N.GetByte(Off + 1);
                int ValueOff = Convert.ToInt32(N.GetUInt16(Off + 2));
                uint ValueInum = N.GetUInt32(Off + 4);
                uint ValueSize = N.GetUInt32(Off + 8);

                var Prefix = XattrPrefix((byte)Index);
                bool InlineData = IsInlineINode(N) && (Index == 7) && (NameLen == 4) &&
                    (N.GetByte(Off + 16) == (byte)'d') && (N.GetByte(Off + 17) == (byte)'a') &&
                    (N.GetByte(Off + 18) == (byte)'t') && (N.GetByte(Off + 19) == (byte)'a');

                if (!InlineData && (Prefix != null) && (NameLen >= 0) && (Off + 16 + NameLen <= End))
                {
                    byte[] Value = null;
                    if (ValueInum != 0)
                        Value = ReadXattrInode(ValueInum, ValueSize);
                    else if (ValueSize <= (uint)End)
                    {
                        int ValuePos = First + ValueOff;
                        if ((ValuePos >= First) && (ValuePos + Convert.ToInt32(ValueSize) <= End))
                            Value = N.GetBytes(ValuePos, Convert.ToInt32(ValueSize));
                    }

                    if (Value != null)
                    {
                        var Name = N.GetBytes(Off + 16, NameLen);
                        (Res ?? (Res = new Dictionary<string, byte[]>()))[Prefix + UTF8Encoding.UTF8.GetString(Name)] = Value;
                    }
                }

                if (NameLen == 0)
                    break;

                Off += 16 + ((NameLen + 3) & ~3);
            }
        }

        private void ParseBlockXattrs(Types.ExtINode N, ref Dictionary<string, byte[]> Res)
        {
            if (N.FileAcl == 0)
                return;

            long Base = (long)N.FileAcl * Superblock.BlockSize;
            if (ReadUInt32(Base) != 0xEA020000)
                return;

            int Off = 32;

            while (Off + 16 <= Superblock.BlockSize)
            {
                if (ReadUInt32(Base + Off) == 0)
                    break;

                int NameLen = ReadByte(Base + Off);
                int Index = ReadByte(Base + Off + 1);
                int ValueOff = ReadUInt16(Base + Off + 2);
                uint ValueInum = ReadUInt32(Base + Off + 4);
                uint ValueSize = ReadUInt32(Base + Off + 8);

                var Prefix = XattrPrefix((byte)Index);
                if ((Prefix != null) && (NameLen >= 0))
                {
                    byte[] Value = null;
                    if (ValueInum != 0)
                        Value = ReadXattrInode(ValueInum, ValueSize);
                    else if ((ValueSize < Superblock.BlockSize) && (ValueOff + ValueSize <= Superblock.BlockSize))
                        Value = ReadArray(Base + ValueOff, (int)ValueSize);

                    if (Value != null)
                    {
                        var Name = ReadArray(Base + Off + 16, NameLen);
                        (Res ?? (Res = new Dictionary<string, byte[]>()))[Prefix + UTF8Encoding.UTF8.GetString(Name)] = Value;
                    }
                }

                if (NameLen == 0)
                    break;

                Off += 16 + (((NameLen + 3) & ~3));
            }
        }

        internal Types.ExtINode GetINodeByPath(string Path)
        {
            if ((Path == ".") || (Path == "/")) return GetRootDir();
            if (Path.Length == 0)
                throw new ArgumentException($"{Path} is empty");

            if (Path[0] == '/') Path = Path.Substring(1);

            var Parts = Path.Split('/');

            var Entries = GetDirEntries(GetRootDir());

            for (int i = 0; i < Parts.Length; i++)
            {
                var P = Parts[i];

                bool Found = false;
                foreach (var I in Entries)
                {
                    if (I.Name == P)
                    {
                        var N = GetINode(I.INode);
                        if (i == Parts.Length - 1)
                            return N;

                        if (N.NodeType == Types.ExtINodeType.DIR)
                        {
                            Entries = GetDirEntries(N);
                            Found = true;
                            break;
                        }
                        else
                            return null;
                    }
                }
                if (!Found)
                    return null;
            }

            return null;
        }


        public void Dump()
        {
            var BG = GetBlockGroup(0);

            Console.WriteLine($"          Block size: 0x{Superblock.BlockSize:x04}");
            Console.WriteLine($"         INode count: {Superblock.INodesCount}");

            Console.WriteLine($"    INode table size: {Superblock.INodesCount * Superblock.BlockSize / 1024} kB");
            Console.WriteLine($"         Free inodes: {BG.FreeINodesCountLo}");
        }

        internal Types.ExtDirectoryEntry[] GetDirEntries(Types.ExtINode Dir)
        {
            if (Dir.NodeType != Types.ExtINodeType.DIR) throw new ArgumentException("Cannot read dir entries from non-dir INode");

            // Inline directories do not have block content: i_block starts with the `..` inode
            // number and the dirents follow it, possibly continuing in the inode-body xattr.
            if (IsInlineINode(Dir))
                return GetInlineDirEntries(Dir);

            var DirContent = GetINodeContent(Dir);
            List<Types.ExtDirectoryEntry> Entries = new List<Types.ExtDirectoryEntry>();
            int BlockSize = Convert.ToInt32(Superblock.BlockSize);

            // Hashed directories (dir_index): block 0 is a dx_root index, so a linear walk would
            // return the index metadata as garbage names. Follow the htree instead.
            if ((Dir.Flags & EXT4_INDEX_FL) != 0)
            {
                var Indexed = TryGetIndexedDirEntries(Dir, DirContent, BlockSize);
                if (Indexed != null)
                    return Indexed.OrderBy(E => E.Name).ToArray();
            }

            // Walk block by block: with metadata_csum every directory block ends with a 12-byte
            // ext4_dir_entry_tail whose first dword is 0, so a linear scan would stop after the
            // first block of a multi-block directory.
            for (int BlockStart = 0; BlockStart < DirContent.Length; BlockStart += BlockSize)
            {
                int BlockEnd = Math.Min(BlockStart + BlockSize, DirContent.Length);
                int Offset = BlockStart;

                while (Offset + 8 <= BlockEnd)
                {
                    var Entry = new Types.ExtDirectoryEntry(DirContent, Offset);
                    if (Entry.INode == 0)
                        break; // dirent tail / unused rest of this block

                    Entries.Add(Entry);

                    var Step = Entry.RecordLength;
                    if ((Step < 8) || (Offset + Step > BlockEnd))
                        break;

                    Offset += Convert.ToInt32(Step);
                }
            }

            return Entries.OrderBy(E => E.Name).ToArray();
        }

        /// <summary>
        /// EXT4_INDEX_FL: the directory has hashed indexes and block 0 is a `dx_root`.
        /// </summary>
        const uint EXT4_INDEX_FL = 0x1000;

        private static int DirU16(byte[] Data, int Offset) => Data[Offset] | (Data[Offset + 1] << 8);

        private static uint DirU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        /// <summary>
        /// Enumerate a hashed directory through its dx index (root, optional dx_node levels and
        /// leaf blocks). Returns null when the root does not look like a valid dx_root, so the
        /// caller can fall back to a plain linear scan. The hash values are not needed for
        /// enumeration: every leaf is visited in index order.
        /// </summary>
        private Types.ExtDirectoryEntry[] TryGetIndexedDirEntries(Types.ExtINode Dir, byte[] Content, int BlockSize)
        {
            int Blocks = Content.Length / BlockSize;
            if (Blocks < 2)
                return null;

            byte[] GetBlock(int Index)
            {
                if ((Index < 0) || (Index >= Blocks))
                    return null;

                var Res = new byte[BlockSize];
                Array.Copy(Content, Index * BlockSize, Res, 0, BlockSize);
                return Res;
            }

            var Root = GetBlock(0);
            if (Root == null)
                return null;

            // struct dx_root: "." (rec_len 12), ".." (rec_len blocksize-12), struct dx_root_info.
            if ((Root[6] != 1) || (Root[8] != (byte)'.'))
                return null;
            if (DirU16(Root, 4) != 12)
                return null;
            if ((Root[18] != 2) || (Root[20] != (byte)'.') || (Root[21] != (byte)'.'))
                return null;
            if (DirU16(Root, 16) != BlockSize - 12)
                return null;

            if (DirU32(Root, 24) != 0)
                return null; // dx_root_info.reserved_zero

            int InfoLength = Root[29];
            if ((InfoLength < 8) || (24 + InfoLength + 8 > BlockSize))
                return null;

            int Levels = Root[30];
            if (Levels > 4)
                return null;

            uint Parent = DirU32(Root, 12);

            var Entries = new List<Types.ExtDirectoryEntry>();
            var Visited = new HashSet<int>();

            if (!WalkDxBlock(Root, 24 + InfoLength, Levels, GetBlock, Blocks, Entries, Visited, 0))
                return null;

            Entries.Add(new Types.ExtDirectoryEntry(Dir.Index, Types.ExtINodeType.DIR, "."));
            Entries.Add(new Types.ExtDirectoryEntry(Parent, Types.ExtINodeType.DIR, ".."));
            return Entries.ToArray();
        }

        /// <summary>
        /// One index block: dx_countlimit at <paramref name="CountOffset"/>, then one dx_entry per
        /// child. Entry 0's hash field is the countlimit, its block field the first child.
        /// </summary>
        private bool WalkDxBlock(byte[] Block, int CountOffset, int Levels, Func<int, byte[]> GetBlock,
            int Blocks, List<Types.ExtDirectoryEntry> Out, HashSet<int> Visited, int Depth)
        {
            if (Depth > 4)
                return false;
            if (CountOffset + 8 > Block.Length)
                return false;

            int Limit = DirU16(Block, CountOffset);
            int Count = DirU16(Block, CountOffset + 2);

            if ((Count <= 0) || (Count > Limit))
                return false;
            if (CountOffset + Limit * 8 + 8 > Block.Length)
                return false;

            for (int i = 0; i < Count; i++)
            {
                int Child = Convert.ToInt32(DirU32(Block, CountOffset + i * 8 + 4));
                if ((Child < 0) || (Child >= Blocks))
                    return false;

                if (!Visited.Add(Child))
                    return false;

                var Data = GetBlock(Child);
                if (Data == null)
                    return false;

                if (Levels == 0)
                    ReadIndexedLeaf(Data, Out);
                else if (!WalkDxBlock(Data, 8, Levels - 1, GetBlock, Blocks, Out, Visited, Depth + 1))
                    return false;
            }

            return true;
        }

        /// <summary>
        /// A leaf block of an indexed directory: plain dirents up to the ext4_dir_entry_tail.
        /// </summary>
        private static void ReadIndexedLeaf(byte[] Block, List<Types.ExtDirectoryEntry> Out)
        {
            int Offset = 0;

            while (Offset + 8 <= Block.Length)
            {
                var Entry = new Types.ExtDirectoryEntry(Block, Offset);
                if (Entry.INode == 0)
                    break;

                int RecordLength = Convert.ToInt32(Entry.RecordLength);
                int NameLength = Convert.ToInt32(Entry.NameLength);

                if ((RecordLength < 8) || (Offset + RecordLength > Block.Length) || (8 + NameLength > RecordLength))
                    break;

                Out.Add(Entry);
                Offset += RecordLength;
            }
        }

        /// <summary>
        /// Entries of an inline directory. i_block starts with the parent inode number (the
        /// target of `..`), the dirents follow at offset 4 and never cross the 60-byte
        /// boundary: the remainder (if the directory grew) lives in the inode-body
        /// `system.data` value as an independent second area. `.` and `..` are not stored and
        /// are synthesized here, like ext4 does.
        /// </summary>
        private Types.ExtDirectoryEntry[] GetInlineDirEntries(Types.ExtINode Dir)
        {
            var Content = GetINodeContent(Dir);
            var Entries = new List<Types.ExtDirectoryEntry>();

            uint Parent = (Content.Length >= 4)
                ? (uint)(Content[0] | (Content[1] << 8) | (Content[2] << 16) | (Content[3] << 24))
                : 0;

            Entries.Add(new Types.ExtDirectoryEntry(Dir.Index, Types.ExtINodeType.DIR, "."));
            Entries.Add(new Types.ExtDirectoryEntry(Parent, Types.ExtINodeType.DIR, ".."));

            ReadInlineDirArea(Content, INLINE_DOTDOT_SIZE, Math.Min(INLINE_DATA_SIZE, Content.Length), Entries);

            if (Content.Length > INLINE_DATA_SIZE)
                ReadInlineDirArea(Content, INLINE_DATA_SIZE, Content.Length, Entries);

            return Entries.OrderBy(E => E.Name).ToArray();
        }

        /// <summary>
        /// Read the dirents of one inline directory area (the i_block part or the xattr part).
        /// </summary>
        private static void ReadInlineDirArea(byte[] Content, int Start, int End, List<Types.ExtDirectoryEntry> Entries)
        {
            int Offset = Start;

            while (Offset + 8 <= End)
            {
                var Entry = new Types.ExtDirectoryEntry(Content, Offset);
                if (Entry.INode == 0)
                    break; // free space of this area

                Entries.Add(Entry);

                var Step = Entry.RecordLength;
                if ((Step < 8) || (Offset + Step > End))
                    break;

                Offset += Convert.ToInt32(Step);
            }
        }

        internal Types.ExtINode GetRootDir()
        {
            // ext2/3/4 always have the root directory in inode 2. Check it first: scanning the
            // inode table of a large volume (100k+ inodes with flex_bg) is needlessly slow and
            // would walk lazily-initialized inode tables of unused groups.
            var Root = GetINode(2);
            if (Root.NodeType == Types.ExtINodeType.DIR)
                return Root;

            for (uint i = 1; i < Superblock.INodesCount; i++)
            {
                var N = GetINode(i);

                if (N.NodeType == Types.ExtINodeType.DIR)
                    return N;
            }
            return null;
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            var N = GetRootDir();
            if (N == null)
            {
                User = Group = Mode = 0;
                return false;
            }

            User = N.UID;
            Group = N.GID;
            Mode = N.Mode & 0xFFF;
            return true;
        }
    }
}

