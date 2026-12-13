using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.Filesystem.Xfs
{
    /// <summary>
    /// Read-only XFS reader. Supports v4 and v5 superblocks, shortform and
    /// block/leaf directory formats, extent and btree data forks, sparse files
    /// and symlinks.
    /// </summary>
    public sealed class XfsReader : IFilesystemReader, IRootXattrs
    {
        private const uint SbMagic = 0x58465342; // "XFSB"
        private const ushort InodeMagic = 0x494e; // "IN"

        private const uint Dir2BlockMagic = 0x58443242; // XD2B
        private const uint Dir2DataMagic = 0x58443244;  // XD2D
        private const uint Dir2FreeMagic = 0x58443246;  // XD2F
        private const uint Dir3BlockMagic = 0x58444233; // XDB3
        private const uint Dir3DataMagic = 0x58444433;  // XDD3
        private const uint Dir3FreeMagic = 0x58444633;  // XDF3

        private const uint BmapMagic = 0x424d4150;      // BMAP
        private const uint BmapCrcMagic = 0x424d4133;   // BMA3

        private const int Dir2DataHdrSize = 16;
        private const int Dir3DataHdrSize = 64;
        private const int Dir2LeafEntrySize = 8;
        private const int DirBlockLeafCount = 3;

        private sealed class Extent
        {
            public ulong StartOff;
            public ulong StartBlock;
            public uint BlockCount;
            public bool Unwritten;
            public bool Hole;
        }

        private sealed class Inode
        {
            public ulong Ino;
            public ushort Mode;
            public int Version;
            public int Format;
            public uint Uid;
            public uint Gid;
            public uint Nlink;
            public ulong Size;
            public ulong Nextents;
            public byte ForkOff;
            public int DataForkStart;
            public int DataForkLength;
            public FilesystemItemType Type;
            public DateTime Atime;
            public DateTime Mtime;
            public DateTime Ctime;
            public DateTime Crtime;
            public Dictionary<string, byte[]> Xattrs;
        }

        private sealed class DirEntry
        {
            public string Name;
            public ulong Ino;
            public int Ftype;
        }

        private sealed class Node
        {
            public string Path;
            public string Name;
            public Inode Inode;
            public FilesystemItemType Type;
            public readonly List<Node> Children = new List<Node>();
        }

        private readonly byte[] Data;
        private readonly uint BlockSize;
        private readonly uint AgBlocks;
        private readonly uint AgCount;
        private readonly uint InodeSize;
        private readonly uint InopBlock;
        private readonly int InopBlog;
        private readonly int AgBlkLog;
        private readonly ulong RootIno;
        private readonly bool V5;
        private readonly bool HasFtype;
        private readonly Dictionary<ulong, Inode> Inodes = new Dictionary<ulong, Inode>();
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly Dictionary<ulong, Node> NodesById = new Dictionary<ulong, Node>();
        private readonly Node Root;

        public long VolumeBytes => Data.Length;

        public XfsReader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!IsXfs(this.Data))
                throw new InvalidOperationException("Not an XFS image");

            BlockSize = ReadBe32(0x04);
            AgBlocks = ReadBe32(0x54);
            AgCount = ReadBe32(0x58);
            RootIno = ReadBe64(0x38);
            InodeSize = ReadBe16(0x68);
            InopBlock = ReadBe16(0x6A);
            InopBlog = Data[0x7B];
            AgBlkLog = Data[0x7C];

            var Version = ReadBe16(0x64) & 0x000F;
            V5 = (Version == 5);
            var Features2 = ReadBe32(0xC8) | ReadBe32(0xCC);
            HasFtype = V5 || ((Features2 & 0x00000200) != 0);

            var RootInode = ReadInode(RootIno);
            if (RootInode == null)
                throw new InvalidOperationException("XFS: cannot read root inode");

            Root = new Node
            {
                Path = "",
                Name = "",
                Inode = RootInode,
                Type = FilesystemItemType.Directory
            };
            Nodes[""] = Root;
            NodesById[RootInode.Ino] = Root;
            BuildTree();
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

            var H = Node.Inode;
            if (H.Format == 1)
                return Encoding.UTF8.GetString(ReadInodeData(H));

            byte[] Raw = ReadExtentBlocks(H);
            if ((Raw.Length >= 56) && (ReadBe32(Raw, 0) == 0x58534C4D))
            {
                uint Length = ReadBe32(Raw, 8);
                if (Length <= Raw.Length - 56)
                    return Encoding.UTF8.GetString(Raw, 56, (int)Length);
            }

            int Count = (int)Math.Min(H.Size, (ulong)Raw.Length);
            return Encoding.UTF8.GetString(Raw, 0, Count);
        }

        public DeviceInfo ReadDevice(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || ((Node.Type != FilesystemItemType.Block) && (Node.Type != FilesystemItemType.Character)))
                return null;

            var H = Node.Inode;
            if ((H.Format != 0) || (H.DataForkLength < 4))
                return new DeviceInfo(0, 0);

            uint Rdev = ReadBe32(H.DataForkStart);
            if (V5)
                return new DeviceInfo(Rdev >> 18, Rdev & 0x3FFFF);
            return new DeviceInfo((Rdev >> 8) & 0xFF, Rdev & 0xFF);
        }

        public Dictionary<string, byte[]> GetRootXattrs() =>
            (Root?.Inode != null) ? ReadXattrs(Root.Inode) : null;

        private Dictionary<string, byte[]> ReadXattrs(Inode H)
        {
            if (H.Xattrs != null)
                return H.Xattrs;

            if ((H.ForkOff == 0) || (H.DataForkStart <= 0))
                return null;

            int CoreSize = (H.Version == 3) ? 176 : 100;
            int Start = H.DataForkStart + H.DataForkLength;
            int Length = (int)InodeSize - CoreSize - H.DataForkLength;
            if ((Start <= 0) || (Length < 4) || (Start + Length > Data.Length))
                return null;

            int Total = ReadBe16(Start);
            int Count = Data[Start + 2];
            if ((Total < 4) || (Total > Length))
                Total = Length;

            var Result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            int Pos = Start + 4;
            int End = Start + Total;
            for (int I = 0; (I < Count) && (Pos + 3 <= End); I++)
            {
                int NameLength = Data[Pos];
                int ValueLength = Data[Pos + 1];
                byte Flags = Data[Pos + 2];
                Pos += 3;
                if ((Pos + NameLength + ValueLength > End) || (NameLength == 0))
                    break;

                string Suffix = Encoding.UTF8.GetString(Data, Pos, NameLength);
                Pos += NameLength;
                var Value = new byte[ValueLength];
                Array.Copy(Data, Pos, Value, 0, ValueLength);
                Pos += ValueLength;

                string Name;
                if ((Flags & 0x04) != 0)
                    Name = "security." + Suffix;
                else if ((Flags & 0x02) != 0)
                    Name = "trusted." + Suffix;
                else
                    Name = "user." + Suffix;
                Result[Name] = Value;
            }

            H.Xattrs = Result;
            return Result;
        }

        private byte[] ReadExtentBlocks(Inode H)
        {
            var Extents = GetExtents(H);
            long Total = 0;
            foreach (var E in Extents)
                Total += (long)E.BlockCount * BlockSize;
            if ((Total <= 0) || (Total > Int32.MaxValue))
                return Array.Empty<byte>();

            var Result = new byte[Total];
            foreach (var E in Extents)
            {
                if (E.Hole || E.Unwritten)
                    continue;

                long Dst = (long)E.StartOff * BlockSize;
                long Src = FsbOffset(E.StartBlock);
                long Length = (long)E.BlockCount * BlockSize;
                if ((Dst < 0) || (Dst >= Result.Length) || (Src < 0) || (Src >= Data.Length))
                    continue;
                Length = Math.Min(Length, Data.Length - Src);
                Length = Math.Min(Length, Result.Length - Dst);
                if (Length > 0)
                    Array.Copy(Data, Src, Result, Dst, Length);
            }
            return Result;
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.Directory))
                return Array.Empty<FilesystemEntry>();

            var Result = new List<FilesystemEntry>();
            var Parent = Normalize(Path);
            foreach (var Child in Node.Children)
            {
                var H = Child.Inode;
                var Entry = new FilesystemEntry(
                    Child.Type,
                    Combine(Parent, Child.Name),
                    H?.Uid ?? 0,
                    H?.Gid ?? 0,
                    (uint)((H?.Mode ?? 0) & 0xFFF),
                    (Child.Type == FilesystemItemType.Directory) ? 0u : (uint)Math.Min(H?.Size ?? 0, UInt32.MaxValue));
                if (Child.Inode != null)
                {
                    Entry.Modified = Child.Inode.Mtime;
                    Entry.InodeId = Child.Inode.Ino;
                    Entry.LinkCount = (uint)Child.Inode.Nlink;
                    if (Child.Inode.Crtime != DateTime.MinValue)
                        Entry.Created = Child.Inode.Crtime;

                    var Xattrs = ReadXattrs(Child.Inode);
                    if ((Xattrs != null) && (Xattrs.Count > 0))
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

        public static bool IsXfs(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 512))
                return false;
            if (ReadBe32(Data, 0x00) != SbMagic)
                return false;

            var Version = ReadBe16(Data, 0x64) & 0x000F;
            if ((Version != 4) && (Version != 5))
                return false;

            var BlockSize = ReadBe32(Data, 0x04);
            var AgBlocks = ReadBe32(Data, 0x54);
            var AgCount = ReadBe32(Data, 0x58);
            var InodeSize = ReadBe16(Data, 0x68);

            return (BlockSize >= 512) && (BlockSize <= 65536) && ((BlockSize & (BlockSize - 1)) == 0) &&
                (AgBlocks > 0) && (AgCount > 0) &&
                (InodeSize >= 256) && (InodeSize <= 2048) && ((InodeSize & (InodeSize - 1)) == 0) &&
                (ReadBe64(Data, 0x38) != 0);
        }

        private void BuildTree()
        {
            BuildDirectory(Root, Root.Inode, new HashSet<ulong>());
        }

        private void BuildDirectory(Node Parent, Inode Dir, HashSet<ulong> Visiting)
        {
            if (!Visiting.Add(Dir.Ino))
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

                    var H = ReadInode(E.Ino);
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
                    NodesById[H.Ino] = Node;

                    if (H.Type == FilesystemItemType.Directory)
                        BuildDirectory(Node, H, Visiting);
                }
            }
            finally
            {
                Visiting.Remove(Dir.Ino);
            }
        }

        private Node Find(string Path)
        {
            var Normalized = Normalize(Path);
            return Nodes.TryGetValue(Normalized, out Node Result) ? Result : null;
        }

        private Inode ReadInode(ulong Ino)
        {
            if (Inodes.TryGetValue(Ino, out Inode Cached))
                return Cached;

            long Offset = InodeOffset(Ino);
            if ((Offset < 0) || (Offset + 100 > Data.Length))
                return null;
            if (ReadBe16(Offset) != InodeMagic)
                return null;

            int Version = Data[Offset + 4];
            int Format = Data[Offset + 5];
            if ((Version < 1) || (Version > 3))
                return null;

            int CoreSize = (Version == 3) ? 176 : 100;
            if (Offset + CoreSize > Data.Length)
                return null;

            ulong Flags2 = (Version == 3) ? ReadBe64(Offset + 0x78) : 0;
            ulong Nextents = ((Flags2 & (1UL << 4)) != 0)
                ? ReadBe64(Offset + 0x18)
                : ReadBe32(Offset + 0x4C);

            byte ForkOff = Data[Offset + 0x52];
            int DataEnd = (ForkOff != 0) ? CoreSize + ForkOff * 8 : (int)InodeSize;
            if ((DataEnd <= CoreSize) || (DataEnd > InodeSize) || (Offset + DataEnd > Data.Length))
            {
                DataEnd = (int)InodeSize;
                if ((DataEnd <= CoreSize) || (Offset + DataEnd > Data.Length))
                    return null;
            }

            var H = new Inode
            {
                Ino = Ino,
                Mode = ReadBe16(Offset + 0x02),
                Version = Version,
                Format = Format,
                Uid = ReadBe32(Offset + 0x08),
                Gid = ReadBe32(Offset + 0x0C),
                Nlink = ReadBe32(Offset + 0x10),
                Size = ReadBe64(Offset + 0x38),
                Nextents = Nextents,
                ForkOff = ForkOff,
                DataForkStart = (int)Offset + CoreSize,
                DataForkLength = DataEnd - CoreSize,
                Atime = ReadTimestamp(Offset + 0x20),
                Mtime = ReadTimestamp(Offset + 0x28),
                Ctime = ReadTimestamp(Offset + 0x30),
                Crtime = (Version == 3) ? ReadTimestamp(Offset + 0x90) : DateTime.MinValue
            };
            H.Type = TypeOf(H.Mode);

            Inodes[Ino] = H;
            return H;
        }

        private long InodeOffset(ulong Ino)
        {
            int InoBits = AgBlkLog + InopBlog;
            if ((InoBits <= 0) || (InoBits >= 63))
                return -1;

            ulong Agno = Ino >> InoBits;
            ulong AgIno = Ino & ((1UL << InoBits) - 1);
            ulong AgBno = AgIno >> InopBlog;
            ulong OffInBlock = AgIno & ((1UL << InopBlog) - 1);
            if (Agno >= AgCount)
                return -1;

            ulong Fsb = Agno * AgBlocks + AgBno;
            long Result = (long)(Fsb * BlockSize + OffInBlock * InodeSize);
            return (Result >= 0 && Result < Data.Length) ? Result : -1;
        }

        private List<DirEntry> ReadDirectory(Inode Dir)
        {
            var Result = new List<DirEntry>();
            if (Dir.Format == 1)
            {
                ReadShortForm(Dir, Result);
                return Result;
            }

            foreach (var E in GetExtents(Dir))
            {
                if (E.Hole || E.Unwritten)
                    continue;

                for (ulong I = 0; I < E.BlockCount; I++)
                {
                    long Offset = FsbOffset(E.StartBlock + I);
                    if ((Offset < 0) || (Offset + BlockSize > Data.Length))
                        continue;

                    var Magic = ReadBe32(Offset);
                    if ((Magic == Dir2DataMagic) || (Magic == Dir3DataMagic))
                        ReadDataBlock((int)Offset, (int)Offset + (int)BlockSize, (Magic == Dir3DataMagic), Result);
                    else if ((Magic == Dir2BlockMagic) || (Magic == Dir3BlockMagic))
                        ReadBlockDirectory((int)Offset, (Magic == Dir3BlockMagic), Result);
                }
            }

            return Result;
        }

        private void ReadShortForm(Inode Dir, List<DirEntry> Result)
        {
            int Start = Dir.DataForkStart;
            int Length = Dir.DataForkLength;
            if (Length < 6)
                return;

            int Count = Data[Start];
            int I8Count = Data[Start + 1];
            int HeaderSize = (I8Count != 0) ? 10 : 6;
            int Pos = Start + HeaderSize;
            int End = Start + (int)Math.Min((ulong)Length, Dir.Size);

            for (int I = 0; (I < Count) && (Pos + 3 <= End); I++)
            {
                int NameLen = Data[Pos];
                int NameOffset = Pos + 3;
                int FtypeOffset = NameOffset + NameLen;
                int InoOffset = FtypeOffset + (HasFtype ? 1 : 0);
                int EntrySize = 3 + NameLen + (HasFtype ? 1 : 0) + (I8Count != 0 ? 8 : 4);
                if ((NameLen <= 0) || (InoOffset + (I8Count != 0 ? 8 : 4) > End) || (Pos + EntrySize > End))
                    break;

                string Name = Encoding.UTF8.GetString(Data, NameOffset, NameLen);
                ulong Ino = (I8Count != 0) ? ReadBe64(InoOffset) & 0x00FFFFFFFFFFFFFFUL : ReadBe32(InoOffset);
                int Ftype = HasFtype ? Data[FtypeOffset] : 0;
                Result.Add(new DirEntry { Name = Name, Ino = Ino, Ftype = Ftype });
                Pos += EntrySize;
            }
        }

        private void ReadDataBlock(int BlockOffset, int End, bool V3, List<DirEntry> Result)
        {
            int HeaderSize = V3 ? Dir3DataHdrSize : Dir2DataHdrSize;
            ParseDataEntries(BlockOffset + HeaderSize, End, V3, Result);
        }

        private void ReadBlockDirectory(int BlockOffset, bool V3, List<DirEntry> Result)
        {
            int HeaderSize = V3 ? Dir3DataHdrSize : Dir2DataHdrSize;
            int Tail = BlockOffset + (int)BlockSize - 8;
            if ((Tail < BlockOffset) || (Tail + 8 > Data.Length))
                return;

            int LeafCount = (int)Math.Min(ReadBe32(Tail), (uint)(BlockSize / Dir2LeafEntrySize));
            int DataEnd = Tail - LeafCount * Dir2LeafEntrySize;
            ParseDataEntries(BlockOffset + HeaderSize, DataEnd, V3, Result);
        }

        private void ParseDataEntries(int Start, int End, bool HasFtype, List<DirEntry> Result)
        {
            if ((Start < 0) || (End > Data.Length) || (Start >= End))
                return;

            int Pos = Start;
            while (Pos + 9 <= End)
            {
                ushort FreeTag = ReadBe16(Pos);
                if (FreeTag == 0xFFFF)
                {
                    int Length = ReadBe16(Pos + 2);
                    if (Length < 4)
                        break;
                    Pos += Length;
                    continue;
                }

                int NameLen = Data[Pos + 8];
                int NameOffset = Pos + 9;
                int EntrySize = Align8(9 + NameLen + (HasFtype ? 1 : 0) + 2);
                if ((NameLen <= 0) || (NameOffset + NameLen > End) || (Pos + EntrySize > End))
                    break;

                ulong Ino = ReadBe64(Pos);
                int Ftype = HasFtype ? Data[NameOffset + NameLen] : 0;
                string Name = Encoding.UTF8.GetString(Data, NameOffset, NameLen);
                Result.Add(new DirEntry { Name = Name, Ino = Ino, Ftype = Ftype });
                Pos += EntrySize;
            }
        }

        private List<Extent> GetExtents(Inode H)
        {
            var Result = new List<Extent>();
            if ((H.Format != 2) && (H.Format != 3))
                return Result;

            if (H.Format == 2)
            {
                int Count = (int)Math.Min(H.Nextents, (ulong)(H.DataForkLength / 16));
                for (int I = 0; I < Count; I++)
                    AddExtent(H.DataForkStart + I * 16, Result);
            }
            else
            {
                ReadBmbtRoot(H, Result, 0);
            }

            return Result;
        }

        private void ReadBmbtRoot(Inode H, List<Extent> Result, int Depth)
        {
            if ((Depth > 10) || (H.DataForkLength < 4))
                return;

            int Start = H.DataForkStart;
            int Level = ReadBe16(Start);
            int Count = ReadBe16(Start + 2);
            if (Level == 0)
            {
                int Max = (H.DataForkLength - 4) / 16;
                for (int I = 0; (I < Count) && (I < Max); I++)
                    AddExtent(Start + 4 + I * 16, Result);
                return;
            }

            int MaxRecs = (H.DataForkLength - 4) / 16;
            if (MaxRecs <= 0)
                return;

            int PtrStart = Start + 4 + MaxRecs * 8;
            for (int I = 0; (I < Count) && (PtrStart + (I + 1) * 8 <= Start + H.DataForkLength); I++)
            {
                ulong Fsb = ReadBe64(PtrStart + I * 8);
                ReadBmbtBlock(Fsb, Result, Depth + 1);
            }
        }

        private void ReadBmbtBlock(ulong Fsb, List<Extent> Result, int Depth)
        {
            if (Depth > 10)
                return;

            long Offset = FsbOffset(Fsb);
            if ((Offset < 0) || (Offset + 16 > Data.Length))
                return;

            uint Magic = ReadBe32(Offset);
            if ((Magic != BmapMagic) && (Magic != BmapCrcMagic))
                return;

            int Header = (Magic == BmapCrcMagic) ? 72 : 24;
            if (Offset + Header > Data.Length)
                return;

            int Level = ReadBe16(Offset + 4);
            int Count = ReadBe16(Offset + 6);
            if (Level == 0)
            {
                int Max = (int)((BlockSize - Header) / 16);
                for (int I = 0; (I < Count) && (I < Max); I++)
                    AddExtent((int)Offset + Header + I * 16, Result);
                return;
            }

            int MaxRecs = (int)((BlockSize - Header) / 16);
            if (MaxRecs <= 0)
                return;

            long PtrStart = Offset + Header + MaxRecs * 8;
            for (int I = 0; (I < Count) && (PtrStart + (I + 1) * 8 <= Offset + BlockSize); I++)
                ReadBmbtBlock(ReadBe64(PtrStart + I * 8), Result, Depth + 1);
        }

        private void AddExtent(int Offset, List<Extent> Result)
        {
            if ((Offset < 0) || (Offset + 16 > Data.Length))
                return;

            ulong L0 = ReadBe64(Offset);
            ulong L1 = ReadBe64(Offset + 8);
            ulong StartOff = (L0 >> 9) & ((1UL << 54) - 1);
            ulong StartBlock = ((L0 & 0x1FF) << 43) | (L1 >> 21);
            uint BlockCount = (uint)(L1 & 0x1FFFFF);
            if (BlockCount == 0)
                return;

            const ulong StartMask = 0xFFFFFFFFFFFE0000UL;
            Result.Add(new Extent
            {
                StartOff = StartOff,
                StartBlock = StartBlock,
                BlockCount = BlockCount,
                Unwritten = (L0 >> 63) != 0,
                Hole = (StartBlock & StartMask) == StartMask
            });
        }

        private byte[] ReadInodeData(Inode H)
        {
            if (H.Format == 1)
            {
                int Length = (int)Math.Min(H.Size, (ulong)H.DataForkLength);
                var Local = new byte[Length];
                Array.Copy(Data, H.DataForkStart, Local, 0, Length);
                return Local;
            }

            if (H.Size == 0)
                return Array.Empty<byte>();

            var Result = new byte[(int)Math.Min(H.Size, (ulong)Int32.MaxValue)];
            foreach (var E in GetExtents(H))
            {
                if (E.Hole || E.Unwritten)
                    continue;

                long Dst = (long)E.StartOff * BlockSize;
                if ((Dst < 0) || (Dst >= Result.Length))
                    continue;

                long Src = FsbOffset(E.StartBlock);
                long Length = (long)E.BlockCount * BlockSize;
                if ((Src < 0) || (Src >= Data.Length))
                    continue;

                Length = Math.Min(Length, Data.Length - Src);
                Length = Math.Min(Length, Result.Length - Dst);
                if (Length > 0)
                    Array.Copy(Data, Src, Result, Dst, Length);
            }

            return Result;
        }

        private long FsbOffset(ulong Fsb)
        {
            ulong Agno = Fsb >> AgBlkLog;
            ulong AgBno = Fsb & ((1UL << AgBlkLog) - 1);
            if (Agno >= AgCount)
                return -1;

            ulong Linear = Agno * AgBlocks + AgBno;
            long Result = (long)(Linear * BlockSize);
            return (Result >= 0 && Result < Data.Length) ? Result : -1;
        }

        private static FilesystemItemType TypeOf(ushort Mode)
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
                default: return FilesystemItemType.File;
            }
        }

        private uint ReadBe32(int Offset) => ReadBe32(Data, Offset);

        private ulong ReadBe64(int Offset) => ReadBe64(Data, Offset);

        private ushort ReadBe16(int Offset) => ReadBe16(Data, Offset);

        /// <summary>
        /// XFS timestamps are 8 bytes: big-endian seconds + big-endian nanoseconds.
        /// The v5 "bigtime" encoding stores seconds with the high bit set (1901 epoch).
        /// </summary>
        private DateTime ReadTimestamp(long Offset)
        {
            if (Offset + 8 > Data.Length)
                return DateTime.MinValue;

            uint Sec = ReadBe32(Offset);
            long Seconds = (Sec >= 0x80000000u) ? ((long)Sec - 0x80000000L) : Sec;
            return Universal.Helper.FsHelper.UnixSecondsToTime(Seconds);
        }

        private uint ReadBe32(long Offset) => ReadBe32(Data, (int)Offset);

        private ulong ReadBe64(long Offset) => ReadBe64(Data, (int)Offset);

        private ushort ReadBe16(long Offset) => ReadBe16(Data, (int)Offset);

        private static uint ReadBe32(byte[] Data, int Offset) =>
            (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);

        private static ulong ReadBe64(byte[] Data, int Offset) =>
            ((ulong)ReadBe32(Data, Offset) << 32) | ReadBe32(Data, Offset + 4);

        private static ushort ReadBe16(byte[] Data, int Offset) =>
            (ushort)((Data[Offset] << 8) | Data[Offset + 1]);

        private static int Align8(int Value) => (Value + 7) & ~7;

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
