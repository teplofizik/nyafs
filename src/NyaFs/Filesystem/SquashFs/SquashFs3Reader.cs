using NyaFs.Filesystem.Universal;
using NyaIO.Data;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace NyaFs.Filesystem.SquashFs
{
    /// <summary>
    /// Reader for the pre-4.0 SquashFS on-disk formats (2.x and 3.x).  Both byte
    /// orders are supported, as well as the LZMA variants used by DD-WRT, old
    /// OpenWrt and Netgear.  These formats differ substantially from 4.0: inodes
    /// carry 32-bit uid/gid indexes, block lists live in the inode, the directory
    /// table uses compact bit-field headers and there are no xattrs.
    /// </summary>
    public class SquashFs3Reader : RawPacket, Universal.IFilesystemReader, Universal.IRootFsInfo, ISquashFsInfo
    {
        private const uint InvalidFragment = 0xFFFFFFFFu;

        private readonly bool BigEndian;
        private readonly int MajorVersion;
        private readonly bool LzmaVariant;
        private bool BlockList32;

        private readonly Compression.Gzip GzipCompressor = new Compression.Gzip();
        private readonly Compression.Lzma LzmaCompressor = new Compression.Lzma();
        private readonly Compression.LzmaRaw RawLzmaCompressor;
        private bool RawLzmaDetected;

        private readonly Dictionary<long, byte[]> MetadataTable = new Dictionary<long, byte[]>();
        private readonly Dictionary<ulong, Inode> InodeCache = new Dictionary<ulong, Inode>();

        private FragmentInfo[] FragmentEntries = null;
        private uint[] UidTable = null;
        private uint[] GidTable = null;

        // Superblock fields
        private readonly ulong RootINodeRef;
        private readonly ulong InodeTableStart;
        private readonly ulong DirectoryTableStart;
        private readonly ulong FragmentTableStart;
        private readonly ulong UidStart;
        private readonly ulong GidStart;
        private readonly uint Fragments;
        private readonly uint NoUids;
        private readonly uint NoGuids;

        private bool Version2 => MajorVersion == 2;
        private bool Version1 => MajorVersion == 1;

        public uint BlockSize { get; }

        public bool IsBigEndian => BigEndian;

        public int Version => MajorVersion;

        public Types.SqCompressionType Compression =>
            (LzmaVariant || RawLzmaDetected) ? Types.SqCompressionType.Lzma : Types.SqCompressionType.Gzip;

        public SquashFs3Reader(byte[] Data) : base(Data)
        {
            BigEndian = SquashFsReader.DetectBigEndian(Data);
            MajorVersion = RU16(0x1C);
            LzmaVariant = (RU32(0) == 0x71736873u) || (RU32(0) == 0x73687371u);

            NoUids = RU8(0x25);
            NoGuids = RU8(0x26);
            RootINodeRef = RU64(0x2B);

            if (Version1)
            {
                // 1.x has no fragments and stores the block size in block_size_1.
                BlockSize = RU16(0x20);
                Fragments = 0;
                UidStart = RU32(0x0C);
                GidStart = RU32(0x10);
                InodeTableStart = RU32(0x14);
                DirectoryTableStart = RU32(0x18);
                FragmentTableStart = 0xFFFFFFFFFFFFFFFFul;
            }
            else if (Version2)
            {
                BlockSize = RU32(0x33);
                Fragments = RU32(0x37);
                // 2.x has 32-bit table offsets and no 64-bit duplicates.
                UidStart = RU32(0x0C);
                GidStart = RU32(0x10);
                InodeTableStart = RU32(0x14);
                DirectoryTableStart = RU32(0x18);
                FragmentTableStart = RU32(0x3B);
            }
            else
            {
                BlockSize = RU32(0x33);
                Fragments = RU32(0x37);
                InodeTableStart = RU64(0x57);
                DirectoryTableStart = RU64(0x5F);
                FragmentTableStart = RU64(0x67);
                UidStart = RU64(0x47);
                GidStart = RU64(0x4F);
            }

            RawLzmaCompressor = new Compression.LzmaRaw(BlockSize);

            // sqlzma and the pre-4.0 formats store file block lists as 32-bit
            // values with the uncompressed flag in bit 24.
            BlockList32 = Version2 || LzmaVariant;

            if (NoUids > 0) UidTable = ReadIdTable(UidStart, NoUids);
            if (NoGuids > 0) GidTable = ReadIdTable(GidStart, NoGuids);

            if (Fragments > 0) ReadFragmentTable();

            // Probe the first inode table block so the codec (and therefore the
            // file block list width) is known before the first file is read.
            GetMetadataBlock(Convert.ToInt64(InodeTableStart));
            if (RawLzmaDetected)
                BlockList32 = true;
        }

        private byte RU8(long Offset) => Raw[Offset];

        private ushort RU16(long Offset) => BigEndian ? ReadUInt16BE(Offset) : ReadUInt16(Offset);

        private uint RU32(long Offset) => BigEndian ? ReadUInt32BE(Offset) : ReadUInt32(Offset);

        private ulong RU64(long Offset) => BigEndian ? ReadUInt64BE(Offset) : ReadUInt64(Offset);

        private ushort U16At(byte[] Data, long Offset) => BigEndian ? Data.ReadUInt16BE(Offset) : Data.ReadUInt16(Offset);

        private uint U32At(byte[] Data, long Offset) => BigEndian ? Data.ReadUInt32BE(Offset) : Data.ReadUInt32(Offset);

        private ulong U64At(byte[] Data, long Offset) => BigEndian ? Data.ReadUInt64BE(Offset) : Data.ReadUInt64(Offset);

        private uint Bits(byte[] Data, long Position, int BitCount) =>
            Types.SqStruct.ReadBits(Data, Position, BitCount, BigEndian);

        private uint[] ReadIdTable(ulong Start, uint Count)
        {
            var Result = new uint[Count];
            for (uint i = 0; i < Count; i++)
                Result[i] = RU32(Convert.ToInt64(Start) + i * 4);

            return Result;
        }

        private sealed class FragmentInfo
        {
            public ulong Start;
            public uint Size;
            public bool IsCompressed;
        }

        private void ReadFragmentTable()
        {
            var Entries = new List<FragmentInfo>();

            if (Version2)
            {
                // 2.x: u32 pointers, 1024 eight-byte entries per metadata block.
                var BlocksCount = (Fragments + 1023) / 1024;
                for (int i = 0; i < BlocksCount; i++)
                {
                    var Address = RU32(Convert.ToInt64(FragmentTableStart) + 0x04 * i);
                    var Remaining = (int)Fragments - Entries.Count;
                    var Count = Math.Min(Remaining, 1024);
                    var Block = ReadMetadata(Address, 0, Count * 8);

                    for (int e = 0; e < Count; e++)
                    {
                        var Size = U32At(Block, e * 8 + 4);
                        Entries.Add(new FragmentInfo
                        {
                            Start = U32At(Block, e * 8),
                            Size = Size & 0xFFFFFF,
                            IsCompressed = (Size & 0x01000000) == 0
                        });
                    }
                }
            }
            else
            {
                // 3.x: u64 pointers, 512 sixteen-byte entries per metadata block.
                var BlocksCount = (Fragments + 511) / 512;
                for (int i = 0; i < BlocksCount; i++)
                {
                    var PointerOffset = Convert.ToInt64(FragmentTableStart) + 0x08 * i;
                    var Address = Convert.ToInt64(RU64(PointerOffset));
                    var Remaining = (int)Fragments - Entries.Count;
                    var Count = Math.Min(Remaining, 512);
                    var Block = ReadMetadata(Address, 0, Count * 0x10);

                    for (int e = 0; e < Count; e++)
                    {
                        var Entry = new Types.SqFragmentBlockEntry(Block, e * 0x10, BigEndian);
                        Entries.Add(new FragmentInfo
                        {
                            Start = Entry.Start,
                            Size = Entry.Size,
                            IsCompressed = Entry.IsCompressed
                        });
                    }
                }
            }

            FragmentEntries = Entries.ToArray();
        }

        /// <summary>Decompress a metadata or data block.  Vendor images use zlib,
        /// LZMA-alone or raw LZMA streams; the codec is detected per block.</summary>
        private byte[] DecompressBlock(byte[] Data, int ExpectedSize)
        {
            if ((Data.Length > 0) && (Data[0] == 0x5D))
            {
                try { return LzmaCompressor.Decompress(Data); }
                catch { }
            }

            // Some 2.x vendor images (D-Link DIR-300) prefix raw LZMA blocks
            // with the literal marker "7zip".
            if ((Data.Length > 4) && (Data[0] == 0x37) && (Data[1] == 0x7A) && (Data[2] == 0x69) && (Data[3] == 0x70))
            {
                RawLzmaDetected = true;
                return RawLzmaCompressor.Decompress(Data, ExpectedSize, 4);
            }

            try
            {
                return GzipCompressor.Decompress(Data);
            }
            catch
            {
                RawLzmaDetected = true;
                return RawLzmaCompressor.Decompress(Data, ExpectedSize);
            }
        }

        private byte[] GetMetadataBlock(long Address)
        {
            if (MetadataTable.TryGetValue(Address, out var Cached))
                return Cached;

            var Header = RU16(Address);
            long DataSize = Header & 0x7FFF;
            bool IsCompressed = (Header & 0x8000) == 0;
            var Raw = ReadArray(Address + 2, DataSize);
            var Uncompressed = IsCompressed ? DecompressBlock(Raw, 0x2000) : Raw;

            MetadataTable[Address] = Uncompressed;
            return Uncompressed;
        }

        private byte[] ReadMetadata(long Address, long Offset, long Size)
        {
            var Res = new byte[Size];
            long ResOffset = 0;

            while (Size > 0)
            {
                var Header = RU16(Address);
                long DataSize = Header & 0x7FFF;
                var Uncompressed = GetMetadataBlock(Address);

                // An inode may start close to the end of a metadata block; the
                // rest of it continues in the following block.
                while (Offset >= Uncompressed.Length)
                {
                    Offset -= Uncompressed.Length;
                    Address += DataSize + 2;
                    Header = RU16(Address);
                    DataSize = Header & 0x7FFF;
                    Uncompressed = GetMetadataBlock(Address);
                }

                long Available = Uncompressed.Length - Offset;
                long Copy = Math.Min(Available, Size);

                Res.WriteArray(ResOffset, Uncompressed.ReadArray(Offset, Copy), Copy);

                ResOffset += Copy;
                Size -= Copy;

                if (Size == 0)
                    break;

                Address += DataSize + 2;
                Offset = 0;
            }

            return Res;
        }

        private sealed class Inode
        {
            public ulong Ref;
            public uint Type;
            public uint Mode;
            public uint UidIndex;
            public uint GidIndex;
            public bool GidIsUid;

            public ulong FileSize;
            public ulong StartBlock;
            public uint Fragment;
            public uint FragmentOffset;

            public uint DirStart;
            public uint DirOffset;
            public uint DirSize;

            public ushort RDev;
            public string Target;
            public uint ModifiedTime;
        }

        private Inode GetNode(ulong Ref)
        {
            if (InodeCache.TryGetValue(Ref, out var Cached))
                return Cached;

            var Block = (long)(Ref >> 16);
            var Offset = (long)(Ref & 0xFFFF);
            var Address = Convert.ToInt64(InodeTableStart) + Block;

            var Header = ReadMetadata(Address, Offset, (Version1 || Version2) ? 0x20 : 0x28);
            var Node = new Inode { Ref = Ref };

            // Legacy inode headers keep the modification time right after mode/uid/gid
            // (bit 24 for 1.x, bit 32 for 2.x/3.x).
            Node.ModifiedTime = Version1 ? Bits(Header, 24, 32) : Bits(Header, 32, 32);

            if (Version1)
            {
                var RawType = Bits(Header, 0, 4);
                var Uid4 = Bits(Header, 16, 4);
                var Gid4 = Bits(Header, 20, 4);

                uint Bank;
                if (RawType == 0)
                {
                    Node.Type = (Bits(Header, 24, 4) == 6) ? 6u : 7u; // FIFO / SOCKET
                    Bank = Bits(Header, 28, 4);
                }
                else
                {
                    Node.Type = (RawType - 1) % 5 + 1;
                    Bank = (RawType - 1) / 5;
                }

                Node.Mode = Bits(Header, 4, 12);
                Node.UidIndex = Bank * 16 + Uid4;
                Node.GidIndex = Gid4;

                ReadNodeV1(Node, Header, Address, Offset);
            }
            else
            {
                Node.Type = Bits(Header, 0, 4);
                Node.Mode = Bits(Header, 4, 12);
                Node.UidIndex = Bits(Header, 16, 8);
                Node.GidIndex = Bits(Header, 24, 8);

                if (Version2)
                    ReadNodeV2(Node, Header, Address, Offset);
                else
                    ReadNodeV3(Node, Header, Address, Offset);
            }

            // Both the legacy 1.x (index 15) and the 2.x/3.x (index 255) layouts
            // reserve an out-of-range gid index to mean "gid == uid".
            Node.GidIsUid = Node.GidIndex >= NoGuids;

            InodeCache[Ref] = Node;
            return Node;
        }

        private void ReadNodeV1(Inode Node, byte[] Header, long Address, long Offset)
        {
            switch (Node.Type)
            {
                case 1: // directory
                    Node.DirSize = Bits(Header, 24, 19);
                    Node.DirOffset = Bits(Header, 43, 13);
                    Node.DirStart = Bits(Header, 88, 24);
                    break;

                case 2: // regular file
                    Node.StartBlock = U32At(Header, 7);
                    Node.FileSize = U32At(Header, 11);
                    Node.Fragment = InvalidFragment;
                    break;

                case 3: // symlink
                    {
                        var Size = U16At(Header, 3);
                        Node.Target = Encoding.UTF8.GetString(ReadMetadata(Address, Offset + 5, Size));
                        break;
                    }

                case 4: // block device
                case 5: // char device
                    Node.RDev = U16At(Header, 3);
                    break;

                case 6: // fifo
                case 7: // socket
                    break;
            }
        }

        private void ReadNodeV2(Inode Node, byte[] Header, long Address, long Offset)
        {
            switch (Node.Type)
            {
                case 1: // basic directory
                    Node.DirSize = Bits(Header, 32, 19);
                    Node.DirOffset = Bits(Header, 51, 13);
                    Node.DirStart = Bits(Header, 96, 24);
                    break;

                case 8: // extended directory
                    Node.DirSize = Bits(Header, 32, 27);
                    Node.DirOffset = Bits(Header, 59, 13);
                    Node.DirStart = Bits(Header, 104, 24);
                    break;

                case 2: // regular file
                    Node.StartBlock = U32At(Header, 8);
                    Node.Fragment = U32At(Header, 12);
                    Node.FragmentOffset = U32At(Header, 16);
                    Node.FileSize = U32At(Header, 20);
                    break;

                case 3: // symlink
                    {
                        var Size = U16At(Header, 4);
                        Node.Target = Encoding.UTF8.GetString(ReadMetadata(Address, Offset + 6, Size));
                        break;
                    }

                case 4: // block device
                case 5: // char device
                    Node.RDev = U16At(Header, 4);
                    break;

                case 6: // fifo
                case 7: // socket
                    break;
            }
        }

        private void ReadNodeV3(Inode Node, byte[] Header, long Address, long Offset)
        {
            switch (Node.Type)
            {
                case 1: // basic directory
                    Node.FileSize = Bits(Header, 128, 19);
                    Node.DirOffset = Bits(Header, 147, 13);
                    Node.DirStart = U32At(Header, 20);
                    Node.DirSize = Convert.ToUInt32(Node.FileSize);
                    break;

                case 8: // extended directory
                    Node.FileSize = Bits(Header, 128, 27);
                    Node.DirOffset = Bits(Header, 155, 13);
                    Node.DirStart = U32At(Header, 21);
                    Node.DirSize = Convert.ToUInt32(Node.FileSize);
                    break;

                case 2: // regular file
                    Node.StartBlock = U64At(Header, 12);
                    Node.Fragment = U32At(Header, 20);
                    Node.FragmentOffset = U32At(Header, 24);
                    Node.FileSize = U32At(Header, 28);
                    break;

                case 9: // extended regular file
                    Node.StartBlock = U64At(Header, 16);
                    Node.Fragment = U32At(Header, 24);
                    Node.FragmentOffset = U32At(Header, 28);
                    Node.FileSize = U64At(Header, 32);
                    break;

                case 3: // symlink
                    {
                        var Size = U16At(Header, 16);
                        Node.Target = Encoding.UTF8.GetString(ReadMetadata(Address, Offset + 18, Size));
                        break;
                    }

                case 4: // block device
                case 5: // char device
                    Node.RDev = U16At(Header, 16);
                    break;

                case 6: // fifo
                case 7: // socket
                    break;
            }
        }

        private Universal.Types.FilesystemItemType FsNodeType(uint Type)
        {
            switch (Type)
            {
                case 1:
                case 8: return Universal.Types.FilesystemItemType.Directory;
                case 2:
                case 9: return Universal.Types.FilesystemItemType.File;
                case 3: return Universal.Types.FilesystemItemType.SymLink;
                case 4: return Universal.Types.FilesystemItemType.Block;
                case 5: return Universal.Types.FilesystemItemType.Character;
                case 6: return Universal.Types.FilesystemItemType.Fifo;
                case 7: return Universal.Types.FilesystemItemType.Socket;
                default: return Universal.Types.FilesystemItemType.Unknown;
            }
        }

        private uint GetUid(uint Index)
        {
            if ((UidTable == null) || (Index >= UidTable.Length))
                return 0;

            return UidTable[Index];
        }

        private uint GetGid(uint Index)
        {
            if ((GidTable == null) || (Index >= GidTable.Length))
                return 0;

            return GidTable[Index];
        }

        private sealed class DirEntry
        {
            public string Name;
            public ulong Ref;
            public uint Type;
        }

        private DirEntry[] GetDirEntries(Inode Dir)
        {
            var Raw = ReadMetadata(Convert.ToInt64(DirectoryTableStart) + Dir.DirStart, Dir.DirOffset, Dir.DirSize);
            var Result = new List<DirEntry>();
            long Offset = 0;

            int HeaderSize = (Version1 || Version2) ? 4 : 9;
            int EntrySize = (Version1 || Version2) ? 3 : 5;

            while (Offset + HeaderSize <= Raw.Length)
            {
                long HeaderOffset = Offset;
                var Count = Raw[Offset];

                uint StartBlock, INodeNumber = 0;
                if (Version1 || Version2)
                    StartBlock = Bits(Raw, HeaderOffset * 8 + 8, 24);
                else
                {
                    StartBlock = U32At(Raw, Offset + 1);
                    INodeNumber = U32At(Raw, Offset + 5);
                }

                Offset += HeaderSize;

                for (int i = 0; i < Count + 1; i++)
                {
                    if (Offset + EntrySize > Raw.Length)
                        break;

                    long EntryOffset = Offset;
                    var FileOffset = Bits(Raw, EntryOffset * 8, 13);
                    var EntryType = Bits(Raw, EntryOffset * 8 + 13, 3);
                    var NameSize = Bits(Raw, EntryOffset * 8 + 16, 8);

                    var NameBytes = Raw.ReadArray(Offset + EntrySize, NameSize + 1);
                    var Name = Encoding.UTF8.GetString(NameBytes);

                    Result.Add(new DirEntry
                    {
                        Name = Name,
                        Ref = ((ulong)StartBlock << 16) | FileOffset,
                        Type = EntryType
                    });

                    Offset += EntrySize + NameSize + 1;
                }
            }

            return Result.ToArray();
        }

        private Inode GetInodeByPath(string Path)
        {
            if (string.IsNullOrEmpty(Path) || (Path == "/"))
                return GetNode(RootINodeRef);

            if (Path[0] == '/')
                Path = Path.Substring(1);

            var Node = GetNode(RootINodeRef);
            var Parts = Path.Split('/');

            foreach (var Part in Parts)
            {
                if (string.IsNullOrEmpty(Part))
                    continue;

                if ((Node.Type != 1) && (Node.Type != 8))
                    return null;

                var Entries = GetDirEntries(Node);
                Inode Next = null;

                foreach (var E in Entries)
                {
                    if (E.Name == Part)
                    {
                        Next = GetNode(E.Ref);
                        break;
                    }
                }

                if (Next == null)
                    return null;

                Node = Next;
            }

            return Node;
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            var Root = GetNode(RootINodeRef);
            User = GetUid(Root.UidIndex);
            Group = Root.GidIsUid ? GetUid(Root.UidIndex) : GetGid(Root.GidIndex);
            Mode = Root.Mode & 0xFFF;
            return true;
        }

        public byte[] Read(string Path)
        {
            var Node = GetInodeByPath(Path);
            if ((Node == null) || ((Node.Type != 2) && (Node.Type != 9)))
                return null;

            if (Node.FileSize > Int32.MaxValue)
                throw new System.IO.IOException($"SquashFs: file {Path} is too large ({Node.FileSize} bytes)");

            return ReadFile(Node);
        }

        private byte[] ReadFile(Inode Node)
        {
            var Size = Convert.ToInt64(Node.FileSize);
            var Result = new byte[Size];
            long Written = 0;
            long Source = Convert.ToInt64(Node.StartBlock);

            var FullBlocks = Convert.ToInt64(Node.FileSize / BlockSize);
            if ((Node.Fragment == InvalidFragment) && (Node.FileSize % BlockSize != 0))
                FullBlocks++;

            var BlockListOffset = Version1 ? 15 : (Version2 ? 24 : ((Node.Type == 9) ? 40 : 32));
            var EntrySize = BlockList32 ? 4 : 2;
            var RefBlock = (long)(Node.Ref >> 16);
            var RefOffset = (long)(Node.Ref & 0xFFFF);
            var BlockList = ReadMetadata(Convert.ToInt64(InodeTableStart) + RefBlock, RefOffset + BlockListOffset, FullBlocks * EntrySize);

            for (int i = 0; i < FullBlocks; i++)
            {
                long BlockLen;
                bool Compressed;

                if (BlockList32)
                {
                    var Value = U32At(BlockList, i * 4);
                    BlockLen = (Value & 0xFFFFFF);
                    if (BlockLen == 0)
                        BlockLen = 0x1000000;
                    Compressed = (Value & 0x01000000) == 0;
                }
                else
                {
                    var Value = U16At(BlockList, i * 2);
                    BlockLen = (Value & 0x7FFF);
                    if (BlockLen == 0)
                        BlockLen = 0x8000;
                    Compressed = (Value & 0x8000) == 0;
                }

                var Raw = ReadArray(Source, BlockLen);
                var Data = Compressed ? DecompressBlock(Raw, (int)BlockSize) : Raw;

                var Copy = Math.Min(Data.Length, (int)(Size - Written));
                Array.Copy(Data, 0, Result, Written, Copy);
                Written += Copy;
                Source += BlockLen;
            }

            if ((Node.Fragment != InvalidFragment) && (FragmentEntries != null) && (Node.Fragment < FragmentEntries.Length))
            {
                var Fragment = FragmentEntries[Node.Fragment];
                var Raw = ReadArray(Convert.ToInt64(Fragment.Start), Fragment.Size);
                var Data = Fragment.IsCompressed ? DecompressBlock(Raw, (int)BlockSize) : Raw;

                var FragmentSize = (int)(Node.FileSize % BlockSize);
                var Offset = Convert.ToInt32(Node.FragmentOffset);
                var Available = Math.Min(FragmentSize, Data.Length - Offset);
                if (Available > 0)
                {
                    Array.Copy(Data, Offset, Result, Written, Available);
                    Written += Available;
                }
            }

            if (Written != Size)
                Log.Warning(0, $"SquashFs3: file truncated ({Written} of {Size} bytes read)");

            return Result;
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Dir = GetInodeByPath(Path);
            if ((Dir == null) || ((Dir.Type != 1) && (Dir.Type != 8)))
                return null;

            var Result = new List<FilesystemEntry>();
            foreach (var E in GetDirEntries(Dir))
            {
                var Node = GetNode(E.Ref);
                var U = GetUid(Node.UidIndex);
                var G = Node.GidIsUid ? GetUid(Node.UidIndex) : GetGid(Node.GidIndex);
                var ItemPath = Universal.Helper.FsHelper.CombinePath(Path, E.Name);

                uint Size = 0;
                if ((Node.Type == 2) || (Node.Type == 9))
                    Size = Convert.ToUInt32(Math.Min(Node.FileSize, uint.MaxValue));
                else if (Node.Type == 3)
                    Size = Convert.ToUInt32(Node.Target?.Length ?? 0);

                Result.Add(new FilesystemEntry(FsNodeType(Node.Type), ItemPath, U, G, Node.Mode, Size)
                {
                    Modified = (Node.ModifiedTime != 0)
                        ? Universal.Helper.FsHelper.ConvertFromUnixTimestamp(Node.ModifiedTime)
                        : DateTime.MinValue
                });
            }

            return Result.ToArray();
        }

        public string ReadLink(string Path)
        {
            var Node = GetInodeByPath(Path);
            return (Node != null && Node.Type == 3) ? Node.Target : null;
        }

        public Universal.Types.DeviceInfo ReadDevice(string Path)
        {
            var Node = GetInodeByPath(Path);
            if ((Node == null) || ((Node.Type != 4) && (Node.Type != 5)))
                return null;

            var Major = (Node.RDev >> 8) & 0xFF;
            var Minor = Node.RDev & 0xFF;
            return new Universal.Types.DeviceInfo((uint)Major, (uint)Minor);
        }
    }
}
