using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.Filesystem.Jfs
{
    /// <summary>
    /// Read-only IBM JFS/JFS2 reader.
    ///
    /// JFS stores all metadata as files: the aggregate inode map (AIM) is
    /// addressed by the fixed aggregate inode table (AIT), the fileset inode
    /// map is the data of aggregate inode 16, and directory contents live in a
    /// dtree B+-tree while file data is described by an xtree B+-tree.
    /// The on-disk format is little-endian.
    /// </summary>
    public sealed class JfsReader : IFilesystemReader, IDirectoryIdentity, IRootFsInfo, IRootXattrs
    {
        private const int SuperblockOffset = 0x8000;
        private const int PageSize = 4096;
        private const int DinodeSize = 512;
        private const int InodeUnionOffset = 128;
        private const int BtreeRootOffset = InodeUnionOffset + 96; // di_xtroot / di_dtroot
        private const int InlineDataOffset = InodeUnionOffset + 128; // di_inline_all
        private const int InlineDataSize = 256;
        private const int InlineEaOffset = InodeUnionOffset + 256;   // di_inlineea
        private const int InlineEaSize = 128;
        private const int DtRootSize = 288;
        private const int DtSlotSize = 32;
        private const int DtRootSlots = 9;
        private const int DtEntryStart = 1;
        private const int StblInlineOffset = 24;
        private const int XtHeaderSize = 32;
        private const int XtEntryStart = 2;
        private const int IagInoExtOffset = 3072;
        private const int DinomapNbPerIExtOffset = 16;
        private const int RootInodeNumber = 2; // ROOT_I
        private const int FilesetInode = 16;   // FILESYSTEM_I
        private const int InosPerIag = 4096;
        private const int InosPerExtent = 32;

        // Superblock flags (jfs_filsys.h).
        private const uint JfsDirIndex = 0x00200000;

        // B+-tree page flags (jfs_btree.h).
        private const byte BtRoot = 0x01;
        private const byte BtLeaf = 0x02;
        private const byte BtInternal = 0x04;

        // xad flags (jfs_xtree.h).
        private const byte XadNotRecorded = 0x08;

        private sealed class Extent
        {
            public long Offset;
            public long Address;
            public long Length;
            public bool Unwritten;
        }

        private sealed class InodeInfo
        {
            public uint Number;
            public int Offset;
            public uint Mode;
            public uint Uid;
            public uint Gid;
            public uint Nlink;
            public ulong Size;
            public ulong Blocks;
            public uint NextIndex;
            public uint Atime;
            public uint Ctime;
            public uint Mtime;
            public uint Otime;
            public FilesystemItemType Type;
        }

        private sealed class DirEntryInfo
        {
            public string Name;
            public uint Inode;
        }

        private sealed class Node
        {
            public string Path;
            public string Name;
            public InodeInfo Inode;
            public FilesystemItemType Type;
            public readonly List<Node> Children = new List<Node>();
        }

        private readonly byte[] Data;
        private readonly uint BlockSize;
        private readonly int PageShift;
        private readonly bool DirIndex;
        private readonly long AitOffset;
        private readonly long AimOffset;

        private readonly Dictionary<uint, InodeInfo> InodeCache = new Dictionary<uint, InodeInfo>();
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);

        private byte[] FilesetImapData;
        private int FilesetNbPerIExt;
        private bool FilesetImapAvailable;
        private bool LoadingFallback;

        private readonly Node Root;

        public long VolumeBytes => Data.Length;

        public JfsReader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!IsJfs(this.Data))
                throw new InvalidOperationException("Not a JFS image");

            BlockSize = ReadLe32(SuperblockOffset + 0x10);
            DirIndex = (ReadLe32(SuperblockOffset + 0x24) & JfsDirIndex) != 0;

            if ((BlockSize < 512) || (BlockSize > PageSize) || ((BlockSize & (BlockSize - 1)) != 0))
                throw new InvalidOperationException("JFS: invalid block size");

            PageShift = Log2(PageSize / BlockSize);
            AimOffset = SuperblockOffset + PageSize;
            AitOffset = AimOffset + (long)PageSize * 2;

            var RootInode = ReadInode(RootInodeNumber);
            if ((RootInode == null) || (RootInode.Type != FilesystemItemType.Directory))
                throw new InvalidOperationException("JFS: cannot read root directory inode");

            Root = new Node { Path = "", Name = "", Inode = RootInode, Type = FilesystemItemType.Directory };
            Nodes[""] = Root;
            BuildDirectory(Root, RootInode, new HashSet<uint>());
        }

        public byte[] Read(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type == FilesystemItemType.Directory))
                return null;

            return ReadInodeData(Node.Inode);
        }

        public string ReadLink(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.SymLink))
                return null;

            var Bytes = ReadInodeData(Node.Inode);
            int End = Bytes.Length;
            while ((End > 0) && (Bytes[End - 1] == 0))
                End--;
            return Encoding.UTF8.GetString(Bytes, 0, End);
        }

        public DeviceInfo ReadDevice(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || ((Node.Type != FilesystemItemType.Block) && (Node.Type != FilesystemItemType.Character)))
                return null;

            uint Raw = Node.Inode.Offset + InlineDataOffset + 4 <= Data.Length
                ? ReadLe32(Node.Inode.Offset + InlineDataOffset)
                : 0;
            uint Major = (Raw & 0xFFF00) >> 8;
            uint Minor = (Raw & 0xFF) | ((Raw >> 12) & 0xFFF00);
            return new DeviceInfo(Major, Minor);
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.Directory))
                return Array.Empty<FilesystemEntry>();

            var Result = new List<FilesystemEntry>();
            foreach (var Child in Node.Children)
            {
                var H = Child.Inode;
                var Entry = new FilesystemEntry(
                    Child.Type,
                    Combine(Node.Path, Child.Name),
                    H?.Uid ?? 0,
                    H?.Gid ?? 0,
                    (uint)((H?.Mode ?? 0) & 0xFFF),
                    (Child.Type == FilesystemItemType.Directory) ? 0u : (uint)Math.Min(H?.Size ?? 0, UInt32.MaxValue))
                {
                    InodeId = H?.Number,
                    LinkCount = H?.Nlink ?? 0
                };
                if (H != null)
                {
                    if (H.Mtime != 0)
                        Entry.Modified = Universal.Helper.FsHelper.UnixSecondsToTime(H.Mtime);
                    if (H.Otime != 0)
                        Entry.Created = Universal.Helper.FsHelper.UnixSecondsToTime(H.Otime);

                    var Xattrs = ReadXattrs(H);
                    if (Xattrs.Count > 0)
                        Entry.Xattrs = Xattrs;
                }
                Result.Add(Entry);
            }
            return Result.ToArray();
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = Root.Inode?.Uid ?? 0;
            Group = Root.Inode?.Gid ?? 0;
            Mode = (uint)((Root.Inode?.Mode ?? 0x1ED) & 0xFFF);
            return Root.Inode != null;
        }

        public Dictionary<string, byte[]> GetRootXattrs()
        {
            var Result = ReadXattrs(Root.Inode);
            return (Result.Count > 0) ? Result : null;
        }

        private Dictionary<string, byte[]> ReadXattrs(InodeInfo Inode)
        {
            var Result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            int Dxd = Inode.Offset + 0x68;
            if (Dxd + 16 > Data.Length)
                return Result;

            byte Flag = Data[Dxd];
            uint Size = ReadLe32(Dxd + 4);
            ReadPxd(Data, Dxd + 8, out uint Length, out ulong Address);
            if ((Size == 0) || (Size > 0x10000))
                return Result;

            byte[] List;
            if ((Flag & 0x40) != 0) // DXD_INLINE
            {
                int Available = Math.Min((int)Size, InlineEaSize);
                List = new byte[Available];
                Array.Copy(Data, Inode.Offset + InlineEaOffset, List, 0, Available);
            }
            else if ((Flag & 0x20) != 0) // DXD_EXTENT
            {
                long Offset = (long)Address * BlockSize;
                int Available = (int)Math.Min(Size, Math.Min(Length * (ulong)BlockSize, (ulong)Int32.MaxValue));
                if ((Offset < 0) || (Offset >= Data.Length))
                    return Result;
                Available = Math.Min(Available, Data.Length - (int)Offset);
                if (Available <= 0)
                    return Result;
                List = new byte[Available];
                Array.Copy(Data, Offset, List, 0, Available);
            }
            else
                return Result;

            if (List.Length < 4)
                return Result;
            int Total = (int)Math.Min(ReadLe32(List, 0), (uint)List.Length);
            int Pos = 4;
            while (Pos + 5 <= Total)
            {
                int NameLen = List[Pos + 1];
                int ValueLen = ReadLe16(List, Pos + 2);
                int NameOff = Pos + 4;
                int ValueOff = NameOff + NameLen + 1;
                if ((NameLen == 0) || (ValueOff + ValueLen > Total))
                    break;

                string Name = Encoding.ASCII.GetString(List, NameOff, NameLen);
                if (Name.StartsWith("os2.", StringComparison.Ordinal))
                    Name = Name.Substring(4);

                var Value = new byte[ValueLen];
                Array.Copy(List, ValueOff, Value, 0, ValueLen);
                Result[Name] = Value;
                Pos = ValueOff + ValueLen;
            }

            return Result;
        }

        public string GetDirectoryIdentity(string Path)
        {
            var Node = Find(Path);
            return (Node == null) ? null : "jfs:" + Node.Inode.Number.ToString();
        }

        public static bool IsJfs(byte[] Data, long Offset = 0)
        {
            if ((Data == null) || (Data.Length < Offset + SuperblockOffset + 256))
                return false;

            var Superblock = new byte[256];
            Array.Copy(Data, Offset + SuperblockOffset, Superblock, 0, Superblock.Length);
            return IsSuperblock(Superblock);
        }

        /// <summary>Validate a 256-byte JFS aggregate superblock.</summary>
        public static bool IsSuperblock(byte[] Superblock)
        {
            if ((Superblock == null) || (Superblock.Length < 256))
                return false;
            if ((Superblock[0] != (byte)'J') || (Superblock[1] != (byte)'F') ||
                (Superblock[2] != (byte)'S') || (Superblock[3] != (byte)'1'))
                return false;

            uint Version = ReadLe32(Superblock, 0x04);
            uint BlockSize = ReadLe32(Superblock, 0x10);
            short L2Block = (short)ReadLe16(Superblock, 0x14);
            short L2Factor = (short)ReadLe16(Superblock, 0x16);
            uint AgSize = ReadLe32(Superblock, 0x20);
            ulong Size = ReadLe64(Superblock, 0x08);

            if (Version > 2)
                return false;
            if ((BlockSize < 512) || (BlockSize > PageSize) || ((BlockSize & (BlockSize - 1)) != 0))
                return false;
            if (L2Block != Log2(BlockSize))
                return false;
            if ((L2Factor < 0) || (L2Factor > 12) || ((BlockSize >> L2Factor) < 512))
                return false;
            if (AgSize == 0 || Size == 0)
                return false;

            return true;
        }

        private void BuildDirectory(Node Parent, InodeInfo Dir, HashSet<uint> Visiting)
        {
            if (!Visiting.Add(Dir.Number))
                return;

            try
            {
                foreach (var E in ReadDirectory(Dir))
                {
                    if ((E.Name.Length == 0) || (E.Name == ".") || (E.Name == ".."))
                        continue;

                    string Path = Combine(Parent.Path, E.Name);
                    if (Nodes.ContainsKey(Path))
                        continue;

                    var H = ReadInode(E.Inode);
                    if (H == null)
                        continue;

                    var Node = new Node
                    {
                        Path = Path,
                        Name = E.Name,
                        Inode = H,
                        Type = H.Type
                    };

                    Parent.Children.Add(Node);
                    Nodes[Path] = Node;

                    if (H.Type == FilesystemItemType.Directory)
                        BuildDirectory(Node, H, Visiting);
                }
            }
            finally
            {
                Visiting.Remove(Dir.Number);
            }
        }

        private Node Find(string Path)
        {
            var Normalized = Normalize(Path);
            return Nodes.TryGetValue(Normalized, out Node Result) ? Result : null;
        }

        private InodeInfo ReadInode(uint Number)
        {
            if (InodeCache.TryGetValue(Number, out InodeInfo Cached))
                return Cached;

            var Inode = ReadInodeFromImap(Number);
            if (Inode == null)
                Inode = ScanInode(Number, FilesetInode);

            if (Inode != null)
                InodeCache[Number] = Inode;

            return Inode;
        }

        private InodeInfo ReadInodeFromImap(uint Number)
        {
            if (!EnsureFilesetImap())
                return null;

            int IagNo = (int)(Number >> 12);
            long IagOffset = (long)(IagNo + 1) * PageSize;
            if ((IagOffset < 0) || (IagOffset + BlockSize > FilesetImapData.Length))
                return null;

            long InoExtPos = IagOffset + IagInoExtOffset + (((Number & (InosPerIag - 1)) >> 5) * 8);
            if (InoExtPos + 8 > FilesetImapData.Length)
                return null;

            ReadPxd(FilesetImapData, (int)InoExtPos, out uint Length, out ulong Address);
            if ((Address == 0) || (FilesetNbPerIExt > 0 && Length != (uint)FilesetNbPerIExt))
                return null;

            int Ino = (int)(Number & (InosPerExtent - 1));
            ulong Block = Address + (ulong)((Ino >> 3) << PageShift);
            int Slot = Ino & 7;
            return ParseInode(Block, Slot, Number);
        }

        private bool EnsureFilesetImap()
        {
            if (FilesetImapData != null)
                return FilesetImapAvailable;

            FilesetImapAvailable = false;
            FilesetImapData = Array.Empty<byte>();

            var MapInode = ReadAggregateInode(FilesetInode);
            if (MapInode == null)
                return false;

            var Extents = GetExtents(MapInode);
            if (Extents.Count == 0)
                return false;

            var Imap = ReadInodeData(MapInode);
            if (Imap.Length == 0)
                return false;

            FilesetImapData = Imap;
            FilesetNbPerIExt = (Imap.Length >= DinomapNbPerIExtOffset + 4)
                ? (int)ReadLe32(Imap, DinomapNbPerIExtOffset)
                : 0;
            FilesetImapAvailable = true;
            return true;
        }

        private InodeInfo ReadAggregateInode(uint Number)
        {
            if (Number >= 32)
                return null;

            long Offset = AitOffset + (long)Number * DinodeSize;
            var Inode = ParseInodeAt((int)Offset, Number, 1);
            if (Inode != null)
                return Inode;

            return ScanInode(Number, 1);
        }

        private InodeInfo ScanInode(uint Number, uint Fileset)
        {
            if (LoadingFallback)
                return null;

            LoadingFallback = true;
            try
            {
                var Ranges = new List<KeyValuePair<long, long>>();
                long Start = AitOffset / BlockSize;
                Ranges.Add(new KeyValuePair<long, long>(Start, 256));
                Ranges.Add(new KeyValuePair<long, long>(AimOffset / BlockSize, 64));

                if (Data.Length >= SuperblockOffset + 0x38)
                {
                    ReadPxd(Data, (int)(SuperblockOffset + 0x30), out uint AitLen, out ulong AitAddr);
                    if (AitAddr != 0)
                        Ranges.Add(new KeyValuePair<long, long>((long)AitAddr, Math.Min((long)Math.Max(AitLen, 1) + 64, 4096)));
                }

                long TotalBlocks = Data.Length / BlockSize;
                foreach (var Range in Ranges)
                {
                    long From = Math.Max(0, Range.Key);
                    long To = Math.Min(TotalBlocks, Range.Key + Range.Value);
                    for (long Block = From; Block < To; Block++)
                    {
                        long Base = Block * BlockSize;
                        for (int Slot = 0; Slot < (int)(BlockSize / DinodeSize); Slot++)
                        {
                            var Inode = ParseInodeAt((int)(Base + Slot * DinodeSize), Number, Fileset);
                            if (Inode != null)
                                return Inode;
                        }
                    }
                }
            }
            finally
            {
                LoadingFallback = false;
            }

            return null;
        }

        private InodeInfo ParseInode(ulong Block, int Slot, uint ExpectedNumber)
        {
            long Offset = (long)Block * BlockSize + Slot * DinodeSize;
            if ((Offset < 0) || (Offset + DinodeSize > Data.Length))
                return null;
            return ParseInodeAt((int)Offset, ExpectedNumber, FilesetInode);
        }

        private InodeInfo ParseInodeAt(int Offset, uint ExpectedNumber, uint ExpectedFileset)
        {
            if ((Offset < 0) || (Offset + DinodeSize > Data.Length))
                return null;

            uint Number = ReadLe32(Offset + 8);
            uint Fileset = ReadLe32(Offset + 4);
            uint Mode = ReadLe32(Offset + 52);
            uint Nlink = ReadLe32(Offset + 40);

            if ((Number != ExpectedNumber) || (Fileset != ExpectedFileset))
                return null;

            var Type = TypeOf(Mode);
            if (Type == FilesystemItemType.Unknown)
            {
                // Aggregate metadata inodes (self/AIT/BMAP/fileset map) carry
                // only the journal/sparse mode bits and no S_IFMT type.
                if ((ExpectedFileset != 1) || (ExpectedNumber >= 32))
                    return null;
                Type = FilesystemItemType.File;
            }

            if (Nlink == 0)
                return null;

            return new InodeInfo
            {
                Number = Number,
                Offset = Offset,
                Mode = Mode,
                Uid = ReadLe32(Offset + 44),
                Gid = ReadLe32(Offset + 48),
                Nlink = Nlink,
                Size = ReadLe64(Offset + 24),
                Blocks = ReadLe64(Offset + 32),
                NextIndex = ReadLe32(Offset + 120),
                Atime = ReadLe32(Offset + 0x38),
                Ctime = ReadLe32(Offset + 0x40),
                Mtime = ReadLe32(Offset + 0x48),
                Otime = ReadLe32(Offset + 0x50),
                Type = Type
            };
        }

        private List<DirEntryInfo> ReadDirectory(InodeInfo Dir)
        {
            var Result = new List<DirEntryInfo>();
            int RootOffset = Dir.Offset + BtreeRootOffset;
            if (RootOffset + DtRootSize > Data.Length)
                return Result;

            var Root = new byte[DtRootSize];
            Array.Copy(Data, RootOffset, Root, 0, DtRootSize);
            ParseDtPage(Root, true, Result, new HashSet<long>(), 0);
            return Result;
        }

        private void ParseDtPage(byte[] Page, bool IsRoot, List<DirEntryInfo> Result, HashSet<long> Visiting, int Depth)
        {
            if ((Depth > 16) || (Page.Length < 32))
                return;

            bool Leaf = (Page[16] & BtLeaf) != 0;
            bool Internal = (Page[16] & BtInternal) != 0;
            int Count = Page[17];
            if (Count < 0)
                return;

            int StblIndex;
            int StblOffset;
            int SlotCount;
            if (IsRoot)
            {
                StblOffset = StblInlineOffset;
                SlotCount = DtRootSlots;
            }
            else
            {
                StblIndex = Page[21];
                StblOffset = StblIndex * DtSlotSize;
                SlotCount = Page[20];
            }

            if ((StblOffset < 0) || (StblOffset + Count > Page.Length))
                return;

            for (int I = 0; I < Count; I++)
            {
                int Slot = Page[StblOffset + I];
                if ((Slot < DtEntryStart) || (Slot >= SlotCount))
                    continue;

                int Head = Slot * DtSlotSize;
                if (Head + DtSlotSize > Page.Length)
                    continue;

                if (Leaf)
                {
                    uint Number = ReadLe32(Page, Head);
                    int NameLen = Page[Head + 5];
                    int Next = (sbyte)Page[Head + 4];
                    string Name = ReadDtName(Page, Head + 6, NameLen, DirIndex ? 11 : 13, Next);
                    if (Name.Length > 0)
                        Result.Add(new DirEntryInfo { Name = Name, Inode = Number });
                }
                else if (Internal)
                {
                    ReadPxd(Page, Head, out uint Length, out ulong Address);
                    int NameLen = Page[Head + 9];
                    int Next = (sbyte)Page[Head + 8];
                    string Name = ReadDtName(Page, Head + 10, NameLen, 11, Next);

                    if ((Address != 0) && Visiting.Add((long)Address))
                    {
                        long PageOffset = (long)Address * BlockSize;
                        int PageLength = (int)Math.Min(Math.Max(Length, 1) * (long)BlockSize, PageSize);
                        if ((PageOffset >= 0) && (PageOffset + PageLength <= Data.Length))
                        {
                            var Child = new byte[PageLength];
                            Array.Copy(Data, PageOffset, Child, 0, PageLength);
                            ParseDtPage(Child, false, Result, Visiting, Depth + 1);
                        }
                    }
                }
                else
                {
                    // Corrupt/uninitialised page - ignore it.
                }
            }
        }

        private static string ReadDtName(byte[] Page, int Offset, int Length, int Capacity, int Next)
        {
            if ((Length <= 0) || (Length > 255))
                return "";

            var Chars = new char[Length];
            int Read = 0;
            int Count = Math.Min(Length, Capacity);
            for (int I = 0; (I < Count) && (Offset + I * 2 + 1 < Page.Length); I++)
                Chars[Read++] = (char)(Page[Offset + I * 2] | (Page[Offset + I * 2 + 1] << 8));

            int Slot = Next;
            while ((Read < Length) && (Slot > 0) && (Slot * DtSlotSize + DtSlotSize <= Page.Length))
            {
                int Base = Slot * DtSlotSize;
                int Take = Math.Min(Length - Read, 15);
                for (int I = 0; I < Take; I++)
                {
                    int P = Base + 2 + I * 2;
                    if (P + 1 >= Page.Length)
                        break;
                    Chars[Read++] = (char)(Page[P] | (Page[P + 1] << 8));
                }
                Slot = (sbyte)Page[Base];
            }

            return new string(Chars, 0, Read);
        }

        private byte[] ReadInodeData(InodeInfo Inode)
        {
            if (Inode.Size == 0)
                return Array.Empty<byte>();

            if (Inode.Type == FilesystemItemType.SymLink && Inode.Size < InlineDataSize)
            {
                int Length = (int)Math.Min(Inode.Size, (ulong)InlineDataSize);
                int Offset = Inode.Offset + InlineDataOffset;
                if (Offset + Length > Data.Length)
                    Length = Math.Max(0, Data.Length - Offset);
                var Inline = new byte[Length];
                if (Length > 0)
                    Array.Copy(Data, Offset, Inline, 0, Length);
                return Inline;
            }

            var Result = new byte[(int)Math.Min(Inode.Size, (ulong)Int32.MaxValue)];
            foreach (var E in GetExtents(Inode))
            {
                if (E.Unwritten || (E.Address == 0))
                    continue;

                long Dst = E.Offset * BlockSize;
                long Src = E.Address * BlockSize;
                long Length = E.Length * BlockSize;
                if ((Dst < 0) || (Dst >= Result.Length) || (Src < 0) || (Src >= Data.Length))
                    continue;

                Length = Math.Min(Length, Data.Length - Src);
                Length = Math.Min(Length, Result.Length - Dst);
                if (Length > 0)
                    Array.Copy(Data, Src, Result, Dst, Length);
            }

            return Result;
        }

        private List<Extent> GetExtents(InodeInfo Inode)
        {
            var Result = new List<Extent>();
            int Offset = Inode.Offset + BtreeRootOffset;
            if (Offset + 4 > Data.Length)
                return Result;

            ParseXtPage(Offset, DtRootSize, true, Result, new HashSet<long>(), 0);
            return Result;
        }

        private void ParseXtPage(int Offset, int Length, bool IsRoot, List<Extent> Result, HashSet<long> Visiting, int Depth)
        {
            if ((Depth > 16) || (Offset < 0) || (Offset + XtHeaderSize > Data.Length))
                return;

            byte Flag = Data[Offset + 16];
            int Count = (short)ReadLe16(Offset + 18);
            if ((Count < XtEntryStart) || (Count > (Length / 16)))
                return;

            bool Leaf = (Flag & BtLeaf) != 0;
            bool Internal = (Flag & BtInternal) != 0;

            for (int I = XtEntryStart; I < Count; I++)
            {
                int Entry = Offset + XtHeaderSize + (I - XtEntryStart) * 16;
                if (Entry + 16 > Data.Length)
                    break;

                if (Leaf)
                {
                    AddExtent(Entry, Result);
                }
                else if (Internal)
                {
                    ReadPxd(Data, Entry + 8, out uint ChildLength, out ulong ChildAddress);
                    if ((ChildAddress == 0) || !Visiting.Add((long)ChildAddress))
                        continue;

                    long ChildOffset = (long)ChildAddress * BlockSize;
                    int ChildSize = (int)Math.Min(Math.Max(ChildLength, 1) * (long)BlockSize, PageSize);
                    if ((ChildOffset >= 0) && (ChildOffset + ChildSize <= Data.Length))
                        ParseXtPage((int)ChildOffset, ChildSize, false, Result, Visiting, Depth + 1);
                }
            }
        }

        private void AddExtent(int Offset, List<Extent> Result)
        {
            byte Flag = Data[Offset];
            long Logical = ((long)Data[Offset + 3] << 32) | ReadLe32(Offset + 4);
            ReadPxd(Data, Offset + 8, out uint Length, out ulong Address);
            if (Length == 0)
                return;

            Result.Add(new Extent
            {
                Offset = Logical,
                Address = (long)Address,
                Length = Length,
                Unwritten = ((Flag & XadNotRecorded) != 0) || (Address == 0)
            });
        }

        private static FilesystemItemType TypeOf(uint Mode)
        {
            switch (Mode & 0xF000)
            {
                case 0x4000: return FilesystemItemType.Directory;
                case 0x8000: return FilesystemItemType.File;
                case 0xA000: return FilesystemItemType.SymLink;
                case 0x2000: return FilesystemItemType.Character;
                case 0x6000: return FilesystemItemType.Block;
                case 0x1000: return FilesystemItemType.Fifo;
                case 0xC000: return FilesystemItemType.Socket;
                default: return FilesystemItemType.Unknown;
            }
        }

        private static void ReadPxd(byte[] Source, int Offset, out uint Length, out ulong Address)
        {
            uint LenAddr = ReadLe32(Source, Offset);
            Length = LenAddr & 0xFFFFFF;
            Address = ((ulong)(LenAddr >> 24) << 32) | ReadLe32(Source, Offset + 4);
        }

        private uint ReadLe32(int Offset) => ReadLe32(Data, Offset);

        private ulong ReadLe64(int Offset) => ReadLe64(Data, Offset);

        private ushort ReadLe16(int Offset) => ReadLe16(Data, Offset);

        private static uint ReadLe32(byte[] Source, int Offset) =>
            (uint)(Source[Offset] | (Source[Offset + 1] << 8) | (Source[Offset + 2] << 16) | (Source[Offset + 3] << 24));

        private static ulong ReadLe64(byte[] Source, int Offset) =>
            (ulong)ReadLe32(Source, Offset) | ((ulong)ReadLe32(Source, Offset + 4) << 32);

        private static ushort ReadLe16(byte[] Source, int Offset) =>
            (ushort)(Source[Offset] | (Source[Offset + 1] << 8));

        private static int Log2(uint Value)
        {
            int Result = 0;
            while ((Value >>= 1) != 0)
                Result++;
            return Result;
        }

        private static string Normalize(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == ".") || (Path == "/"))
                return "";
            return Path.Replace('\\', '/').Trim('/');
        }

        private static string Combine(string Parent, string Name) =>
            String.IsNullOrEmpty(Parent) ? Name : Parent + "/" + Name;
    }
}
