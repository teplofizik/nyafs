using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.Filesystem.Minix
{
    /// <summary>
    /// Read-only Minix v1/v2/v3 reader (14/30/60-character names).
    /// </summary>
    public sealed class MinixReader : IFilesystemReader
    {
        private sealed class Inode
        {
            public uint Ino;
            public ushort Mode;
            public uint Uid;
            public uint Gid;
            public uint Nlink;
            public uint Size;
            public uint[] Zones;
            public FilesystemItemType Type;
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
        private readonly bool BigEndian;
        private readonly int Version;
        private readonly int BlockSize;
        private readonly int InodeSize;
        private readonly int InodesPerBlock;
        private readonly int DirSize;
        private readonly int NameLen;
        private readonly int ImapBlocks;
        private readonly int ZmapBlocks;
        private readonly int FirstDataZone;
        private readonly int PtrSize;
        private readonly int DirectCount;
        private readonly Dictionary<uint, Inode> Inodes = new Dictionary<uint, Inode>();
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly Dictionary<uint, Node> NodesById = new Dictionary<uint, Node>();
        private readonly Node Root;

        public long VolumeBytes => Data.Length;

        public MinixReader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!Detect(this.Data, out BigEndian, out Version, out BlockSize, out InodeSize,
                out DirSize, out NameLen, out ImapBlocks, out ZmapBlocks, out FirstDataZone))
                throw new InvalidOperationException("Not a Minix filesystem");

            InodesPerBlock = BlockSize / InodeSize;
            PtrSize = (Version == 1) ? 2 : 4;
            DirectCount = 7;

            var RootInode = ReadInode(1);
            if (RootInode == null)
                throw new InvalidOperationException("Minix: cannot read root inode");

            Root = new Node
            {
                Path = "",
                Name = "",
                Inode = RootInode,
                Type = FilesystemItemType.Directory
            };
            Nodes[""] = Root;
            NodesById[1] = Root;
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

            return Encoding.UTF8.GetString(ReadInodeData(Node.Inode));
        }

        public DeviceInfo ReadDevice(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || ((Node.Type != FilesystemItemType.Block) && (Node.Type != FilesystemItemType.Character)))
                return null;

            uint Dev = Node.Inode.Zones.Length > 0 ? Node.Inode.Zones[0] : 0;
            return new DeviceInfo((Dev >> 8) & 0xFF, Dev & 0xFF);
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
                    H.Uid,
                    H.Gid,
                    (uint)(H.Mode & 0xFFF),
                    (Child.Type == FilesystemItemType.Directory) ? 0u : H.Size);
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

        public static bool IsMinix(byte[] Data) =>
            Detect(Data, out _, out _, out _, out _, out _, out _, out _, out _, out _);

        private void BuildTree()
        {
            BuildDirectory(Root, Root.Inode, new HashSet<uint>());
        }

        private void BuildDirectory(Node Parent, Inode Dir, HashSet<uint> Visiting)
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

        private Inode ReadInode(uint Ino)
        {
            if (Inodes.TryGetValue(Ino, out Inode Cached))
                return Cached;

            long Offset = InodeOffset(Ino);
            if ((Offset < 0) || (Offset + InodeSize > Data.Length))
                return null;

            Inode H;
            if (Version == 1)
            {
                H = new Inode
                {
                    Ino = Ino,
                    Mode = ReadU16(Offset + 0),
                    Uid = ReadU16(Offset + 2),
                    Size = ReadU32(Offset + 4),
                    Gid = Data[Offset + 12],
                    Nlink = Data[Offset + 13],
                    Zones = new uint[9]
                };
                for (int I = 0; I < 9; I++)
                    H.Zones[I] = ReadU16(Offset + 14 + I * 2);
            }
            else
            {
                H = new Inode
                {
                    Ino = Ino,
                    Mode = ReadU16(Offset + 0),
                    Nlink = ReadU16(Offset + 2),
                    Uid = ReadU16(Offset + 4),
                    Gid = ReadU16(Offset + 6),
                    Size = ReadU32(Offset + 8),
                    Zones = new uint[10]
                };
                for (int I = 0; I < 10; I++)
                    H.Zones[I] = ReadU32(Offset + 24 + I * 4);
            }

            H.Type = TypeOf(H.Mode);
            if (H.Nlink == 0)
                return null;

            Inodes[Ino] = H;
            return H;
        }

        private long InodeOffset(uint Ino)
        {
            if (Ino == 0)
                return -1;

            ulong Block = (ulong)(2 + ImapBlocks + ZmapBlocks) + (Ino - 1) / (uint)InodesPerBlock;
            long Result = (long)Block * BlockSize + (int)((Ino - 1) % (uint)InodesPerBlock) * InodeSize;
            return (Result >= 0 && Result < Data.Length) ? Result : -1;
        }

        private List<(string Name, uint Ino)> ReadDirectory(Inode Dir)
        {
            var Result = new List<(string, uint)>();
            var Raw = ReadInodeData(Dir);
            if (Raw.Length < DirSize)
                return Result;

            for (int Pos = 0; Pos + DirSize <= Raw.Length; Pos += DirSize)
            {
                uint Ino = (Version == 3) ? ReadU32(Raw, Pos, BigEndian) : ReadU16(Raw, Pos, BigEndian);
                if (Ino == 0)
                    continue;

                int NameOffset = Pos + ((Version == 3) ? 4 : 2);
                int End = Math.Min(Pos + DirSize, NameOffset + NameLen);
                int Len = 0;
                while ((NameOffset + Len < End) && (Raw[NameOffset + Len] != 0))
                    Len++;

                if (Len == 0)
                    continue;

                Result.Add((Encoding.UTF8.GetString(Raw, NameOffset, Len), Ino));
            }

            return Result;
        }

        private byte[] ReadInodeData(Inode H)
        {
            if (H.Size == 0)
                return Array.Empty<byte>();

            var Result = new byte[(int)Math.Min(H.Size, (uint)Int32.MaxValue)];
            int BlockCount = (Result.Length + BlockSize - 1) / BlockSize;
            for (int I = 0; I < BlockCount; I++)
            {
                uint Zone = GetBlockZone(H, I);
                if (Zone == 0)
                    continue;

                long Src = (long)Zone * BlockSize;
                if ((Src < 0) || (Src >= Data.Length))
                    continue;

                int Length = Math.Min(BlockSize, Result.Length - I * BlockSize);
                Length = (int)Math.Min(Length, Data.Length - Src);
                if (Length > 0)
                    Array.Copy(Data, Src, Result, I * BlockSize, Length);
            }

            return Result;
        }

        private uint GetBlockZone(Inode H, int Block)
        {
            if (Block < DirectCount)
                return (Block < H.Zones.Length) ? H.Zones[Block] : 0;

            int Index = Block - DirectCount;
            int PerBlock = BlockSize / PtrSize;
            if (Index < PerBlock)
                return ReadIndirect(H.Zones.Length > 7 ? H.Zones[7] : 0, Index, 1);

            Index -= PerBlock;
            if (Index < PerBlock * PerBlock)
                return ReadIndirect(H.Zones.Length > 8 ? H.Zones[8] : 0, Index, 2);

            if (Version == 1)
                return 0;

            Index -= PerBlock * PerBlock;
            return ReadIndirect(H.Zones.Length > 9 ? H.Zones[9] : 0, Index, 3);
        }

        private uint ReadIndirect(uint Zone, int Index, int Levels)
        {
            int PerBlock = BlockSize / PtrSize;
            for (int Level = Levels; Level > 0; Level--)
            {
                if (Zone == 0)
                    return 0;

                long Offset = (long)Zone * BlockSize;
                if ((Offset < 0) || (Offset + BlockSize > Data.Length))
                    return 0;

                int Divisor = 1;
                for (int I = 1; I < Level; I++)
                    Divisor *= PerBlock;

                int Slot = (Index / Divisor) % PerBlock;
                Zone = (Version == 1)
                    ? ReadU16(Offset + Slot * 2)
                    : ReadU32(Offset + Slot * 4);
            }

            return Zone;
        }

        private static bool Detect(byte[] Data, out bool BigEndian, out int Version, out int BlockSize,
            out int InodeSize, out int DirSize, out int NameLen, out int ImapBlocks, out int ZmapBlocks,
            out int FirstDataZone)
        {
            BigEndian = false;
            Version = 0;
            BlockSize = 0;
            InodeSize = 0;
            DirSize = 0;
            NameLen = 0;
            ImapBlocks = 0;
            ZmapBlocks = 0;
            FirstDataZone = 0;

            if ((Data == null) || (Data.Length < 1024 + 32))
                return false;

            const int Sb = 1024;
            foreach (var Endian in new[] { false, true })
            {
                ushort Magic16 = ReadU16(Data, Sb + 16, Endian);
                ushort Magic3 = ReadU16(Data, Sb + 24, Endian);
                int V = 0;
                int Bs = 1024;
                int Is = 0;
                int Ds = 0;
                int Nl = 0;

                if (Magic16 == 0x137F) { V = 1; Is = 32; Ds = 16; Nl = 14; }
                else if (Magic16 == 0x138F) { V = 1; Is = 32; Ds = 32; Nl = 30; }
                else if (Magic16 == 0x2468) { V = 2; Is = 64; Ds = 16; Nl = 14; }
                else if (Magic16 == 0x2478) { V = 2; Is = 64; Ds = 32; Nl = 30; }
                else if (Magic3 == 0x4D5A)
                {
                    V = 3; Is = 64; Ds = 64; Nl = 60;
                    Bs = ReadU16(Data, Sb + 28, Endian);
                    if ((Bs != 1024) && (Bs != 2048) && (Bs != 4096))
                        continue;
                }
                else
                    continue;

                uint Ni = (V == 3) ? ReadU32(Data, Sb + 0, Endian) : ReadU16(Data, Sb + 0, Endian);
                int Imap = ReadU16(Data, Sb + ((V == 3) ? 6 : 4), Endian);
                int Zmap = ReadU16(Data, Sb + ((V == 3) ? 8 : 6), Endian);
                int Fdz = ReadU16(Data, Sb + ((V == 3) ? 10 : 8), Endian);
                int Log = ReadU16(Data, Sb + ((V == 3) ? 12 : 10), Endian);

                if ((Ni == 0) || (Imap == 0) || (Zmap == 0) || (Fdz <= 4) || (Log != 0))
                    continue;

                BigEndian = Endian;
                Version = V;
                BlockSize = Bs;
                InodeSize = Is;
                DirSize = Ds;
                NameLen = Nl;
                ImapBlocks = Imap;
                ZmapBlocks = Zmap;
                FirstDataZone = Fdz;
                return true;
            }

            return false;
        }

        private ushort ReadU16(long Offset) => ReadU16(Data, Offset, BigEndian);

        private uint ReadU32(long Offset) => ReadU32(Data, Offset, BigEndian);

        private static ushort ReadU16(byte[] Data, long Offset, bool BigEndian)
        {
            int O = (int)Offset;
            return BigEndian
                ? (ushort)((Data[O] << 8) | Data[O + 1])
                : (ushort)(Data[O] | (Data[O + 1] << 8));
        }

        private static uint ReadU32(byte[] Data, long Offset, bool BigEndian)
        {
            int O = (int)Offset;
            return BigEndian
                ? (uint)((Data[O] << 24) | (Data[O + 1] << 16) | (Data[O + 2] << 8) | Data[O + 3])
                : (uint)(Data[O] | (Data[O + 1] << 8) | (Data[O + 2] << 16) | (Data[O + 3] << 24));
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
