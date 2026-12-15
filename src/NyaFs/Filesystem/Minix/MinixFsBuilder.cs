using NyaFs.Filesystem.Universal;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NyaFs.Filesystem.Minix
{
    /// <summary>
    /// Writes Minix v1/v2/v3 filesystems. The layout follows mkfs.minix: 1 KiB
    /// blocks, block 0 reserved, the superblock in block 1, then the inode
    /// bitmap, the zone bitmap, the inode table and finally the data zones.
    /// Inode and zone counts use the mkfs defaults (one inode per three zones
    /// for small volumes) and the same rounding, so freshly built images have
    /// the same geometry as a mkfs.minix image of the same size.
    /// </summary>
    public sealed class MinixFsBuilder : IFilesystemBuilder, IFilesystemStreamBuilder
    {
        public const int BlockSize = 1024;
        private const int BitsPerBlock = BlockSize * 8;
        private const int DirectCount = 7;
        private const int MinBlocks = 10;

        private const int SIfDir = 0x4000;
        private const int SIfReg = 0x8000;
        private const int SIfLink = 0xA000;
        private const int SIfChar = 0x2000;
        private const int SIfBlock = 0x6000;
        private const int SIfFifo = 0x1000;
        private const int SIfSock = 0xC000;

        private enum Kind
        {
            Dir,
            File,
            SymLink,
            Char,
            Block,
            Fifo,
            Socket
        }

        private sealed class Node
        {
            public string Path;
            public string Name;
            public Kind Kind;
            public uint Perm;
            public uint Uid;
            public uint Gid;
            public byte[] Content;
            public uint Major;
            public uint Minor;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();
            public uint Ino;
            public uint Nlink;
            public uint Size;
            public uint[] Zones;
        }

        private readonly int Version;
        private readonly int NameLength;
        private readonly int DirSize;
        private readonly int InodeSize;
        private readonly int InodesPerBlock;
        private readonly int PtrSize;
        private readonly long VolumeBytes;
        private readonly long RequestedInodes;
        private readonly uint Now;

        private readonly List<Node> Nodes = new List<Node>();
        private readonly Dictionary<string, Node> ByPath = new Dictionary<string, Node>(StringComparer.Ordinal);
        private Node Root;

        private byte[] Image;
        private int Zones;
        private long Inodes;
        private int ImapBlocks;
        private int ZmapBlocks;
        private int InodeBlocks;
        private int FirstDataZone;
        private uint NextZone;

        /// <param name="Version">1, 2 or 3.</param>
        /// <param name="NameLength">14 or 30 for v1/v2, 60 for v3.</param>
        /// <param name="VolumeBytes">Total image size in bytes (floored to 1 KiB blocks).</param>
        /// <param name="Inodes">Requested inode count; 0 uses the mkfs default.</param>
        public MinixFsBuilder(int Version = 3, int NameLength = 0, long VolumeBytes = 0,
            long Inodes = 0)
        {
            if ((Version < 1) || (Version > 3))
                throw new ArgumentOutOfRangeException(nameof(Version), "Minix version must be 1, 2 or 3");

            if ((Version == 3) && (NameLength != 0) && (NameLength != 60))
                throw new ArgumentOutOfRangeException(nameof(NameLength),
                    "Minix v3 uses 60-character names");
            if ((Version != 3) && (NameLength != 0) && (NameLength != 14) && (NameLength != 30))
                throw new ArgumentOutOfRangeException(nameof(NameLength),
                    "Minix v1/v2 names are 14 or 30 characters");

            if (NameLength == 0)
                NameLength = (Version == 3) ? 60 : 30;

            if (VolumeBytes < 0)
                throw new ArgumentOutOfRangeException(nameof(VolumeBytes));

            if (Inodes < 0)
                throw new ArgumentOutOfRangeException(nameof(Inodes));

            this.Version = Version;
            this.NameLength = NameLength;
            DirSize = NameLength + ((Version == 3) ? 4 : 2);
            InodeSize = (Version == 1) ? 32 : 64;
            InodesPerBlock = BlockSize / InodeSize;
            PtrSize = (Version == 1) ? 2 : 4;
            this.VolumeBytes = VolumeBytes;
            this.RequestedInodes = Inodes;
            Now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }

        public int Blocks => Zones;
        public int InodeCount => (int)Inodes;
        public int DataZone => FirstDataZone;

        public void Directory(string Path, uint User, uint Group, uint Mode) =>
            Add(Path, Kind.Dir, User, Group, Mode, null);

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode) =>
            Add(Path, Kind.File, User, Group, Mode, Content ?? Array.Empty<byte>());

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            Add(Path, Kind.SymLink, User, Group, Mode,
                Encoding.UTF8.GetBytes(Target ?? ""));

        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode)
        {
            var N = Add(Path, Kind.Char, User, Group, Mode, null);
            N.Major = Major;
            N.Minor = Minor;
        }

        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode)
        {
            var N = Add(Path, Kind.Block, User, Group, Mode, null);
            N.Major = Major;
            N.Minor = Minor;
        }

        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Add(Path, Kind.Fifo, User, Group, Mode, null);

        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Add(Path, Kind.Socket, User, Group, Mode, null);

        private Node Add(string Path, Kind Kind, uint User, uint Group, uint Mode, byte[] Content)
        {
            string Normalized = Normalize(Path);
            if (ByPath.ContainsKey(Normalized))
                throw new InvalidOperationException("Minix: duplicate path " + Path);

            var Node = new Node
            {
                Path = Normalized,
                Name = NameOf(Normalized),
                Kind = Kind,
                Perm = Mode & 0xFFF,
                Uid = User,
                Gid = Group,
                Content = Content
            };

            if (Normalized.Length == 0)
            {
                if (Kind != Kind.Dir)
                    throw new InvalidOperationException("Minix: the root element must be a directory");

                Root = Node;
            }
            else
            {
                string ParentPath = ParentOf(Normalized);
                if (!ByPath.TryGetValue(ParentPath, out Node Parent) || (Parent.Kind != Kind.Dir))
                    throw new InvalidOperationException(
                        "Minix: parent directory does not exist for " + Path);

                Node.Parent = Parent;
                Parent.Children.Add(Node);
            }

            ByPath[Normalized] = Node;
            return Node;
        }

        public byte[] GetFilesystemImage()
        {
            if (Root == null)
                throw new InvalidOperationException("Minix: root directory is not defined");

            Prepare();
            Nodes.Clear();
            Assign(Root);

            Image = new byte[checked(Zones * BlockSize)];
            NextZone = (uint)FirstDataZone;
            AllocateTree(Root);

            WriteSuperblock();
            WriteBitmaps();
            WriteInodeTable();

            return Image;
        }

        public void WriteFilesystemImage(Stream Output)
        {
            var Data = GetFilesystemImage();
            Output.Write(Data, 0, Data.Length);
        }

        private void Prepare()
        {
            long Blocks = VolumeBytes / BlockSize;
            if (Blocks < MinBlocks)
                Blocks = MinBlocks;

            if (Version == 1)
                Blocks = Math.Min(Blocks, 0xFFFF);

            if (Blocks > int.MaxValue / BlockSize)
                throw new InvalidOperationException(
                    "Minix: image is too large for an in-memory build");

            Zones = (int)Blocks;

            long Wanted = (RequestedInodes > 0) ? RequestedInodes : DefaultInodes(Blocks);
            Wanted = ((Wanted + InodesPerBlock - 1) / InodesPerBlock) * InodesPerBlock;
            if (Wanted < InodesPerBlock)
                Wanted = InodesPerBlock;
            if (Version == 1)
                Wanted = Math.Min(Wanted, 0xFFFF);

            Inodes = Wanted;
            ImapBlocks = (int)((Inodes + 1 + BitsPerBlock - 1) / BitsPerBlock);
            InodeBlocks = (int)((Inodes + InodesPerBlock - 1) / InodesPerBlock);

            // mkfs.minix: UPPER(blocks - (1 + imap + inode_blocks), BITS_PER_BLOCK + 1)
            long ZmapSource = Blocks - (1 + ImapBlocks + InodeBlocks);
            if (ZmapSource < 1)
                ZmapSource = 1;
            ZmapBlocks = (int)((ZmapSource + (BitsPerBlock + 1) - 1) / (BitsPerBlock + 1));
            if (ZmapBlocks < 1)
                ZmapBlocks = 1;

            FirstDataZone = 2 + ImapBlocks + ZmapBlocks + InodeBlocks;
            while ((long)Zones - FirstDataZone + 1 > (long)ZmapBlocks * BitsPerBlock)
            {
                ZmapBlocks++;
                FirstDataZone = 2 + ImapBlocks + ZmapBlocks + InodeBlocks;
            }

            if (FirstDataZone + 1 >= Zones)
                throw new InvalidOperationException(
                    "Minix: the volume is too small for " + Inodes + " inodes");
        }

        private static long DefaultInodes(long Blocks)
        {
            long Inodes;
            if (Blocks > 2048 * 1024)
                Inodes = Blocks / 16;
            else if (Blocks > 512 * 1024)
                Inodes = Blocks / 8;
            else
                Inodes = Blocks / 3;

            return (Inodes < 1) ? 1 : Inodes;
        }

        private uint Assign(Node Node)
        {
            Node.Ino = (uint)(Nodes.Count + 1);
            Nodes.Add(Node);

            if (Node.Kind == Kind.Dir)
            {
                uint Subdirs = 0;
                foreach (var Child in Node.Children)
                    if (Child.Kind == Kind.Dir)
                        Subdirs++;
                Node.Nlink = 2 + Subdirs;
            }
            else
                Node.Nlink = 1;

            foreach (var Child in Node.Children)
                Assign(Child);

            return Node.Ino;
        }

        private void AllocateTree(Node Node)
        {
            if (Node.Kind == Kind.Dir)
                Allocate(Node, DirectoryData(Node), true);
            else if ((Node.Kind == Kind.File) || (Node.Kind == Kind.SymLink))
                Allocate(Node, Node.Content, false);
            else
            {
                Node.Zones = new uint[(Version == 1) ? 9 : 10];
                if ((Node.Kind == Kind.Char) || (Node.Kind == Kind.Block))
                    Node.Zones[0] = ((Node.Major & 0xFF) << 8) | (Node.Minor & 0xFF);
                Node.Size = 0;
            }

            foreach (var Child in Node.Children)
                AllocateTree(Child);
        }

        private byte[] DirectoryData(Node Dir)
        {
            int Count = 2 + Dir.Children.Count;
            var Data = new byte[Count * DirSize];

            WriteDirEntry(Data, 0, Dir.Ino, ".");
            WriteDirEntry(Data, DirSize, (Dir.Parent != null) ? Dir.Parent.Ino : Dir.Ino, "..");
            for (int I = 0; I < Dir.Children.Count; I++)
                WriteDirEntry(Data, (2 + I) * DirSize, Dir.Children[I].Ino, Dir.Children[I].Name);

            return Data;
        }

        private void WriteDirEntry(byte[] Data, int Offset, uint Ino, string Name)
        {
            int NameOffset = Offset + ((Version == 3) ? 4 : 2);
            int Max = DirSize - ((Version == 3) ? 4 : 2);

            if (Version == 3)
                PutU32(Data, Offset, Ino);
            else
                PutU16(Data, Offset, (ushort)Ino);

            var Bytes = Encoding.UTF8.GetBytes(Name);
            if (Bytes.Length > Max)
                throw new InvalidOperationException(
                    "Minix: name '" + Name + "' is too long (max " + Max + " bytes)");

            Array.Copy(Bytes, 0, Data, NameOffset, Bytes.Length);
        }

        private void Allocate(Node Node, byte[] Data, bool IsDirectory)
        {
            int Blocks = (Data.Length + BlockSize - 1) / BlockSize;
            int Index = (Version == 1) ? 9 : 10;
            int PerBlock = BlockSize / PtrSize;
            int Indirect = IndirectBlocks(Blocks, PerBlock);

            if (NextZone + Blocks + Indirect > (uint)Zones)
                throw new InvalidOperationException(
                    "Minix: the volume is too small for the requested files");

            var DataZones = new uint[Blocks];
            for (int I = 0; I < Blocks; I++)
                DataZones[I] = NextZone++;

            for (int I = 0; I < Blocks; I++)
            {
                int Length = Math.Min(BlockSize, Data.Length - I * BlockSize);
                Array.Copy(Data, I * BlockSize, Image, (long)DataZones[I] * BlockSize, Length);
            }

            Node.Zones = new uint[Index];
            Node.Size = (uint)Data.Length;

            int Direct = Math.Min(DirectCount, Blocks);
            for (int I = 0; I < Direct; I++)
                Node.Zones[I] = DataZones[I];

            int Done = DirectCount;
            int Remaining = Blocks - Done;

            if (Remaining > 0)
            {
                uint Ind = NextZone++;
                Node.Zones[7] = Ind;
                int Count = Math.Min(PerBlock, Remaining);
                WritePointers(Ind, DataZones, Done, Count);
                Done += Count;
                Remaining -= Count;
            }

            if (Remaining > 0)
            {
                uint Dind = NextZone++;
                Node.Zones[8] = Dind;
                int IndirectBlocksNeeded = (Remaining + PerBlock - 1) / PerBlock;
                for (int I = 0; I < IndirectBlocksNeeded; I++)
                {
                    uint Ind = NextZone++;
                    WritePointer(Dind, I, Ind);
                    int Count = Math.Min(PerBlock, Remaining - I * PerBlock);
                    WritePointers(Ind, DataZones, Done, Count);
                    Done += Count;
                }
                Remaining -= Math.Min(Remaining, IndirectBlocksNeeded * PerBlock);
            }

            if (Remaining > 0)
            {
                if (Version == 1)
                    throw new InvalidOperationException("Minix v1 files are too large");

                uint Tind = NextZone++;
                Node.Zones[9] = Tind;
                int PerSquare = PerBlock * PerBlock;
                int DoubleBlocks = (Remaining + PerSquare - 1) / PerSquare;
                for (int I = 0; I < DoubleBlocks; I++)
                {
                    uint Dind = NextZone++;
                    WritePointer(Tind, I, Dind);
                    int InThis = Math.Min(PerSquare, Remaining - I * PerSquare);
                    int SingeBlocks = (InThis + PerBlock - 1) / PerBlock;
                    for (int J = 0; J < SingeBlocks; J++)
                    {
                        uint Ind = NextZone++;
                        WritePointer(Dind, J, Ind);
                        int Count = Math.Min(PerBlock, InThis - J * PerBlock);
                        WritePointers(Ind, DataZones, Done, Count);
                        Done += Count;
                    }
                }
            }

            if (IsDirectory && (Data.Length % DirSize != 0))
                throw new InvalidOperationException("Minix: directory data is not aligned");
        }

        private static int IndirectBlocks(int Blocks, int PerBlock)
        {
            int Remaining = Blocks - DirectCount;
            if (Remaining <= 0)
                return 0;

            int Count = 1;                                  // single indirect root
            Remaining -= Math.Min(PerBlock, Remaining);
            if (Remaining <= 0)
                return Count;

            Count++;                                        // double indirect root
            int Singles = (Remaining + PerBlock - 1) / PerBlock;
            Count += Singles;
            Remaining -= Math.Min(Remaining, Singles * PerBlock);
            if (Remaining <= 0)
                return Count;

            Count++;                                        // triple indirect root
            int PerSquare = PerBlock * PerBlock;
            int Doubles = (Remaining + PerSquare - 1) / PerSquare;
            Count += Doubles;
            for (int I = 0; I < Doubles; I++)
            {
                int InThis = Math.Min(PerSquare, Remaining - I * PerSquare);
                Count += (InThis + PerBlock - 1) / PerBlock;
            }

            return Count;
        }

        private void WritePointers(uint Zone, uint[] DataZones, int Start, int Count)
        {
            for (int I = 0; I < Count; I++)
                WritePointer(Zone, I, DataZones[Start + I]);
        }

        private void WritePointer(uint Zone, int Slot, uint Value)
        {
            long Offset = (long)Zone * BlockSize + (long)Slot * PtrSize;
            if (Version == 1)
                PutU16(Image, Offset, (ushort)Value);
            else
                PutU32(Image, Offset, Value);
        }

        private void WriteSuperblock()
        {
            long Sb = BlockSize;
            if (Version == 3)
            {
                PutU32(Image, Sb + 0, (uint)Inodes);
                PutU16(Image, Sb + 4, 0);
                PutU16(Image, Sb + 6, (ushort)ImapBlocks);
                PutU16(Image, Sb + 8, (ushort)ZmapBlocks);
                PutU16(Image, Sb + 10, (ushort)FirstDataZone);
                PutU16(Image, Sb + 12, 0);
                PutU16(Image, Sb + 14, 0);
                PutU32(Image, Sb + 16, 0x7FFFFFFFu);
                PutU32(Image, Sb + 20, (uint)Zones);
                PutU16(Image, Sb + 24, 0x4D5A);
                PutU16(Image, Sb + 26, 0);
                PutU16(Image, Sb + 28, BlockSize);
                Image[Sb + 30] = 0;
                Image[Sb + 31] = 0;
            }
            else
            {
                PutU16(Image, Sb + 0, (ushort)Inodes);
                PutU16(Image, Sb + 2, (Version == 1) ? (ushort)Zones : (ushort)0);
                PutU16(Image, Sb + 4, (ushort)ImapBlocks);
                PutU16(Image, Sb + 6, (ushort)ZmapBlocks);
                PutU16(Image, Sb + 8, (ushort)FirstDataZone);
                PutU16(Image, Sb + 10, 0);
                PutU32(Image, Sb + 12, (Version == 1) ? 268966912u : 0x7FFFFFFFu);
                PutU16(Image, Sb + 16, (ushort)((Version == 1)
                    ? ((NameLength == 30) ? 0x138F : 0x137F)
                    : ((NameLength == 30) ? 0x2478 : 0x2468)));
                PutU16(Image, Sb + 18, 1);
                if (Version == 2)
                    PutU32(Image, Sb + 20, (uint)Zones);
            }
        }

        private void WriteBitmaps()
        {
            long Imap = 2L * BlockSize;
            for (long I = 0; I < (long)ImapBlocks * BlockSize; I++)
                Image[(int)(Imap + I)] = 0xFF;

            for (uint Ino = 1; Ino <= Inodes; Ino++)
                ClearBit(Imap, Ino);
            foreach (var Node in Nodes)
                SetBit(Imap, Node.Ino);

            long Zmap = (2L + ImapBlocks) * BlockSize;
            for (long I = 0; I < (long)ZmapBlocks * BlockSize; I++)
                Image[(int)(Zmap + I)] = 0xFF;

            for (long Zone = FirstDataZone; Zone < Zones; Zone++)
                ClearBit(Zmap, (uint)(Zone - FirstDataZone + 1));
            for (long Zone = FirstDataZone; Zone < NextZone; Zone++)
                SetBit(Zmap, (uint)(Zone - FirstDataZone + 1));
        }

        private void WriteInodeTable()
        {
            long Base = (2L + ImapBlocks + ZmapBlocks) * BlockSize;
            foreach (var Node in Nodes)
            {
                int Offset = (int)(Base + ((long)Node.Ino - 1) * InodeSize);
                ushort Type = TypeBits(Node.Kind);
                ushort Mode = (ushort)(Type | Node.Perm);

                if (Version == 1)
                {
                    PutU16(Image, Offset + 0, Mode);
                    PutU16(Image, Offset + 2, (ushort)Node.Uid);
                    PutU32(Image, Offset + 4, Node.Size);
                    PutU32(Image, Offset + 8, Now);
                    Image[Offset + 12] = (byte)Node.Gid;
                    Image[Offset + 13] = (byte)Node.Nlink;
                    for (int I = 0; I < 9; I++)
                        PutU16(Image, Offset + 14 + I * 2,
                            (ushort)((I < Node.Zones.Length) ? Node.Zones[I] : 0));
                }
                else
                {
                    PutU16(Image, Offset + 0, Mode);
                    PutU16(Image, Offset + 2, (ushort)Node.Nlink);
                    PutU16(Image, Offset + 4, (ushort)Node.Uid);
                    PutU16(Image, Offset + 6, (ushort)Node.Gid);
                    PutU32(Image, Offset + 8, Node.Size);
                    PutU32(Image, Offset + 12, Now);
                    PutU32(Image, Offset + 16, Now);
                    PutU32(Image, Offset + 20, Now);
                    for (int I = 0; I < 10; I++)
                        PutU32(Image, Offset + 24 + I * 4,
                            (I < Node.Zones.Length) ? Node.Zones[I] : 0);
                }
            }
        }

        private static ushort TypeBits(Kind Kind)
        {
            switch (Kind)
            {
                case Kind.Dir: return SIfDir;
                case Kind.File: return SIfReg;
                case Kind.SymLink: return SIfLink;
                case Kind.Char: return SIfChar;
                case Kind.Block: return SIfBlock;
                case Kind.Fifo: return SIfFifo;
                case Kind.Socket: return SIfSock;
                default: return SIfReg;
            }
        }

        private void SetBit(long Base, uint Bit)
        {
            long Offset = Base + (Bit >> 3);
            Image[Offset] |= (byte)(1 << (int)(Bit & 7));
        }

        private void ClearBit(long Base, uint Bit)
        {
            long Offset = Base + (Bit >> 3);
            Image[Offset] &= (byte)~(1 << (int)(Bit & 7));
        }

        private static string Normalize(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == "/") || (Path == "."))
                return "";

            string Result = Path.Replace('\\', '/').Trim();
            if (Result.StartsWith("/", StringComparison.Ordinal))
                Result = Result.Substring(1);
            return Result.TrimEnd('/');
        }

        private static string ParentOf(string Path)
        {
            int Pos = Path.LastIndexOf('/');
            return (Pos < 0) ? "" : Path.Substring(0, Pos);
        }

        private static string NameOf(string Path)
        {
            int Pos = Path.LastIndexOf('/');
            return (Pos < 0) ? Path : Path.Substring(Pos + 1);
        }

        private static void PutU16(byte[] Data, long Offset, ushort Value)
        {
            int O = (int)Offset;
            Data[O + 0] = (byte)(Value & 0xFF);
            Data[O + 1] = (byte)((Value >> 8) & 0xFF);
        }

        private static void PutU32(byte[] Data, long Offset, uint Value)
        {
            int O = (int)Offset;
            Data[O + 0] = (byte)(Value & 0xFF);
            Data[O + 1] = (byte)((Value >> 8) & 0xFF);
            Data[O + 2] = (byte)((Value >> 16) & 0xFF);
            Data[O + 3] = (byte)((Value >> 24) & 0xFF);
        }
    }
}
