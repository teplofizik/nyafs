using NyaFs.Filesystem.SquashFs.Types;
using NyaFs.Filesystem.Universal;
using NyaIO.Data;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace NyaFs.Filesystem.SquashFs
{
    /// <summary>
    /// Writer for the legacy SquashFS 3.x on-disk format.  Supports both byte
    /// orders, gzip and the sqlzma LZMA layout.  Directory inodes are always
    /// written in the extended (LDIR) form, which keeps the inode size fixed and
    /// avoids index entries.
    /// </summary>
    public class SquashFs3Builder : IFilesystemBuilder
    {
        private const uint InvalidFragment = 0xFFFFFFFFu;
        private const uint InvalidTable = 0xFFFFFFFFu;

        private readonly bool BigEndian;
        private readonly bool Lzma;
        private readonly bool Version2;
        private readonly bool Version1;
        private readonly uint BlockSize;
        private readonly uint BlockLog;
        private readonly uint Now;
        private readonly Compression.BaseCompressor Compressor;

        private readonly Node Root;
        private readonly List<Node> Nodes = new List<Node>();
        private readonly List<uint> UidList = new List<uint>();
        private readonly List<uint> GidList = new List<uint>();
        private readonly List<FragmentInfo> Fragments = new List<FragmentInfo>();

        private byte[] BuiltImage = null;

        private sealed class Node
        {
            public string Name = "";
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();

            public Types.SqInodeType Type = Types.SqInodeType.BasicDirectory;
            public uint Mode;
            public uint User;
            public uint Group;

            public byte[] Content;
            public string Target;
            public uint Major;
            public uint Minor;

            public uint Number;

            public int InodeBlockIndex;
            public uint InodeOffset;
            public ulong InodeBlockStart;

            public ulong DataStart;
            public uint[] BlockSizes = new uint[0];
            public uint FragmentIndex = InvalidFragment;
            public uint FragmentOffset;

            public int DirBlockIndex;
            public uint DirOffset;
            public uint DirSize;
            public uint DirStartBlock;
        }

        private sealed class FragmentInfo
        {
            public ulong Start;
            public uint Size;
            public bool Compressed;
        }

        private sealed class DirItem
        {
            public string Name;
            public uint Offset;
            public uint Block;
            public uint Type;
            public uint Inode;
            public uint InodeOffset;
        }

        public SquashFs3Builder(Types.SqCompressionType Compression, uint BlockSize, bool BigEndian)
            : this(Compression, BlockSize, BigEndian, false, false)
        {
        }

        public SquashFs3Builder(Types.SqCompressionType Compression, uint BlockSize, bool BigEndian, bool Version2)
            : this(Compression, BlockSize, BigEndian, Version2, false)
        {
        }

        public SquashFs3Builder(Types.SqCompressionType Compression, uint BlockSize, bool BigEndian, bool Version2, bool Version1)
        {
            this.BigEndian = BigEndian;
            this.Version2 = Version2;
            this.Version1 = Version1;
            Lzma = !Version2 && !Version1 && (Compression == Types.SqCompressionType.Lzma);
            Compressor = Lzma ? new Compression.Lzma() : (Compression.BaseCompressor)new Compression.Gzip();

            uint Max;
            if (Version1) Max = 32768u;
            else if (Version2 || Lzma) Max = 1048576u;
            else Max = 32768u;

            var Size = Math.Min(BlockSize == 0 ? 0x20000u : BlockSize, Max);
            if (Size < 4096)
                Size = 4096;

            // Round down to a power of two.
            uint Power = 4096;
            while ((Power << 1) <= Size)
                Power <<= 1;

            this.BlockSize = Power;
            uint Log = 0;
            while ((1u << (int)Log) < this.BlockSize)
                Log++;
            BlockLog = Log;
            Now = Universal.Helper.FsHelper.ConvertToUnixTimestamp(DateTime.Now);

            Root = new Node
            {
                Name = "",
                Type = Types.SqInodeType.BasicDirectory,
                Mode = 0x1ED
            };
            Nodes.Add(Root);
        }

        public void Directory(string Path, uint User, uint Group, uint Mode)
        {
            var Dir = EnsureDir(Path);
            Dir.User = User;
            Dir.Group = Group;
            Dir.Mode = Mode;
        }

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode)
        {
            var N = Add(Path, Types.SqInodeType.BasicFile, User, Group, Mode);
            N.Content = Content ?? new byte[0];
        }

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode)
        {
            var N = Add(Path, Types.SqInodeType.BasicSymlink, User, Group, Mode);
            N.Target = Target ?? "";
        }

        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode)
        {
            var N = Add(Path, Types.SqInodeType.BasicBlockDevice, User, Group, Mode);
            N.Major = Major;
            N.Minor = Minor;
        }

        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode)
        {
            var N = Add(Path, Types.SqInodeType.BasicCharDevice, User, Group, Mode);
            N.Major = Major;
            N.Minor = Minor;
        }

        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Add(Path, Types.SqInodeType.BasicFifo, User, Group, Mode);

        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Add(Path, Types.SqInodeType.BasicSocket, User, Group, Mode);

        private static string[] Parts(string Path)
        {
            if (string.IsNullOrEmpty(Path) || (Path == "/"))
                return new string[0];

            return Path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private Node EnsureDir(string Path)
        {
            var Current = Root;
            foreach (var Part in Parts(Path))
            {
                var Next = Current.Children.FirstOrDefault(C => (C.Name == Part) && (C.Type == Types.SqInodeType.BasicDirectory));
                if (Next == null)
                {
                    Next = new Node
                    {
                        Name = Part,
                        Parent = Current,
                        Type = Types.SqInodeType.BasicDirectory,
                        Mode = 0x1ED
                    };
                    Current.Children.Add(Next);
                    Nodes.Add(Next);
                }
                Current = Next;
            }

            return Current;
        }

        private Node Add(string Path, Types.SqInodeType Type, uint User, uint Group, uint Mode)
        {
            var PartsList = Parts(Path);
            if (PartsList.Length == 0)
                throw new ArgumentException($"SquashFs3: invalid path '{Path}'");

            var ParentPath = "/" + string.Join("/", PartsList.Take(PartsList.Length - 1));
            var Parent = EnsureDir(ParentPath);
            var Name = PartsList[PartsList.Length - 1];

            var Existing = Parent.Children.FirstOrDefault(C => C.Name == Name);
            if (Existing != null)
            {
                Existing.Type = Type;
                Existing.User = User;
                Existing.Group = Group;
                Existing.Mode = Mode;
                return Existing;
            }

            var N = new Node
            {
                Name = Name,
                Parent = Parent,
                Type = Type,
                User = User,
                Group = Group,
                Mode = Mode
            };
            Parent.Children.Add(N);
            Nodes.Add(N);
            return N;
        }

        public byte[] GetFilesystemImage()
        {
            if (BuiltImage != null)
                return BuiltImage;

            AssignNumbers();
            BuildIds();

            var Dst = new Builder.ListSink();
            Dst.AddRange(new byte[0x77]); // superblock placeholder

            BuildData(Dst);

            var InodeBlocks = BuildInodeBlocks();
            AssignInodeRefs(InodeBlocks);

            var DirBlocks = BuildDirBlocks();
            var DirStarts = BlockStarts(DirBlocks);
            foreach (var N in Nodes)
                if (IsDir(N))
                    N.DirStartBlock = GetDirStart(N, DirStarts);

            PatchDirInodes(InodeBlocks);

            ulong InodeTableStart = Convert.ToUInt64(Dst.Count);
            WriteMetadataTable(Dst, InodeBlocks);

            ulong DirectoryTableStart = Convert.ToUInt64(Dst.Count);
            WriteMetadataTable(Dst, DirBlocks);

            ulong FragmentTableStart = WriteFragmentTable(Dst);
            ulong UidStart = Convert.ToUInt64(Dst.Count);
            foreach (var Id in UidList)
                Dst.AddRange(U32(Id));
            ulong GidStart = Convert.ToUInt64(Dst.Count);
            foreach (var Id in GidList)
                Dst.AddRange(U32(Id));

            ulong BytesUsed = Convert.ToUInt64(Dst.Count);
            var Superblock = BuildSuperblock(BytesUsed, UidStart, GidStart, InodeTableStart,
                DirectoryTableStart, FragmentTableStart);
            Dst.WriteAt(0, Superblock);

            BuiltImage = Dst.ToArray();
            return BuiltImage;
        }

        private bool IsDir(Node N) =>
            (N.Type == Types.SqInodeType.BasicDirectory) || (N.Type == Types.SqInodeType.ExtendedDirectory);

        private void AssignNumbers()
        {
            for (int i = 0; i < Nodes.Count; i++)
                Nodes[i].Number = Convert.ToUInt32(i + 1);
        }

        private void BuildIds()
        {
            UidList.Clear();
            GidList.Clear();
            foreach (var N in Nodes)
            {
                if (!UidList.Contains(N.User))
                    UidList.Add(N.User);
                // 1.x encodes "gid == uid" as gid index 15, so such groups do not
                // occupy a slot in the 15-entry gid table.
                if ((!Version1 || (N.User != N.Group)) && !GidList.Contains(N.Group))
                    GidList.Add(N.Group);
            }

            if (Version1)
            {
                if (UidList.Count > 48)
                    throw new ArgumentException("SquashFS 1.x supports at most 48 distinct uid values");
                if (GidList.Count > 15)
                    throw new ArgumentException("SquashFS 1.x supports at most 15 distinct gid values");
            }
            else if ((UidList.Count > 255) || (GidList.Count > 255))
                throw new ArgumentException("SquashFS 2.x/3.x supports at most 255 distinct uid/gid values");
        }

        private uint UidIndex(uint User) => Convert.ToUInt32(UidList.IndexOf(User));
        private uint GidIndex(uint Group) => Convert.ToUInt32(GidList.IndexOf(Group));

        private bool BlockList32 => Version2 || Lzma;

        private void BuildData(Builder.ListSink Dst)
        {
            var Pending = new List<byte>();
            uint PendingIndex = 0;

            foreach (var N in Nodes)
            {
                if (N.Type != Types.SqInodeType.BasicFile)
                    continue;

                var Content = N.Content ?? new byte[0];
                N.DataStart = Convert.ToUInt64(Dst.Count);

                if (Version1)
                {
                    // 1.x has no fragments: every block, including the last
                    // partial one, is stored in the data area with a u16 length.
                    var Blocks = (Content.Length + (int)BlockSize - 1) / (int)BlockSize;
                    N.BlockSizes = new uint[Blocks];

                    for (int i = 0; i < Blocks; i++)
                    {
                        var Len = Math.Min((int)BlockSize, Content.Length - i * (int)BlockSize);
                        var Raw = new byte[Len];
                        Array.Copy(Content, i * (int)BlockSize, Raw, 0, Len);

                        var Compressed = Compressor.Compress(Raw);
                        var Uncompressed = (Compressed == null) || (Compressed.Length >= Raw.Length);
                        var Stored = Uncompressed ? Raw : Compressed;
                        if (Stored.Length > 0x8000)
                            throw new ArgumentException("SquashFs1: data block is too large");

                        N.BlockSizes[i] = Uncompressed
                            ? (0x8000u | Convert.ToUInt32(Stored.Length))
                            : Convert.ToUInt32(Stored.Length);

                        Dst.AddRange(Stored);
                    }

                    N.FragmentIndex = InvalidFragment;
                    continue;
                }

                var FullBlocks = Content.Length / (int)BlockSize;
                N.BlockSizes = new uint[FullBlocks];

                for (int i = 0; i < FullBlocks; i++)
                {
                    var Raw = new byte[BlockSize];
                    Array.Copy(Content, i * (int)BlockSize, Raw, 0, (int)BlockSize);

                    var Compressed = Compressor.Compress(Raw);
                    var Uncompressed = (Compressed == null) || (Compressed.Length >= Raw.Length);
                    var Stored = Uncompressed ? Raw : Compressed;
                    if (Stored.Length > 0xFFFFFF)
                        throw new ArgumentException("SquashFs3: data block is too large");

                    N.BlockSizes[i] = Uncompressed
                        ? (BlockList32 ? (0x01000000u | Convert.ToUInt32(Stored.Length))
                                       : (0x8000u | Convert.ToUInt32(Stored.Length)))
                        : Convert.ToUInt32(Stored.Length);

                    Dst.AddRange(Stored);
                }

                var Tail = Content.Length % (int)BlockSize;
                if (Tail > 0)
                {
                    if ((Pending.Count > 0) && (Pending.Count + Tail > BlockSize))
                        FlushFragment(Dst, Pending);

                    if (Pending.Count == 0)
                        PendingIndex = Convert.ToUInt32(Fragments.Count);

                    N.FragmentIndex = PendingIndex;
                    N.FragmentOffset = Convert.ToUInt32(Pending.Count);

                    var Part = new byte[Tail];
                    Array.Copy(Content, Content.Length - Tail, Part, 0, Tail);
                    Pending.AddRange(Part);
                }
                else
                    N.FragmentIndex = InvalidFragment;
            }

            FlushFragment(Dst, Pending);
        }

        private void FlushFragment(Builder.ListSink Dst, List<byte> Pending)
        {
            if (Pending.Count == 0)
                return;

            var Raw = Pending.ToArray();
            var Compressed = Compressor.Compress(Raw);
            var Uncompressed = (Compressed == null) || (Compressed.Length >= Raw.Length);
            var Stored = Uncompressed ? Raw : Compressed;

            Fragments.Add(new FragmentInfo
            {
                Start = Convert.ToUInt64(Dst.Count),
                Size = Convert.ToUInt32(Stored.Length),
                Compressed = !Uncompressed
            });

            Dst.AddRange(Stored);
            Pending.Clear();
        }

        private List<byte[]> BuildInodeBlocks()
        {
            var Blocks = new List<byte[]>();
            var Current = new List<byte>();

            foreach (var N in Nodes)
            {
                var Bytes = BuildInode(N);

                if ((Current.Count > 0) && (Current.Count + Bytes.Length > 0x2000))
                {
                    Blocks.Add(Current.ToArray());
                    Current.Clear();
                }

                N.InodeBlockIndex = Blocks.Count;
                N.InodeOffset = Convert.ToUInt32(Current.Count);

                int Pos = 0;
                while (Pos < Bytes.Length)
                {
                    if (Current.Count == 0x2000)
                    {
                        Blocks.Add(Current.ToArray());
                        Current.Clear();
                    }

                    int Space = 0x2000 - Current.Count;
                    int Take = Math.Min(Space, Bytes.Length - Pos);
                    for (int i = 0; i < Take; i++)
                        Current.Add(Bytes[Pos + i]);
                    Pos += Take;
                }
            }

            if (Current.Count > 0)
                Blocks.Add(Current.ToArray());

            return Blocks;
        }

        private static ulong[] BlockStarts(List<byte[]> Blocks)
        {
            var Res = new ulong[Blocks.Count];
            ulong Offset = 0;
            for (int i = 0; i < Blocks.Count; i++)
            {
                Res[i] = Offset;
                Offset += 2 + Convert.ToUInt64(Blocks[i].Length);
            }
            return Res;
        }

        private void AssignInodeRefs(List<byte[]> InodeBlocks)
        {
            var Starts = BlockStarts(InodeBlocks);
            foreach (var N in Nodes)
                N.InodeBlockStart = (N.InodeBlockIndex < Starts.Length) ? Starts[N.InodeBlockIndex] : 0;
        }

        private uint TypeValue(Node N)
        {
            switch (N.Type)
            {
                case Types.SqInodeType.BasicDirectory: return Version1 ? 1u : 8u; // 1.x basic dir, 2.x/3.x LDIR
                case Types.SqInodeType.BasicFile: return 2;
                case Types.SqInodeType.BasicSymlink: return 3;
                case Types.SqInodeType.BasicBlockDevice: return 4;
                case Types.SqInodeType.BasicCharDevice: return 5;
                case Types.SqInodeType.BasicFifo: return 6;
                case Types.SqInodeType.BasicSocket: return 7;
                default: return 2;
            }
        }

        private byte[] BuildInode(Node N)
        {
            if (Version1)
                return BuildInodeV1(N);

            if (Version2)
                return BuildInodeV2(N);

            if (IsDir(N))
                return BuildDirInode(N, 0, 0, 0);

            switch (N.Type)
            {
                case Types.SqInodeType.BasicFile:
                    {
                        var EntrySize = BlockList32 ? 4 : 2;
                        var Size = 32 + N.BlockSizes.Length * EntrySize;
                        var Res = new byte[Size];
                        WriteBase(Res, N, 2);

                        WriteU64(Res, 12, N.DataStart);
                        WriteU32(Res, 20, N.FragmentIndex);
                        WriteU32(Res, 24, N.FragmentOffset);
                        WriteU32(Res, 28, Convert.ToUInt32(N.Content?.Length ?? 0));

                        for (int i = 0; i < N.BlockSizes.Length; i++)
                        {
                            if (BlockList32)
                                WriteU32(Res, 32 + i * 4, N.BlockSizes[i]);
                            else
                                WriteU16(Res, 32 + i * 2, N.BlockSizes[i]);
                        }

                        return Res;
                    }

                case Types.SqInodeType.BasicSymlink:
                    {
                        var Target = Encoding.UTF8.GetBytes(N.Target ?? "");
                        var Res = new byte[18 + Target.Length];
                        WriteBase(Res, N, 3);
                        WriteU32(Res, 12, 1);
                        WriteU16(Res, 16, Convert.ToUInt32(Target.Length));
                        Array.Copy(Target, 0, Res, 18, Target.Length);
                        return Res;
                    }

                case Types.SqInodeType.BasicBlockDevice:
                case Types.SqInodeType.BasicCharDevice:
                    {
                        var Res = new byte[18];
                        WriteBase(Res, N, N.Type == Types.SqInodeType.BasicBlockDevice ? 4u : 5u);
                        WriteU32(Res, 12, 1);
                        WriteU16(Res, 16, (N.Major << 8) | (N.Minor & 0xFF));
                        return Res;
                    }

                case Types.SqInodeType.BasicFifo:
                case Types.SqInodeType.BasicSocket:
                    {
                        var Res = new byte[16];
                        WriteBase(Res, N, N.Type == Types.SqInodeType.BasicFifo ? 6u : 7u);
                        WriteU32(Res, 12, 1);
                        return Res;
                    }
            }

            throw new ArgumentException($"SquashFs3: unsupported inode type {N.Type}");
        }

        private void WriteBase(byte[] Data, Node N, uint Type)
        {
            WriteBits(Data, 0, 4, Type);
            WriteBits(Data, 4, 12, N.Mode & 0xFFF);
            WriteBits(Data, 16, 8, UidIndex(N.User));
            WriteBits(Data, 24, 8, GidIndex(N.Group));
            WriteU32(Data, 4, Now);
            WriteU32(Data, 8, N.Number);
        }

        private void WriteBaseV2(byte[] Data, Node N, uint Type)
        {
            WriteBits(Data, 0, 4, Type);
            WriteBits(Data, 4, 12, N.Mode & 0xFFF);
            WriteBits(Data, 16, 8, UidIndex(N.User));
            WriteBits(Data, 24, 8, GidIndex(N.Group));
        }

        private void WriteBaseV1(byte[] Data, Node N)
        {
            var UidIdx = UidIndex(N.User);
            var Bank = UidIdx / 16;
            var Uid4 = UidIdx % 16;
            var SameAsUid = N.User == N.Group;
            var Gid4 = SameAsUid ? 15u : GidIndex(N.Group);
            if (!SameAsUid && (Gid4 >= 15))
                throw new ArgumentException("SquashFs1: gid table overflow (max 15 entries, gid 15 means 'same as uid')");

            uint ActualType;
            switch (N.Type)
            {
                case Types.SqInodeType.BasicDirectory: ActualType = 1; break;
                case Types.SqInodeType.BasicFile: ActualType = 2; break;
                case Types.SqInodeType.BasicSymlink: ActualType = 3; break;
                case Types.SqInodeType.BasicBlockDevice: ActualType = 4; break;
                case Types.SqInodeType.BasicCharDevice: ActualType = 5; break;
                case Types.SqInodeType.BasicFifo: ActualType = 6; break;
                case Types.SqInodeType.BasicSocket: ActualType = 7; break;
                default: ActualType = 2; break;
            }

            uint Type;
            if (ActualType >= 6)
            {
                Type = 0; // IPC: real type and uid bank live in the IPC header
            }
            else
            {
                if (Bank > 2)
                    throw new ArgumentException("SquashFs1: uid table overflow (max 48 entries)");
                Type = Bank * 5 + ActualType;
            }

            WriteBits(Data, 0, 4, Type);
            WriteBits(Data, 4, 12, N.Mode & 0xFFF);
            WriteBits(Data, 16, 4, Uid4);
            WriteBits(Data, 20, 4, Gid4);

            if (ActualType >= 6)
            {
                WriteBits(Data, 24, 4, ActualType);
                WriteBits(Data, 28, 4, Bank);
            }
        }

        private byte[] BuildInodeV1(Node N)
        {
            if (IsDir(N))
                return BuildDirInodeV1(N, 0, 0, 0);

            switch (N.Type)
            {
                case Types.SqInodeType.BasicFile:
                    {
                        var Size = 15 + N.BlockSizes.Length * 2;
                        var Res = new byte[Size];
                        WriteBaseV1(Res, N);

                        WriteU32(Res, 3, Now);
                        WriteU32(Res, 7, Convert.ToUInt32(N.DataStart));
                        WriteU32(Res, 11, Convert.ToUInt32(N.Content?.Length ?? 0));

                        for (int i = 0; i < N.BlockSizes.Length; i++)
                            WriteU16(Res, 15 + i * 2, N.BlockSizes[i]);

                        return Res;
                    }

                case Types.SqInodeType.BasicSymlink:
                    {
                        var Target = Encoding.UTF8.GetBytes(N.Target ?? "");
                        var Res = new byte[5 + Target.Length];
                        WriteBaseV1(Res, N);
                        WriteU16(Res, 3, Convert.ToUInt32(Target.Length));
                        Array.Copy(Target, 0, Res, 5, Target.Length);
                        return Res;
                    }

                case Types.SqInodeType.BasicBlockDevice:
                case Types.SqInodeType.BasicCharDevice:
                    {
                        var Res = new byte[5];
                        WriteBaseV1(Res, N);
                        WriteU16(Res, 3, (N.Major << 8) | (N.Minor & 0xFF));
                        return Res;
                    }

                case Types.SqInodeType.BasicFifo:
                case Types.SqInodeType.BasicSocket:
                    {
                        var Res = new byte[4];
                        WriteBaseV1(Res, N);
                        return Res;
                    }
            }

            throw new ArgumentException($"SquashFs1: unsupported inode type {N.Type}");
        }

        private byte[] BuildDirInodeV1(Node N, uint DirStartBlock, uint DirOffset, uint DirSize)
        {
            if (DirSize > 0x7FFFF)
                throw new ArgumentException("SquashFs1: directory is too large");
            if (DirStartBlock > 0xFFFFFF)
                throw new ArgumentException("SquashFs1: directory table is too large");

            var Res = new byte[14];
            WriteBaseV1(Res, N);

            WriteBits(Res, 24, 19, DirSize);
            WriteBits(Res, 43, 13, DirOffset);
            WriteU32(Res, 7, Now);
            WriteBits(Res, 88, 24, DirStartBlock);
            return Res;
        }

        private byte[] BuildInodeV2(Node N)
        {
            if (IsDir(N))
                return BuildDirInodeV2(N, 0, 0, 0);

            switch (N.Type)
            {
                case Types.SqInodeType.BasicFile:
                    {
                        var Size = 24 + N.BlockSizes.Length * 4;
                        var Res = new byte[Size];
                        WriteBaseV2(Res, N, 2);

                        WriteU32(Res, 4, Now);
                        WriteU32(Res, 8, Convert.ToUInt32(N.DataStart));
                        WriteU32(Res, 12, N.FragmentIndex);
                        WriteU32(Res, 16, N.FragmentOffset);
                        WriteU32(Res, 20, Convert.ToUInt32(N.Content?.Length ?? 0));

                        for (int i = 0; i < N.BlockSizes.Length; i++)
                            WriteU32(Res, 24 + i * 4, N.BlockSizes[i]);

                        return Res;
                    }

                case Types.SqInodeType.BasicSymlink:
                    {
                        var Target = Encoding.UTF8.GetBytes(N.Target ?? "");
                        var Res = new byte[6 + Target.Length];
                        WriteBaseV2(Res, N, 3);
                        WriteU16(Res, 4, Convert.ToUInt32(Target.Length));
                        Array.Copy(Target, 0, Res, 6, Target.Length);
                        return Res;
                    }

                case Types.SqInodeType.BasicBlockDevice:
                case Types.SqInodeType.BasicCharDevice:
                    {
                        var Res = new byte[6];
                        WriteBaseV2(Res, N, N.Type == Types.SqInodeType.BasicBlockDevice ? 4u : 5u);
                        WriteU16(Res, 4, (N.Major << 8) | (N.Minor & 0xFF));
                        return Res;
                    }

                case Types.SqInodeType.BasicFifo:
                case Types.SqInodeType.BasicSocket:
                    {
                        var Res = new byte[4];
                        WriteBaseV2(Res, N, N.Type == Types.SqInodeType.BasicFifo ? 6u : 7u);
                        return Res;
                    }
            }

            throw new ArgumentException($"SquashFs2: unsupported inode type {N.Type}");
        }

        private byte[] BuildDirInodeV2(Node N, uint DirStartBlock, uint DirOffset, uint DirSize)
        {
            var Res = new byte[18];
            WriteBaseV2(Res, N, 8);

            WriteBits(Res, 32, 27, DirSize);
            WriteBits(Res, 59, 13, DirOffset);
            WriteU32(Res, 9, Now);
            WriteBits(Res, 104, 24, DirStartBlock);
            WriteBits(Res, 128, 16, 0); // no directory index entries
            return Res;
        }

        private byte[] BuildDirInode(Node N, uint DirStartBlock, uint DirOffset, uint DirSize)
        {
            var Res = new byte[31];
            WriteBase(Res, N, 8);

            WriteU32(Res, 12, Convert.ToUInt32(N.Children.Count + 2));
            WriteBits(Res, 128, 27, DirSize);
            WriteBits(Res, 155, 13, DirOffset);
            WriteU32(Res, 21, DirStartBlock);
            WriteBits(Res, 200, 16, 0); // no directory index entries
            WriteU32(Res, 27, (N.Parent ?? N).Number);
            return Res;
        }

        private List<byte[]> BuildDirBlocks()
        {
            var Blocks = new List<byte[]>();
            var Current = new List<byte>();

            foreach (var N in Nodes)
            {
                if (!IsDir(N))
                    continue;

                var Data = BuildDirEntries(N);
                N.DirSize = Convert.ToUInt32(Data.Length);

                if (Current.Count == 0x2000)
                {
                    Blocks.Add(Current.ToArray());
                    Current.Clear();
                }

                N.DirBlockIndex = Blocks.Count;
                N.DirOffset = Convert.ToUInt32(Current.Count);

                int Pos = 0;
                while (Pos < Data.Length)
                {
                    if (Current.Count == 0x2000)
                    {
                        Blocks.Add(Current.ToArray());
                        Current.Clear();
                    }

                    int Space = 0x2000 - Current.Count;
                    int Take = Math.Min(Space, Data.Length - Pos);
                    for (int i = 0; i < Take; i++)
                        Current.Add(Data[Pos + i]);
                    Pos += Take;
                }

                if ((Current.Count > 0) && (Current.Count >= 0x2000))
                {
                    Blocks.Add(Current.ToArray());
                    Current.Clear();
                }
            }

            if (Current.Count > 0)
                Blocks.Add(Current.ToArray());

            return Blocks;
        }

        private uint GetDirStart(Node N, ulong[] Starts) =>
            (N.DirBlockIndex < Starts.Length)
                ? Convert.ToUInt32(((Version1 || Version2) ? (Starts[N.DirBlockIndex] & 0xFFFFFF) : Starts[N.DirBlockIndex]) & 0xFFFFFFFF)
                : 0;

        private byte[] BuildDirEntries(Node Dir)
        {
            if (Version1 || Version2)
                return BuildDirEntriesV2(Dir);

            var Items = new List<DirItem>();
            foreach (var Child in Dir.Children.OrderBy(C => C.Name, StringComparer.Ordinal))
            {
                Items.Add(new DirItem
                {
                    Name = Child.Name,
                    Block = Convert.ToUInt32(Child.InodeBlockStart & 0xFFFFFFFF),
                    InodeOffset = Child.InodeOffset,
                    Offset = Child.InodeOffset,
                    Type = TypeValue(Child),
                    Inode = Child.Number
                });
            }

            var Res = new List<byte>();
            int Pos = 0;

            while (Pos < Items.Count)
            {
                var StartBlock = Items[Pos].Block;
                var BaseInode = Items[Pos].Inode;
                int End = Pos;

                while ((End < Items.Count) &&
                       (End - Pos < 256) &&
                       (Items[End].Block == StartBlock) &&
                       (FitsDelta(Items[End].Inode, BaseInode)))
                {
                    End++;
                }

                var Header = new byte[9];
                WriteBits(Header, 0, 8, Convert.ToUInt32(End - Pos - 1));
                WriteBits(Header, 8, 32, StartBlock);
                WriteBits(Header, 40, 32, BaseInode);
                Res.AddRange(Header);

                for (int i = Pos; i < End; i++)
                {
                    var Name = Encoding.UTF8.GetBytes(Items[i].Name);
                    if (Name.Length > 256)
                        throw new ArgumentException($"SquashFs3: name '{Items[i].Name}' is too long");

                    var Entry = new byte[5 + Name.Length];
                    WriteBits(Entry, 0, 13, Items[i].Offset);
                    WriteBits(Entry, 13, 3, Items[i].Type);
                    WriteBits(Entry, 16, 8, Convert.ToUInt32(Name.Length - 1));
                    WriteBits(Entry, 24, 16, Convert.ToUInt32((int)Items[i].Inode - (int)BaseInode));
                    Array.Copy(Name, 0, Entry, 5, Name.Length);
                    Res.AddRange(Entry);
                }

                Pos = End;
            }

            return Res.ToArray();
        }

        private byte[] BuildDirEntriesV2(Node Dir)
        {
            var Items = new List<DirItem>();
            foreach (var Child in Dir.Children.OrderBy(C => C.Name, StringComparer.Ordinal))
            {
                Items.Add(new DirItem
                {
                    Name = Child.Name,
                    Block = Convert.ToUInt32(Child.InodeBlockStart & 0xFFFFFF),
                    Offset = Child.InodeOffset,
                    Type = TypeValue(Child),
                    Inode = Child.Number
                });
            }

            var Res = new List<byte>();
            int Pos = 0;

            while (Pos < Items.Count)
            {
                var StartBlock = Items[Pos].Block;
                int End = Pos;

                while ((End < Items.Count) &&
                       (End - Pos < 256) &&
                       (Items[End].Block == StartBlock))
                {
                    End++;
                }

                var Header = new byte[4];
                WriteBits(Header, 0, 8, Convert.ToUInt32(End - Pos - 1));
                WriteBits(Header, 8, 24, StartBlock);
                Res.AddRange(Header);

                for (int i = Pos; i < End; i++)
                {
                    var Name = Encoding.UTF8.GetBytes(Items[i].Name);
                    if (Name.Length > 256)
                        throw new ArgumentException($"SquashFs2: name '{Items[i].Name}' is too long");

                    var Entry = new byte[3 + Name.Length];
                    WriteBits(Entry, 0, 13, Items[i].Offset);
                    WriteBits(Entry, 13, 3, Items[i].Type);
                    WriteBits(Entry, 16, 8, Convert.ToUInt32(Name.Length - 1));
                    Array.Copy(Name, 0, Entry, 3, Name.Length);
                    Res.AddRange(Entry);
                }

                Pos = End;
            }

            return Res.ToArray();
        }

        private static bool FitsDelta(uint Inode, uint BaseInode)
        {
            var Delta = (int)Inode - (int)BaseInode;
            return (Delta >= short.MinValue) && (Delta <= short.MaxValue);
        }

        private void PatchDirInodes(List<byte[]> InodeBlocks)
        {
            foreach (var N in Nodes)
            {
                if (!IsDir(N))
                    continue;

                var Bytes = Version1
                    ? BuildDirInodeV1(N, N.DirStartBlock, N.DirOffset, N.DirSize)
                    : (Version2
                        ? BuildDirInodeV2(N, N.DirStartBlock, N.DirOffset, N.DirSize)
                        : BuildDirInode(N, N.DirStartBlock, N.DirOffset, N.DirSize));
                var Block = InodeBlocks[N.InodeBlockIndex];
                Array.Copy(Bytes, 0, Block, (int)N.InodeOffset, Bytes.Length);
            }
        }

        private void WriteMetadataTable(Builder.ListSink Dst, List<byte[]> Blocks)
        {
            foreach (var Block in Blocks)
            {
                if (Block.Length > 0x7FFF)
                    throw new ArgumentException("SquashFs3: metadata block is too large");

                Dst.AddRange(U16(Convert.ToUInt32(0x8000 | Block.Length)));
                Dst.AddRange(Block);
            }
        }

        private ulong WriteFragmentTable(Builder.ListSink Dst)
        {
            if (Version1)
                return 0xFFFFFFFFFFFFFFFFul;

            if (Version2)
                return WriteFragmentTableV2(Dst);

            if (Fragments.Count == 0)
                return 0xFFFFFFFFFFFFFFFFul;

            var Addresses = new List<ulong>();
            int Pos = 0;

            while (Pos < Fragments.Count)
            {
                int Count = Math.Min(512, Fragments.Count - Pos);
                var Data = new byte[Count * 16];

                for (int i = 0; i < Count; i++)
                {
                    var F = Fragments[Pos + i];
                    WriteU64(Data, i * 16, F.Start);
                    WriteU32(Data, i * 16 + 8, F.Size | (F.Compressed ? 0u : 0x01000000u));
                    WriteU32(Data, i * 16 + 12, 0);
                }

                Addresses.Add(Convert.ToUInt64(Dst.Count));
                Dst.AddRange(U16(Convert.ToUInt32(0x8000 | Data.Length)));
                Dst.AddRange(Data);

                Pos += Count;
            }

            ulong TableStart = Convert.ToUInt64(Dst.Count);
            foreach (var Address in Addresses)
                Dst.AddRange(U64(Address));

            return TableStart;
        }

        private ulong WriteFragmentTableV2(Builder.ListSink Dst)
        {
            if (Fragments.Count == 0)
                return 0xFFFFFFFFul;

            var Addresses = new List<uint>();
            int Pos = 0;

            while (Pos < Fragments.Count)
            {
                int Count = Math.Min(1024, Fragments.Count - Pos);
                var Data = new byte[Count * 8];

                for (int i = 0; i < Count; i++)
                {
                    var F = Fragments[Pos + i];
                    WriteU32(Data, i * 8, Convert.ToUInt32(F.Start));
                    WriteU32(Data, i * 8 + 4, F.Size | (F.Compressed ? 0u : 0x01000000u));
                }

                Addresses.Add(Convert.ToUInt32(Dst.Count));
                Dst.AddRange(U16(Convert.ToUInt32(0x8000 | Data.Length)));
                Dst.AddRange(Data);

                Pos += Count;
            }

            ulong TableStart = Convert.ToUInt64(Dst.Count);
            foreach (var Address in Addresses)
                Dst.AddRange(U32(Address));

            return TableStart;
        }

        private byte[] BuildSuperblock(ulong BytesUsed, ulong UidStart, ulong GidStart,
            ulong InodeTableStart, ulong DirectoryTableStart, ulong FragmentTableStart)
        {
            if (Version1)
                return BuildSuperblockV1(BytesUsed, UidStart, GidStart, InodeTableStart, DirectoryTableStart);

            if (Version2)
                return BuildSuperblockV2(BytesUsed, UidStart, GidStart, InodeTableStart, DirectoryTableStart, FragmentTableStart);

            var Res = new byte[0x77];

            WriteU32(Res, 0x00, Lzma ? 0x71736873u : 0x73717368u);
            WriteU32(Res, 0x04, Convert.ToUInt32(Nodes.Count));
            WriteU32(Res, 0x08, Convert.ToUInt32(BytesUsed & 0xFFFFFFFF));
            WriteU32(Res, 0x0C, Convert.ToUInt32(UidStart & 0xFFFFFFFF));
            WriteU32(Res, 0x10, Convert.ToUInt32(GidStart & 0xFFFFFFFF));
            WriteU32(Res, 0x14, Convert.ToUInt32(InodeTableStart & 0xFFFFFFFF));
            WriteU32(Res, 0x18, Convert.ToUInt32(DirectoryTableStart & 0xFFFFFFFF));

            WriteU16(Res, 0x1C, 3);
            WriteU16(Res, 0x1E, 0);
            WriteU16(Res, 0x20, BlockSize <= 0xFFFF ? BlockSize : 0);
            WriteU16(Res, 0x22, BlockLog);
            Res[0x24] = 0x01; // uncompressed inode/directory metadata
            Res[0x25] = Convert.ToByte(UidList.Count);
            Res[0x26] = Convert.ToByte(GidList.Count);

            WriteU32(Res, 0x27, Now);
            WriteU64(Res, 0x2B, (Root.InodeBlockStart << 16) | Root.InodeOffset);
            WriteU32(Res, 0x33, BlockSize);
            WriteU32(Res, 0x37, Convert.ToUInt32(Fragments.Count));
            WriteU32(Res, 0x3B, Convert.ToUInt32(FragmentTableStart & 0xFFFFFFFF));
            WriteU64(Res, 0x3F, BytesUsed);
            WriteU64(Res, 0x47, UidStart);
            WriteU64(Res, 0x4F, GidStart);
            WriteU64(Res, 0x57, InodeTableStart);
            WriteU64(Res, 0x5F, DirectoryTableStart);
            WriteU64(Res, 0x67, FragmentTableStart);
            WriteU64(Res, 0x6F, 0xFFFFFFFFFFFFFFFFul);

            return Res;
        }

        private byte[] BuildSuperblockV2(ulong BytesUsed, ulong UidStart, ulong GidStart,
            ulong InodeTableStart, ulong DirectoryTableStart, ulong FragmentTableStart)
        {
            if (BytesUsed > 0xFFFFFFFFul)
                throw new ArgumentException("SquashFs2: image is larger than 4 GiB");

            var Res = new byte[0x3F];

            WriteU32(Res, 0x00, 0x73717368u);
            WriteU32(Res, 0x04, Convert.ToUInt32(Nodes.Count));
            WriteU32(Res, 0x08, Convert.ToUInt32(BytesUsed));
            WriteU32(Res, 0x0C, Convert.ToUInt32(UidStart));
            WriteU32(Res, 0x10, Convert.ToUInt32(GidStart));
            WriteU32(Res, 0x14, Convert.ToUInt32(InodeTableStart));
            WriteU32(Res, 0x18, Convert.ToUInt32(DirectoryTableStart));

            WriteU16(Res, 0x1C, 2);
            WriteU16(Res, 0x1E, 2);
            WriteU16(Res, 0x20, BlockSize <= 0xFFFF ? BlockSize : 0);
            WriteU16(Res, 0x22, BlockLog);
            Res[0x24] = 0x01; // uncompressed inode/directory metadata
            Res[0x25] = Convert.ToByte(UidList.Count);
            Res[0x26] = Convert.ToByte(GidList.Count);

            WriteU32(Res, 0x27, Now);
            WriteU64(Res, 0x2B, (Root.InodeBlockStart << 16) | Root.InodeOffset);
            WriteU32(Res, 0x33, BlockSize);
            WriteU32(Res, 0x37, Convert.ToUInt32(Fragments.Count));
            WriteU32(Res, 0x3B, Convert.ToUInt32(FragmentTableStart & 0xFFFFFFFF));

            return Res;
        }

        private byte[] BuildSuperblockV1(ulong BytesUsed, ulong UidStart, ulong GidStart,
            ulong InodeTableStart, ulong DirectoryTableStart)
        {
            if (BytesUsed > 0xFFFFFFFFul)
                throw new ArgumentException("SquashFs1: image is larger than 4 GiB");

            var Res = new byte[0x33];

            WriteU32(Res, 0x00, 0x73717368u);
            WriteU32(Res, 0x04, Convert.ToUInt32(Nodes.Count));
            WriteU32(Res, 0x08, Convert.ToUInt32(BytesUsed));
            WriteU32(Res, 0x0C, Convert.ToUInt32(UidStart));
            WriteU32(Res, 0x10, Convert.ToUInt32(GidStart));
            WriteU32(Res, 0x14, Convert.ToUInt32(InodeTableStart));
            WriteU32(Res, 0x18, Convert.ToUInt32(DirectoryTableStart));

            WriteU16(Res, 0x1C, 1);
            WriteU16(Res, 0x1E, 3);
            WriteU16(Res, 0x20, BlockSize);
            WriteU16(Res, 0x22, BlockLog);
            Res[0x24] = 0x01; // uncompressed inode/directory metadata
            Res[0x25] = Convert.ToByte(UidList.Count);
            Res[0x26] = Convert.ToByte(GidList.Count);

            WriteU32(Res, 0x27, Now);
            WriteU64(Res, 0x2B, (Root.InodeBlockStart << 16) | Root.InodeOffset);

            return Res;
        }

        private void WriteBits(byte[] Data, long Position, int BitCount, uint Value) =>
            Types.SqStruct.WriteBits(Data, Position, BitCount, Value, BigEndian);

        private void WriteU16(byte[] Data, int Offset, uint Value)
        {
            if (BigEndian)
                Data.WriteUInt16BE(Offset, Value);
            else
                Data.WriteUInt16(Offset, Value);
        }

        private void WriteU32(byte[] Data, int Offset, uint Value)
        {
            if (BigEndian)
                Data.WriteUInt32BE(Offset, Value);
            else
                Data.WriteUInt32(Offset, Value);
        }

        private void WriteU64(byte[] Data, int Offset, ulong Value)
        {
            if (BigEndian)
                Data.WriteUInt64BE(Offset, Value);
            else
                Data.WriteUInt64(Offset, Value);
        }

        private byte[] U16(uint Value) => BigEndian
            ? new byte[] { (byte)(Value >> 8), (byte)Value }
            : new byte[] { (byte)Value, (byte)(Value >> 8) };

        private byte[] U32(uint Value)
        {
            var Res = new byte[4];
            WriteU32(Res, 0, Value);
            return Res;
        }

        private byte[] U64(ulong Value)
        {
            var Res = new byte[8];
            WriteU64(Res, 0, Value);
            return Res;
        }
    }
}
