using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFs.Filesystem.Gfs2
{
    /// <summary>Parsed GFS2 dinode (only the fields the reader needs).</summary>
    internal sealed class Gfs2Inode
    {
        public ulong Blkno;
        public ulong FormalIno;
        public uint Mode;
        public uint Uid;
        public uint Gid;
        public uint Nlink;
        public long Size;
        public ulong Blocks;
        public uint Major;
        public uint Minor;
        public uint Flags;
        public uint PayloadFormat;
        public int Height;
        public int Depth;
        public uint Entries;
        public ulong Eattr;
        public long Atime;
        public long Mtime;
        public long Ctime;

        public bool IsDirectory => (Mode & 0xF000) == 0x4000;
        public bool IsRegular => (Mode & 0xF000) == 0x8000;
        public bool IsSymlink => (Mode & 0xF000) == 0xA000;
        public bool IsCharacter => (Mode & 0xF000) == 0x2000;
        public bool IsBlock => (Mode & 0xF000) == 0x6000;
        public bool IsFifo => (Mode & 0xF000) == 0x1000;
        public bool IsSocket => (Mode & 0xF000) == 0xC000;

        public bool IsExHash => (Flags & Gfs2Constants.FlagExHash) != 0;
        public bool IsJData => (Flags & Gfs2Constants.FlagJData) != 0;
    }

    public struct Gfs2Rgrp
    {
        public ulong Addr;
        public uint Length;
        public ulong Data0;
        public uint Data;
        public uint BitBytes;
    }

    internal static class Gfs2Constants
    {
        public const uint Magic = 0x01161970;
        public const int BasicBlockSize = 512;
        public const int SuperblockOffset = 128 * BasicBlockSize; // 64 KiB
        public const int DefaultBlockSize = 4096;

        public const int MetaHeaderSize = 24;
        public const int DinodeSize = 232;
        public const int LeafHeaderSize = 104;
        public const int DirEntrySize = 40;

        public const uint MetaTypeSb = 1;
        public const uint MetaTypeRg = 2;
        public const uint MetaTypeDi = 4;
        public const uint MetaTypeIn = 5;
        public const uint MetaTypeLf = 6;
        public const uint MetaTypeJd = 7;
        public const uint MetaTypeLh = 8;
        public const uint MetaTypeQc = 14;

        public const uint FormatSb = 100;
        public const uint FormatNone = 0;
        public const uint FormatRg = 200;
        public const uint FormatDi = 400;
        public const uint FormatIn = 500;
        public const uint FormatLf = 600;
        public const uint FormatJd = 700;
        public const uint FormatLh = 800;
        public const uint FormatQc = 1400;
        public const uint FormatRi = 1100;
        public const uint FormatDe = 1200;
        public const uint FormatQu = 1500;

        public const uint FlagJData = 0x00000001;
        public const uint FlagExHash = 0x00000002;
        public const uint FlagSystem = 0x00000200;

        public const int RindexEntrySize = 96;

        // Directory entry types (DT_*)
        public const int DtFifo = 1;
        public const int DtChr = 2;
        public const int DtDir = 4;
        public const int DtBlk = 6;
        public const int DtReg = 8;
        public const int DtLnk = 10;
        public const int DtSock = 12;

        public static int TypeOfMode(uint Mode)
        {
            switch (Mode & 0xF000)
            {
                case 0x1000: return DtFifo;
                case 0x2000: return DtChr;
                case 0x4000: return DtDir;
                case 0x6000: return DtBlk;
                case 0x8000: return DtReg;
                case 0xA000: return DtLnk;
                case 0xC000: return DtSock;
                default: return 0;
            }
        }
    }

    /// <summary>
    /// GFS2 volume reader.
    ///
    /// Supports 4 KiB (and the other power-of-two 512..65536 byte) block sizes,
    /// stuffed and indirect dinodes, stuffed and exhash directories with leaf
    /// chains, fast (stuffed) symlinks, device/fifo/socket inodes, multiple
    /// resource groups and hard link identity (dinode address plus
    /// <c>di_nlink</c>). Journal replay and extended attributes are not provided.
    /// </summary>
    public class Gfs2Reader : IFilesystemReader, IRootFsInfo, IDirectoryIdentity, IReadCompleteness
    {
        private readonly byte[] Data;
        private readonly int BlockSize;
        private readonly ulong TotalBlocks;
        private readonly ulong MasterAddr;
        private readonly ulong RootAddr;
        private readonly string Label;

        private readonly Dictionary<ulong, Gfs2Inode> InodeCache = new Dictionary<ulong, Gfs2Inode>();
        private readonly Dictionary<string, ulong> PathCache = new Dictionary<string, ulong>(StringComparer.Ordinal);
        private readonly List<Gfs2Rgrp> Rgrps = new List<Gfs2Rgrp>();

        public bool IsComplete { get; private set; } = true;

        public string VolumeName => Label;

        // --------------------------------------------------------------- detect

        /// <summary>Check a complete volume for a GFS2 superblock.</summary>
        public static bool IsGfs2(byte[] Raw)
        {
            if ((Raw == null) || (Raw.Length < Gfs2Constants.SuperblockOffset + 272))
                return false;

            byte[] Sb = new byte[272];
            Array.Copy(Raw, Gfs2Constants.SuperblockOffset, Sb, 0, Sb.Length);
            return IsGfs2Superblock(Sb);
        }

        /// <summary>Check a buffer containing the superblock at offset 0.</summary>
        public static bool IsGfs2Superblock(byte[] Sb)
        {
            if ((Sb == null) || (Sb.Length < 272))
                return false;

            if (Gfs2Util.ReadU32(Sb, 0) != Gfs2Constants.Magic)
                return false;

            if ((Gfs2Util.ReadU32(Sb, 4) != Gfs2Constants.MetaTypeSb) ||
                (Gfs2Util.ReadU32(Sb, 16) != Gfs2Constants.FormatSb))
                return false;

            uint BSize = Gfs2Util.ReadU32(Sb, 36);
            uint Shift = Gfs2Util.ReadU32(Sb, 40);
            if ((BSize < 512) || (BSize > 65536) || ((BSize & (BSize - 1)) != 0))
                return false;

            int ExpectedShift = 0;
            while ((1u << ExpectedShift) < BSize)
                ExpectedShift++;
            if (ExpectedShift != (int)Shift)
                return false;

            ulong Master = Gfs2Util.ReadU64(Sb, 56);
            ulong Root = Gfs2Util.ReadU64(Sb, 88);
            return (Master != 0) && (Root != 0);
        }

        // ------------------------------------------------------------ construct

        public Gfs2Reader(byte[] Raw)
        {
            if (Raw == null)
                throw new ArgumentNullException(nameof(Raw));

            Data = Raw;

            if (Raw.Length < Gfs2Constants.SuperblockOffset + 272)
                throw new InvalidOperationException("GFS2 superblock is missing");

            if (Gfs2Util.ReadU32(Raw, Gfs2Constants.SuperblockOffset) != Gfs2Constants.Magic)
                throw new InvalidOperationException("GFS2 superblock signature is missing");

            uint BSize = Gfs2Util.ReadU32(Raw, Gfs2Constants.SuperblockOffset + 36);
            if ((BSize < 512) || (BSize > 65536) || ((BSize & (BSize - 1)) != 0))
                throw new InvalidOperationException("GFS2 superblock has an invalid block size");

            BlockSize = (int)BSize;
            TotalBlocks = (ulong)(Raw.Length / BlockSize);
            MasterAddr = Gfs2Util.ReadU64(Raw, Gfs2Constants.SuperblockOffset + 56);
            RootAddr = Gfs2Util.ReadU64(Raw, Gfs2Constants.SuperblockOffset + 88);
            Label = Gfs2Util.ReadCString(Raw, Gfs2Constants.SuperblockOffset + 160, 64);

            ReadRindex();
        }

        /// <summary>Every resource group listed in the master rindex file.</summary>
        public Gfs2Rgrp[] ResourceGroups => Rgrps.ToArray();

        private void ReadRindex()
        {
            Gfs2Inode Master = ReadInode(MasterAddr);
            if (!Master.IsDirectory)
            {
                IsComplete = false;
                return;
            }

            ulong RindexAddr = 0;
            foreach (var Rec in ReadDirRecords(Master))
                if (Rec.Name == "rindex")
                {
                    RindexAddr = Rec.Inode;
                    break;
                }

            if (RindexAddr == 0)
            {
                IsComplete = false;
                return;
            }

            var Inode = ReadInode(RindexAddr);
            byte[] Raw = ReadData(Inode);
            long Size = Math.Min(Inode.Size, Raw.LongLength);
            for (long Off = 0; Off + Gfs2Constants.RindexEntrySize <= Size; Off += Gfs2Constants.RindexEntrySize)
            {
                Rgrps.Add(new Gfs2Rgrp
                {
                    Addr = Gfs2Util.ReadU64(Raw, (int)Off),
                    Length = Gfs2Util.ReadU32(Raw, (int)Off + 8),
                    Data0 = Gfs2Util.ReadU64(Raw, (int)Off + 16),
                    Data = Gfs2Util.ReadU32(Raw, (int)Off + 24),
                    BitBytes = Gfs2Util.ReadU32(Raw, (int)Off + 28)
                });
            }
        }

        // --------------------------------------------------------------- blocks

        private int BlockOffset(ulong Blkno) => checked((int)(Blkno * (ulong)BlockSize));

        private bool InRange(ulong Blkno) => Blkno < TotalBlocks;

        private bool MetaHeaderAt(ulong Blkno, uint Type, uint Format)
        {
            if (!InRange(Blkno))
                return false;

            int Off = BlockOffset(Blkno);
            return (Gfs2Util.ReadU32(Data, Off) == Gfs2Constants.Magic) &&
                   (Gfs2Util.ReadU32(Data, Off + 4) == Type) &&
                   (Gfs2Util.ReadU32(Data, Off + 16) == Format);
        }

        // ---------------------------------------------------------------- inode

        internal Gfs2Inode ReadInode(ulong Blkno)
        {
            if (InodeCache.TryGetValue(Blkno, out Gfs2Inode Cached))
                return Cached;

            var Res = new Gfs2Inode { Blkno = Blkno };

            if (!InRange(Blkno) || !MetaHeaderAt(Blkno, Gfs2Constants.MetaTypeDi, Gfs2Constants.FormatDi))
            {
                IsComplete = false;
                return Res;
            }

            int Off = BlockOffset(Blkno);

            Res.FormalIno = Gfs2Util.ReadU64(Data, Off + 24);
            Res.Mode = Gfs2Util.ReadU32(Data, Off + 40);
            Res.Uid = Gfs2Util.ReadU32(Data, Off + 44);
            Res.Gid = Gfs2Util.ReadU32(Data, Off + 48);
            Res.Nlink = Gfs2Util.ReadU32(Data, Off + 52);
            Res.Size = (long)Gfs2Util.ReadU64(Data, Off + 56);
            Res.Blocks = Gfs2Util.ReadU64(Data, Off + 64);
            Res.Atime = (long)Gfs2Util.ReadU64(Data, Off + 72);
            Res.Mtime = (long)Gfs2Util.ReadU64(Data, Off + 80);
            Res.Ctime = (long)Gfs2Util.ReadU64(Data, Off + 88);
            Res.Major = Gfs2Util.ReadU32(Data, Off + 96);
            Res.Minor = Gfs2Util.ReadU32(Data, Off + 100);
            Res.Flags = Gfs2Util.ReadU32(Data, Off + 128);
            Res.PayloadFormat = Gfs2Util.ReadU32(Data, Off + 132);
            Res.Height = (int)Gfs2Util.ReadU16(Data, Off + 138);
            Res.Depth = (int)Gfs2Util.ReadU16(Data, Off + 146);
            Res.Entries = Gfs2Util.ReadU32(Data, Off + 148);
            Res.Eattr = Gfs2Util.ReadU64(Data, Off + 168);

            if (Res.Size < 0)
            {
                IsComplete = false;
                Res.Size = 0;
            }

            InodeCache[Blkno] = Res;
            return Res;
        }

        /// <summary>
        /// Enumerate the file's data blocks in logical order.  Zero entries are
        /// holes.  The list may be shorter than the size implies (sparse tail).
        /// </summary>
        internal List<ulong> CollectDataBlocks(Gfs2Inode Inode, long MaxBlocks = 0)
        {
            var Res = new List<ulong>();
            if (Inode.Height <= 0)
                return Res;

            if (Inode.Height > 10)
            {
                IsComplete = false;
                return Res;
            }

            var Dinode = new ulong[(BlockSize - Gfs2Constants.DinodeSize) / 8];
            int Off = BlockOffset(Inode.Blkno) + Gfs2Constants.DinodeSize;
            for (int I = 0; I < Dinode.Length; I++)
                Dinode[I] = Gfs2Util.ReadU64(Data, Off + I * 8);

            CollectPointers(Dinode, Inode.Height, Res, MaxBlocks);
            return Res;
        }

        private void CollectPointers(ulong[] Pointers, int Level, List<ulong> Out, long MaxBlocks)
        {
            if (Level <= 0)
                return;

            foreach (ulong Ptr in Pointers)
            {
                if ((MaxBlocks > 0) && (Out.Count >= MaxBlocks))
                    return;

                long Covered = 1;
                for (int I = 1; I < Level; I++)
                    Covered *= (BlockSize - Gfs2Constants.MetaHeaderSize) / 8;

                if (Ptr == 0)
                {
                    // A zero pointer covers a whole subtree of holes; emit one
                    // zero per data block so later blocks keep their logical index.
                    for (long I = 0; I < Covered; I++)
                    {
                        if ((MaxBlocks > 0) && (Out.Count >= MaxBlocks))
                            return;
                        Out.Add(0);
                    }
                    continue;
                }

                if (Level == 1)
                {
                    Out.Add(Ptr);
                    continue;
                }

                if (!InRange(Ptr) || !MetaHeaderAt(Ptr, Gfs2Constants.MetaTypeIn, Gfs2Constants.FormatIn))
                {
                    IsComplete = false;
                    Out.Add(0);
                    continue;
                }

                int Off = BlockOffset(Ptr) + Gfs2Constants.MetaHeaderSize;
                int Count = (BlockSize - Gfs2Constants.MetaHeaderSize) / 8;
                var Next = new ulong[Count];
                for (int I = 0; I < Count; I++)
                    Next[I] = Gfs2Util.ReadU64(Data, Off + I * 8);

                CollectPointers(Next, Level - 1, Out, MaxBlocks);
            }
        }

        /// <summary>Read the full content of an inode (files, symlink targets).</summary>
        internal byte[] ReadData(Gfs2Inode Inode)
        {
            long Size = Inode.Size;
            if (Size <= 0)
                return Array.Empty<byte>();

            long MaxBytes = (long)TotalBlocks * BlockSize;
            if (Size > MaxBytes)
            {
                IsComplete = false;
                Size = MaxBytes;
            }
            if (Size > int.MaxValue)
            {
                Log.Error(0, "GFS2 file is too large to materialize: " + Size + " bytes");
                IsComplete = false;
                Size = int.MaxValue;
            }

            if (Inode.Height == 0)
            {
                int Available = BlockSize - Gfs2Constants.DinodeSize;
                int Len = (int)Math.Min(Size, Available);
                byte[] Stuffed = new byte[Len];
                if (InRange(Inode.Blkno))
                    Array.Copy(Data, BlockOffset(Inode.Blkno) + Gfs2Constants.DinodeSize, Stuffed, 0, Len);
                return Stuffed;
            }

            byte[] Res = new byte[Size];
            long BlocksNeeded = (Size + BlockSize - 1) / BlockSize;
            var Blocks = CollectDataBlocks(Inode, BlocksNeeded);

            for (long I = 0; (I < Blocks.Count) && (I < BlocksNeeded); I++)
            {
                ulong Blk = Blocks[(int)I];
                if (Blk == 0)
                    continue;
                if (!InRange(Blk))
                {
                    IsComplete = false;
                    continue;
                }

                long Dst = I * BlockSize;
                int Len = (int)Math.Min(BlockSize, Size - Dst);
                Array.Copy(Data, BlockOffset(Blk), Res, Dst, Len);
            }

            return Res;
        }

        /// <summary>
        /// Read the directory hash table (exhash directories only).  For height 0
        /// it lives in the dinode; for height &gt; 0 it is stored in journaled-data
        /// blocks that carry a 24 byte metadata header.
        /// </summary>
        private byte[] ReadHashTable(Gfs2Inode Inode)
        {
            long Size = Inode.Size;
            if ((Size <= 0) || (Size > int.MaxValue))
            {
                IsComplete = false;
                return Array.Empty<byte>();
            }

            if (Inode.Height == 0)
            {
                long Available = BlockSize - Gfs2Constants.DinodeSize;
                if (Size > Available)
                {
                    IsComplete = false;
                    Size = Available;
                }
                byte[] Res = new byte[Size];
                Array.Copy(Data, BlockOffset(Inode.Blkno) + Gfs2Constants.DinodeSize, Res, 0, (int)Size);
                return Res;
            }

            byte[] Table = new byte[Size];
            int Chunk = BlockSize - Gfs2Constants.MetaHeaderSize;
            long WantBlocks = (Size + Chunk - 1) / Chunk;
            var Blocks = CollectDataBlocks(Inode, WantBlocks);
            long Pos = 0;
            for (int I = 0; (I < Blocks.Count) && (Pos < Size); I++)
            {
                ulong Blk = Blocks[I];
                if (Blk == 0)
                {
                    Pos += Chunk;
                    continue;
                }
                if (!InRange(Blk))
                {
                    IsComplete = false;
                    Pos += Chunk;
                    continue;
                }

                int Src = BlockOffset(Blk) + Gfs2Constants.MetaHeaderSize;
                int Len = (int)Math.Min(Chunk, Size - Pos);
                Array.Copy(Data, Src, Table, Pos, Len);
                Pos += Chunk;
            }

            return Table;
        }

        // ------------------------------------------------------------ directory

        private sealed class DirRecord
        {
            public string Name;
            public ulong Inode;
            public uint Hash;
            public int Type;
        }

        private List<DirRecord> ReadDirRecords(Gfs2Inode Inode)
        {
            var Res = new List<DirRecord>();
            if (!Inode.IsDirectory)
                return Res;

            if (!Inode.IsExHash)
            {
                int Off = BlockOffset(Inode.Blkno);
                ParseDirBlock(Data, Off, BlockSize, Gfs2Constants.DinodeSize, Res);
                return Res;
            }

            byte[] HashTable = ReadHashTable(Inode);
            int Depth = Inode.Depth;
            if ((Depth < 0) || (Depth > 17))
            {
                IsComplete = false;
                return Res;
            }

            long Slots = 1L << Depth;
            if (Slots * 8 > HashTable.LongLength)
            {
                IsComplete = false;
                Slots = HashTable.LongLength / 8;
            }

            var Visited = new HashSet<ulong>();
            for (long I = 0; I < Slots; I++)
            {
                ulong Leaf = Gfs2Util.ReadU64(HashTable, (int)(I * 8));
                while (Leaf != 0)
                {
                    if (!Visited.Add(Leaf))
                        break;

                    if (!InRange(Leaf) || !MetaHeaderAt(Leaf, Gfs2Constants.MetaTypeLf, Gfs2Constants.FormatLf))
                    {
                        IsComplete = false;
                        break;
                    }

                    int Off = BlockOffset(Leaf);
                    ParseDirBlock(Data, Off, BlockSize, Gfs2Constants.LeafHeaderSize, Res);
                    Leaf = Gfs2Util.ReadU64(Data, Off + 32); // lf_next
                }
            }

            return Res;
        }

        private void ParseDirBlock(byte[] Buf, int BlockStart, int BlockLength, int Start, List<DirRecord> Out)
        {
            int Pos = Start;
            while ((Pos + Gfs2Constants.DirEntrySize) <= BlockLength)
            {
                int P = BlockStart + Pos;
                ulong Formal = Gfs2Util.ReadU64(Buf, P);
                ulong Addr = Gfs2Util.ReadU64(Buf, P + 8);
                uint Hash = Gfs2Util.ReadU32(Buf, P + 16);
                int RecLen = Gfs2Util.ReadU16(Buf, P + 20);
                int NameLen = Gfs2Util.ReadU16(Buf, P + 22);
                int Type = Gfs2Util.ReadU16(Buf, P + 24);

                if ((RecLen < Gfs2Constants.DirEntrySize) || (Pos + RecLen > BlockLength))
                {
                    IsComplete = false;
                    break;
                }

                if ((NameLen > (RecLen - Gfs2Constants.DirEntrySize)) || (NameLen > 255))
                {
                    IsComplete = false;
                    NameLen = Math.Min(255, RecLen - Gfs2Constants.DirEntrySize);
                }

                if ((Addr != 0) && (NameLen > 0))
                {
                    string Name = Encoding.UTF8.GetString(Buf, P + Gfs2Constants.DirEntrySize, NameLen);
                    Out.Add(new DirRecord { Name = Name, Inode = Addr, Hash = Hash, Type = Type });
                }

                if ((Pos + RecLen) >= BlockLength)
                    break;

                Pos += RecLen;
            }
        }

        // ------------------------------------------------------------ path walk

        private static string GetParent(string Path)
        {
            int Pos = Path.LastIndexOf('/');
            if (Pos <= 0)
                return "/";
            return Path.Substring(0, Pos);
        }

        private ulong Resolve(string Path)
        {
            if (string.IsNullOrEmpty(Path) || (Path == "/"))
                return RootAddr;

            if (PathCache.TryGetValue(Path, out ulong Cached))
                return Cached;

            string Normalized = Path.TrimEnd('/');
            if (Normalized.Length == 0)
                return RootAddr;

            ulong Current = RootAddr;
            foreach (string Part in Normalized.Substring(1).Split('/'))
            {
                if (Part.Length == 0)
                    continue;

                var Inode = ReadInode(Current);
                if (!Inode.IsDirectory)
                    return 0;

                ulong Next = 0;
                foreach (var Rec in ReadDirRecords(Inode))
                {
                    if ((Rec.Name == ".") || (Rec.Name == ".."))
                        continue;
                    if (Rec.Name == Part)
                    {
                        Next = Rec.Inode;
                        break;
                    }
                }

                if (Next == 0)
                    return 0;

                Current = Next;
            }

            PathCache[Path] = Current;
            return Current;
        }

        // ------------------------------------------------------ IFilesystemReader

        public byte[] Read(string Path)
        {
            ulong Addr = Resolve(Path);
            if (Addr == 0)
                return null;

            var Inode = ReadInode(Addr);
            if (!Inode.IsRegular)
                return null;

            return ReadData(Inode);
        }

        public string ReadLink(string Path)
        {
            ulong Addr = Resolve(Path);
            if (Addr == 0)
                return null;

            var Inode = ReadInode(Addr);
            if (!Inode.IsSymlink)
                return null;

            byte[] Content = ReadData(Inode);
            int Len = (int)Math.Min(Content.LongLength, Math.Max(Inode.Size, 0));
            return Encoding.UTF8.GetString(Content, 0, Len);
        }

        public DeviceInfo ReadDevice(string Path)
        {
            ulong Addr = Resolve(Path);
            if (Addr == 0)
                return null;

            var Inode = ReadInode(Addr);
            if (!Inode.IsCharacter && !Inode.IsBlock)
                return null;

            return new DeviceInfo(Inode.Major, Inode.Minor);
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            ulong Addr = Resolve(Path);
            if (Addr == 0)
                return null;

            var Dir = ReadInode(Addr);
            if (!Dir.IsDirectory)
                return null;

            var Res = new List<FilesystemEntry>();
            var Seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var Rec in ReadDirRecords(Dir))
            {
                if ((Rec.Name == ".") || (Rec.Name == ".."))
                    continue;
                if (!Seen.Add(Rec.Name))
                    continue;

                var Inode = ReadInode(Rec.Inode);
                if (Inode.Mode == 0)
                {
                    IsComplete = false;
                    continue;
                }

                FilesystemItemType Type = Universal.Helper.FsHelper.GetFsNodeType((ushort)Inode.Mode);
                if (Type == FilesystemItemType.Unknown)
                {
                    IsComplete = false;
                    continue;
                }

                string ChildPath = (Path == "/") ? ("/" + Rec.Name) : (Path.TrimEnd('/') + "/" + Rec.Name);
                uint Size = (uint)Math.Min(Math.Max(Inode.Size, 0), (long)uint.MaxValue);

                Res.Add(new FilesystemEntry(Type, ChildPath, Inode.Uid, Inode.Gid,
                    Inode.Mode & 0xFFF, Size)
                {
                    Modified = (Inode.Mtime != 0)
                        ? Universal.Helper.FsHelper.UnixSecondsToTime(Inode.Mtime)
                        : DateTime.MinValue,
                    Created = (Inode.Ctime != 0)
                        ? Universal.Helper.FsHelper.UnixSecondsToTime(Inode.Ctime)
                        : DateTime.MinValue,
                    InodeId = Rec.Inode,
                    LinkCount = Inode.Nlink
                });
            }

            return Res.ToArray();
        }

        // ----------------------------------------------------------- optional

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            var Inode = ReadInode(RootAddr);
            if (Inode.Mode == 0)
            {
                User = 0;
                Group = 0;
                Mode = 0;
                return false;
            }

            User = Inode.Uid;
            Group = Inode.Gid;
            Mode = Inode.Mode & 0xFFF;
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            ulong Addr = Resolve(Path);
            return (Addr == 0) ? null : ("gfs2:" + Addr.ToString());
        }
    }

    /// <summary>Big-endian primitives shared by the GFS2 reader and builder.</summary>
    internal static class Gfs2Util
    {
        public static ushort ReadU16(byte[] Raw, int Offset) =>
            (ushort)((Raw[Offset] << 8) | Raw[Offset + 1]);

        public static uint ReadU32(byte[] Raw, int Offset) =>
            ((uint)Raw[Offset] << 24) | ((uint)Raw[Offset + 1] << 16) |
            ((uint)Raw[Offset + 2] << 8) | Raw[Offset + 3];

        public static ulong ReadU64(byte[] Raw, int Offset) =>
            ((ulong)ReadU32(Raw, Offset) << 32) | ReadU32(Raw, Offset + 4);

        public static void WriteU16(byte[] Raw, int Offset, ushort Value)
        {
            Raw[Offset] = (byte)(Value >> 8);
            Raw[Offset + 1] = (byte)Value;
        }

        public static void WriteU32(byte[] Raw, int Offset, uint Value)
        {
            Raw[Offset] = (byte)(Value >> 24);
            Raw[Offset + 1] = (byte)(Value >> 16);
            Raw[Offset + 2] = (byte)(Value >> 8);
            Raw[Offset + 3] = (byte)Value;
        }

        public static void WriteU64(byte[] Raw, int Offset, ulong Value)
        {
            WriteU32(Raw, Offset, (uint)(Value >> 32));
            WriteU32(Raw, Offset + 4, (uint)Value);
        }

        public static string ReadCString(byte[] Raw, int Offset, int Max)
        {
            int Len = 0;
            while ((Len < Max) && (Offset + Len < Raw.Length) && (Raw[Offset + Len] != 0))
                Len++;

            return Encoding.UTF8.GetString(Raw, Offset, Len);
        }

        public static void WriteCString(byte[] Raw, int Offset, int Max, string Value)
        {
            byte[] Bytes = Encoding.UTF8.GetBytes(Value ?? "");
            int Copy = Math.Min(Bytes.Length, Max - 1);
            Array.Copy(Bytes, 0, Raw, Offset, Copy);
            Raw[Offset + Copy] = 0;
        }

        // ---- checksums (GFS2 uses crc32 for hashes/rgrp and crc32c for logs) ----

        private static readonly uint[] Crc32Table = BuildCrc32Table();
        private static readonly uint[] Crc32cTable = BuildCrc32cTable();

        private static uint[] BuildCrc32Table()
        {
            var Table = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                uint C = I;
                for (int K = 0; K < 8; K++)
                    C = (C & 1) != 0 ? (0xEDB88320u ^ (C >> 1)) : (C >> 1);
                Table[I] = C;
            }
            return Table;
        }

        private static uint[] BuildCrc32cTable()
        {
            var Table = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                uint C = I;
                for (int K = 0; K < 8; K++)
                    C = (C & 1) != 0 ? (0x82F63B78u ^ (C >> 1)) : (C >> 1);
                Table[I] = C;
            }
            return Table;
        }

        /// <summary>Raw crc32_le(~0, data) without the final inversion.</summary>
        public static uint Crc32Raw(byte[] Data, int Offset, int Length)
        {
            uint Crc = 0xFFFFFFFF;
            for (int I = 0; I < Length; I++)
                Crc = Crc32Table[(Crc ^ Data[Offset + I]) & 0xFF] ^ (Crc >> 8);
            return Crc;
        }

        /// <summary>Standard (zlib) CRC32: raw with the final inversion.</summary>
        public static uint Crc32(byte[] Data, int Offset, int Length) =>
            Crc32Raw(Data, Offset, Length) ^ 0xFFFFFFFF;

        /// <summary>Raw crc32c(Castagnoli, reflected) as stored in GFS2 log headers.</summary>
        public static uint Crc32c(byte[] Data, int Offset, int Length)
        {
            uint Crc = 0xFFFFFFFF;
            for (int I = 0; I < Length; I++)
                Crc = Crc32cTable[(Crc ^ Data[Offset + I]) & 0xFF] ^ (Crc >> 8);
            return Crc;
        }
    }
}
