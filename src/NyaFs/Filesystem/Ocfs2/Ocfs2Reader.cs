using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFs.Filesystem.Ocfs2
{
    /// <summary>Parsed OCFS2 dinode (only the fields the reader needs).</summary>
    internal sealed class Ocfs2Inode
    {
        public ulong Blkno;
        public ushort SuballocSlot;
        public ushort SuballocBit;
        public uint Clusters;
        public uint Uid;
        public uint Gid;
        public ulong Size;
        public ushort Mode;
        public ushort LinksCount;
        public uint Flags;
        public ulong Atime;
        public ulong Ctime;
        public ulong Mtime;
        public ulong Dtime;
        public ulong LastEbBlk;
        public ushort DynFeatures;
        public ushort XattrInlineSize;
        public ulong XattrLoc;
        public ulong DxRoot;
        public ulong Rdev;
        public int TreeDepth;
        public readonly List<Ocfs2Extent> Extents = new List<Ocfs2Extent>();
        public byte[] InlineData;
        public byte[] FastSymlink;

        public bool IsDirectory => (Mode & 0xF000) == 0x4000;
        public bool IsRegular => (Mode & 0xF000) == 0x8000;
        public bool IsSymlink => (Mode & 0xF000) == 0xA000;
        public bool IsCharacter => (Mode & 0xF000) == 0x2000;
        public bool IsBlock => (Mode & 0xF000) == 0x6000;
        public bool IsFifo => (Mode & 0xF000) == 0x1000;
        public bool IsSocket => (Mode & 0xF000) == 0xC000;
    }

    internal struct Ocfs2Extent
    {
        public uint Cpos;
        public uint Clusters;
        public ulong Blkno;
        public bool Unwritten;
    }

    /// <summary>
    /// OCFS2 volume reader.
    ///
    /// Handles both "max-compat" volumes (no incompatible features) and default
    /// mkfs.ocfs2 volumes: inline data, inline/extent xattrs, indexed directories,
    /// sparse and unwritten extents, extent trees, fast and extent symlinks,
    /// device/fifo/socket inodes and hard link identity (dinode block plus
    /// <c>i_links_count</c>).  The dx index of indexed directories is not used
    /// for lookups: directory names always live in the unindexed block list but
    /// for torn/repaired images the index may be stale, while the entries are
    /// authoritative.
    /// </summary>
    public class Ocfs2Reader : IFilesystemReader, IRootFsInfo, IRootXattrs,
        IDirectoryIdentity, IReadCompleteness
    {
        public const int SuperblockBlock = 2;
        public const int DinodeUnionOffset = 0xC0;  // id2
        public const int DinodeSize = 512;

        // ocfs2_dinode
        private const int OffGeneration = 0x08;
        private const int OffSuballocSlot = 0x0C;
        private const int OffSuballocBit = 0x0E;
        private const int OffLinksHi = 0x10;
        private const int OffXattrInlineSize = 0x12;
        private const int OffClusters = 0x14;
        private const int OffUid = 0x18;
        private const int OffGid = 0x1C;
        private const int OffSize = 0x20;
        private const int OffMode = 0x28;
        private const int OffLinksCount = 0x2A;
        private const int OffFlags = 0x2C;
        private const int OffAtime = 0x30;
        private const int OffCtime = 0x38;
        private const int OffMtime = 0x40;
        private const int OffDtime = 0x48;
        private const int OffBlkno = 0x50;
        private const int OffLastEbBlk = 0x58;
        private const int OffFsGeneration = 0x60;
        private const int OffAttr = 0x70;
        private const int OffDynFeatures = 0x76;
        private const int OffXattrLoc = 0x78;
        private const int OffDxRoot = 0x88;
        private const int OffRefcountLoc = 0x90;
        private const int OffId1 = 0xB8;

        // ocfs2_extent_list
        private const int ExtentListRecs = 0x10;
        private const int ExtentRecSize = 0x10;

        // ocfs2_extent_block
        private const int ExtBlockListOffset = 0x30;

        // ocfs2_inline_data
        private const int InlineDataCount = 0xC0;
        private const int InlineDataStart = 0xC8;

        // ocfs2_dir_entry
        private const int DirEntryHeaderSize = 12;
        private const int DirTrailerSize = 0x40;

        private const uint ValidFlag = 0x00000001;
        private const uint SuperBlockFlag = 0x00000020;
        private const uint LocalAllocFlag = 0x00000040;
        private const uint BitmapFlag = 0x00000080;
        private const uint JournalFlag = 0x00000100;
        private const uint HeartbeatFlag = 0x00000200;
        private const uint ChainFlag = 0x00000400;
        private const uint DeallocFlag = 0x00000800;

        private const ushort InlineDataFlag = 0x0001;
        private const ushort HasXattrFlag = 0x0002;
        private const ushort InlineXattrFlag = 0x0004;
        private const ushort IndexedDirFlag = 0x0008;

        private const uint FeatureIncompatMetaEcc = 0x0800;

        private const int ExtentUnwritten = 0x01;

        private const string InodeSignature = "INODE01";
        private const string ExtentBlockSignature = "EXBLK01";
        private const string DirTrailerSignature = "DIRTRL1";
        private const string XattrBlockSignature = "XATTR01";

        private readonly byte[] Data;
        private readonly int BlockSize;
        private readonly int ClusterSize;
        private readonly int BlocksPerCluster;
        private readonly ulong TotalBlocks;
        private readonly ulong TotalClusters;
        private readonly ulong RootBlkno;
        private readonly ulong SystemDirBlkno;
        private readonly uint FeatureIncompat;

        private readonly Dictionary<ulong, Ocfs2Inode> InodeCache = new Dictionary<ulong, Ocfs2Inode>();
        private readonly Dictionary<string, ulong> PathToBlkno = new Dictionary<string, ulong>(StringComparer.Ordinal);

        public bool IsComplete { get; private set; } = true;

        /// <summary>Volume label (from the superblock).</summary>
        public string Label { get; } = "";

        public static bool IsOcfs2(byte[] Raw)
        {
            if (Raw == null)
                return false;

            foreach (int Size in new[] { 512, 1024, 2048, 4096 })
            {
                int Offset = SuperblockBlock * Size;
                if (Raw.Length < Offset + DinodeSize)
                    continue;

                byte[] Sb = new byte[DinodeSize];
                Array.Copy(Raw, Offset, Sb, 0, DinodeSize);

                if (IsOcfs2Raw(Sb) && (ReadU32(Sb, DinodeUnionOffset + 0x38) == (uint)Bits(Size)))
                    return true;
            }

            return false;
        }

        private static int Bits(int Size)
        {
            int Res = 0;
            while ((1 << Res) < Size)
                Res++;
            return Res;
        }

        /// <summary>Check a dinode-sized buffer that starts at the superblock block.</summary>
        public static bool IsOcfs2Raw(byte[] Sb)
        {
            if ((Sb == null) || (Sb.Length < DinodeSize))
                return false;

            if (!SignatureAt(Sb, 0, "OCFSV2"))
                return false;

            int Mode = ReadU16(Sb, OffMode);
            uint Flags = ReadU32(Sb, OffFlags);
            uint BlockBits = ReadU32(Sb, DinodeUnionOffset + 0x38);
            uint ClusterBits = ReadU32(Sb, DinodeUnionOffset + 0x3C);
            ulong Root = ReadU64(Sb, DinodeUnionOffset + 0x28);

            if ((Flags & SuperBlockFlag) == 0)
                return false;
            if ((Mode & 0xF000) != 0)
                return false;
            if ((BlockBits < 9) || (BlockBits > 12) || (ClusterBits < BlockBits) || (ClusterBits > 20))
                return false;
            if (Root < 2)
                return false;

            return true;
        }

        public Ocfs2Reader(byte[] Raw)
        {
            if (Raw == null)
                throw new ArgumentNullException(nameof(Raw));

            Data = Raw;

            int Sb = -1;
            foreach (int Size in new[] { 512, 1024, 2048, 4096 })
            {
                int Offset = SuperblockBlock * Size;
                if (Raw.Length < Offset + DinodeSize)
                    continue;

                if (!SignatureAt(Data, Offset, "OCFSV2"))
                    continue;

                if (ReadU32(Data, Offset + DinodeUnionOffset + 0x38) != (uint)Bits(Size))
                    continue;

                Sb = Offset;
                break;
            }

            if (Sb < 0)
                throw new InvalidOperationException("OCFS2 superblock signature is missing");

            uint BlockBits = ReadU32(Data, Sb + DinodeUnionOffset + 0x38);
            uint ClusterBits = ReadU32(Data, Sb + DinodeUnionOffset + 0x3C);
            if ((BlockBits < 9) || (BlockBits > 12) || (ClusterBits < BlockBits) || (ClusterBits > 20))
                throw new InvalidOperationException("OCFS2 superblock has invalid block/cluster size");

            BlockSize = 1 << (int)BlockBits;
            ClusterSize = 1 << (int)ClusterBits;
            BlocksPerCluster = ClusterSize / BlockSize;

            TotalBlocks = (ulong)(Data.Length / BlockSize);
            TotalClusters = (ulong)(Data.Length / ClusterSize);

            ulong DeclaredClusters = ReadU32(Data, Sb + OffClusters);
            if ((DeclaredClusters > 0) && (DeclaredClusters < TotalClusters))
                TotalClusters = DeclaredClusters;

            RootBlkno = ReadU64(Data, Sb + DinodeUnionOffset + 0x28);
            SystemDirBlkno = ReadU64(Data, Sb + DinodeUnionOffset + 0x30);
            FeatureIncompat = ReadU32(Data, Sb + DinodeUnionOffset + 0x20);

            int LabelLen = 0;
            while ((LabelLen < 64) && (Data[Sb + DinodeUnionOffset + 0x50 + LabelLen] != 0))
                LabelLen++;
            Label = Encoding.UTF8.GetString(Data, Sb + DinodeUnionOffset + 0x50, LabelLen);
        }

        public ulong GetInodeBlkno(string Path) => Resolve(Path);

        // ---------------------------------------------------------------- helpers

        private static bool SignatureAt(byte[] Raw, int Offset, string Signature)
        {
            if ((Offset < 0) || (Offset + Signature.Length > Raw.Length))
                return false;

            for (int I = 0; I < Signature.Length; I++)
                if (Raw[Offset + I] != (byte)Signature[I])
                    return false;

            return true;
        }

        private static ushort ReadU16(byte[] Raw, int Offset) =>
            (ushort)(Raw[Offset] | (Raw[Offset + 1] << 8));

        private static uint ReadU32(byte[] Raw, int Offset) =>
            (uint)(Raw[Offset] | (Raw[Offset + 1] << 8) | (Raw[Offset + 2] << 16) | (Raw[Offset + 3] << 24));

        private static ulong ReadU64(byte[] Raw, int Offset) =>
            ReadU32(Raw, Offset) | ((ulong)ReadU32(Raw, Offset + 4) << 32);

        private int BlockOffset(ulong Blkno) => checked((int)(Blkno * (ulong)BlockSize));

        private bool InRange(ulong Blkno) => Blkno < TotalBlocks;

        // ----------------------------------------------------------------- inode

        /// <summary>Read and parse a dinode by its block number (cached).</summary>
        internal Ocfs2Inode ReadInode(ulong Blkno)
        {
            if (InodeCache.TryGetValue(Blkno, out Ocfs2Inode Cached))
                return Cached;

            Ocfs2Inode Res = new Ocfs2Inode { Blkno = Blkno };

            if (!InRange(Blkno))
            {
                IsComplete = false;
                return Res;
            }

            int Off = BlockOffset(Blkno);
            if (!SignatureAt(Data, Off, InodeSignature))
            {
                IsComplete = false;
                return Res;
            }

            Res.SuballocSlot = ReadU16(Data, Off + OffSuballocSlot);
            Res.SuballocBit = ReadU16(Data, Off + OffSuballocBit);
            Res.Clusters = ReadU32(Data, Off + OffClusters);
            Res.Uid = ReadU32(Data, Off + OffUid);
            Res.Gid = ReadU32(Data, Off + OffGid);
            Res.Size = ReadU64(Data, Off + OffSize);
            Res.Mode = ReadU16(Data, Off + OffMode);
            Res.LinksCount = ReadU16(Data, Off + OffLinksCount);
            Res.Flags = ReadU32(Data, Off + OffFlags);
            Res.Atime = ReadU64(Data, Off + OffAtime);
            Res.Ctime = ReadU64(Data, Off + OffCtime);
            Res.Mtime = ReadU64(Data, Off + OffMtime);
            Res.Dtime = ReadU64(Data, Off + OffDtime);
            Res.LastEbBlk = ReadU64(Data, Off + OffLastEbBlk);
            Res.XattrInlineSize = ReadU16(Data, Off + OffXattrInlineSize);
            Res.DynFeatures = ReadU16(Data, Off + OffDynFeatures);
            Res.XattrLoc = ReadU64(Data, Off + OffXattrLoc);
            Res.DxRoot = ReadU64(Data, Off + OffDxRoot);
            Res.Rdev = ReadU64(Data, Off + OffId1);

            bool IsSuper = (Res.Flags & SuperBlockFlag) != 0;
            bool HasExtentList = !IsSuper &&
                ((Res.Flags & (LocalAllocFlag | ChainFlag | DeallocFlag)) == 0) &&
                !((Res.DynFeatures & InlineDataFlag) != 0);

            if (HasExtentList)
            {
                if (Res.IsSymlink && (Res.Clusters == 0))
                {
                    int Len = (int)Math.Min(Res.Size, (ulong)(BlockSize - DinodeUnionOffset));
                    Res.FastSymlink = new byte[Len];
                    Array.Copy(Data, Off + DinodeUnionOffset, Res.FastSymlink, 0, Len);
                }
                else
                {
                    int MaxRecs = (BlockSize - DinodeUnionOffset - ExtentListRecs) / ExtentRecSize;
                    if ((Res.DynFeatures & InlineXattrFlag) != 0)
                        MaxRecs = (BlockSize - DinodeUnionOffset - ExtentListRecs - Res.XattrInlineSize) / ExtentRecSize;
                    if (MaxRecs < 0)
                        MaxRecs = 0;

                    Res.TreeDepth = ReadU16(Data, Off + DinodeUnionOffset);
                    ReadExtentList(Res, Off + DinodeUnionOffset, MaxRecs, 0);
                }
            }

            if ((Res.DynFeatures & InlineDataFlag) != 0)
            {
                int Count = ReadU16(Data, Off + InlineDataCount);
                if ((Count < 0) || (InlineDataStart + Count > BlockSize))
                    Count = BlockSize - InlineDataStart;

                Res.InlineData = new byte[Count];
                Array.Copy(Data, Off + InlineDataStart, Res.InlineData, 0, Count);
            }

            InodeCache[Blkno] = Res;
            return Res;
        }

        /// <summary>Expand an extent list (recursively through extent blocks).</summary>
        private void ReadExtentList(Ocfs2Inode Inode, int ListOffset, int MaxRecs, int Depth)
        {
            if (Depth > 8)
            {
                IsComplete = false;
                return;
            }

            int TreeDepth = ReadU16(Data, ListOffset + 0x00);
            int NextFree = ReadU16(Data, ListOffset + 0x04);
            if ((NextFree < 0) || (NextFree > MaxRecs))
                NextFree = MaxRecs;

            for (int I = 0; I < NextFree; I++)
            {
                int Rec = ListOffset + ExtentListRecs + I * ExtentRecSize;
                if ((Rec + ExtentRecSize) > Data.Length)
                    break;

                uint Cpos = ReadU32(Data, Rec + 0x00);
                uint Clusters;
                bool Unwritten;
                int Flags;
                if (TreeDepth == 0)
                {
                    Clusters = ReadU16(Data, Rec + 0x04);
                    Flags = Data[Rec + 0x07];
                    Unwritten = (Flags & ExtentUnwritten) != 0;
                }
                else
                {
                    Clusters = ReadU32(Data, Rec + 0x04);
                    Unwritten = false;
                }

                ulong Blkno = ReadU64(Data, Rec + 0x08);

                if (TreeDepth == 0)
                {
                    if (Clusters == 0)
                        continue;

                    Inode.Extents.Add(new Ocfs2Extent
                    {
                        Cpos = Cpos,
                        Clusters = Clusters,
                        Blkno = Blkno,
                        Unwritten = Unwritten
                    });
                }
                else
                {
                    if (!InRange(Blkno))
                    {
                        IsComplete = false;
                        continue;
                    }

                    int EbOff = BlockOffset(Blkno);
                    if (!SignatureAt(Data, EbOff, ExtentBlockSignature))
                    {
                        IsComplete = false;
                        continue;
                    }

                    int EbRecs = (BlockSize - ExtBlockListOffset - ExtentListRecs) / ExtentRecSize;
                    ReadExtentList(Inode, EbOff + ExtBlockListOffset, EbRecs, Depth + 1);
                }
            }
        }

        /// <summary>
        /// Enumerate data blocks in file order. The key is the logical block index,
        /// the value is the physical block number. Holes and unwritten extents are
        /// simply absent from the result (readers treat them as zeroes).
        /// </summary>
        private List<KeyValuePair<ulong, ulong>> MapBlocks(Ocfs2Inode Inode, out bool Sparse)
        {
            Sparse = false;
            var Res = new List<KeyValuePair<ulong, ulong>>();
            var Recs = new List<Ocfs2Extent>(Inode.Extents);
            Recs.Sort((A, B) => A.Cpos.CompareTo(B.Cpos));

            uint Expected = 0;
            foreach (var R in Recs)
            {
                if (R.Cpos > Expected)
                    Sparse = true;
                if (R.Unwritten)
                {
                    Sparse = true;
                    Expected = R.Cpos + R.Clusters;
                    continue;
                }

                for (uint C = 0; C < R.Clusters; C++)
                {
                    ulong First = R.Blkno + C * (ulong)BlocksPerCluster;
                    for (int P = 0; P < BlocksPerCluster; P++)
                        Res.Add(new KeyValuePair<ulong, ulong>(
                            ((ulong)R.Cpos + C) * (ulong)BlocksPerCluster + (ulong)P,
                            First + (ulong)P));
                }

                Expected = R.Cpos + R.Clusters;
            }

            return Res;
        }

        /// <summary>Read the full content of an inode (files, symlink targets and directories).</summary>
        internal byte[] ReadFileData(Ocfs2Inode Inode)
        {
            if ((Inode.DynFeatures & InlineDataFlag) != 0)
                return Inode.InlineData ?? Array.Empty<byte>();

            if (Inode.Extents.Count == 0)
                return Array.Empty<byte>();

            long Size = (long)Inode.Size;
            if (Size < 0)
                Size = 0;

            // i_size is authoritative (holes at the end must read back as zeroes).
            // Clamp only obviously bogus sizes to the volume size.
            long Allocated = (long)Inode.Clusters * ClusterSize;
            if (Size == 0)
                Size = Allocated;

            long VolumeBytes = (long)TotalClusters * ClusterSize;
            if (Size > VolumeBytes)
            {
                IsComplete = false;
                Size = VolumeBytes;
            }

            if (Size > int.MaxValue)
            {
                Log.Error(0, "OCFS2 file is too large to materialize: " + Size + " bytes");
                IsComplete = false;
                Size = int.MaxValue;
            }

            byte[] Res = new byte[Size];
            var Blocks = MapBlocks(Inode, out _);
            foreach (var B in Blocks)
            {
                long Dst = (long)B.Key * BlockSize;
                if (Dst >= Size)
                    break;
                if (B.Value >= TotalBlocks)
                {
                    IsComplete = false;
                    continue;
                }

                int Src = BlockOffset(B.Value);
                int Len = (int)Math.Min(BlockSize, Size - Dst);
                Array.Copy(Data, Src, Res, Dst, Len);
            }

            return Res;
        }

        // ------------------------------------------------------------- directory

        private sealed class DirRecord
        {
            public string Name;
            public ulong Inode;
            public byte FileType;
        }

        private List<DirRecord> ReadDirRecords(Ocfs2Inode Inode)
        {
            var Res = new List<DirRecord>();

            if ((Inode.DynFeatures & InlineDataFlag) != 0)
            {
                byte[] Inline = Inode.InlineData ?? Array.Empty<byte>();
                ParseDirBlock(Inline, Res);
                return Res;
            }

            var Blocks = MapBlocks(Inode, out _);
            foreach (var B in Blocks)
            {
                if (B.Value >= TotalBlocks)
                {
                    IsComplete = false;
                    continue;
                }

                int Off = BlockOffset(B.Value);
                byte[] Block = new byte[BlockSize];
                Array.Copy(Data, Off, Block, 0, BlockSize);
                ParseDirBlock(Block, Res);
            }

            return Res;
        }

        private void ParseDirBlock(byte[] Block, List<DirRecord> Out)
        {
            int End = Block.Length;
            if ((FeatureIncompat & FeatureIncompatMetaEcc) != 0)
            {
                int Trailer = Block.Length - DirTrailerSize;
                if ((Trailer > 0) && SignatureAt(Block, Trailer + 0x10, DirTrailerSignature))
                    End = Trailer;
            }

            int Pos = 0;
            while ((Pos + DirEntryHeaderSize) <= End)
            {
                ulong Ino = ReadU64(Block, Pos);
                int RecLen = ReadU16(Block, Pos + 8);
                int NameLen = Block[Pos + 10];
                byte FileType = Block[Pos + 11];

                if (RecLen < DirEntryHeaderSize)
                    break;

                int MaxName = RecLen - DirEntryHeaderSize;
                if ((NameLen > MaxName) || (NameLen > 255))
                    NameLen = Math.Min(MaxName, 255);

                if ((Ino != 0) && (NameLen > 0))
                {
                    string Name = Encoding.UTF8.GetString(Block, Pos + DirEntryHeaderSize, NameLen);
                    Out.Add(new DirRecord { Name = Name, Inode = Ino, FileType = FileType });
                }

                Pos += RecLen;
                if (Pos > End)
                    break;
            }
        }

        // ------------------------------------------------------------ path lookup

        private static string GetName(string Path)
        {
            int Pos = Path.LastIndexOf('/');
            return (Pos >= 0) ? Path.Substring(Pos + 1) : Path;
        }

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
                return RootBlkno;

            if (PathToBlkno.TryGetValue(Path, out ulong Cached))
                return Cached;

            string Normalized = Path.TrimEnd('/');
            if (Normalized.Length == 0)
                return RootBlkno;

            ulong Current = RootBlkno;
            foreach (string Part in Normalized.Substring(1).Split('/'))
            {
                if (Part.Length == 0)
                    continue;

                var Inode = ReadInode(Current);
                if (!Inode.IsDirectory)
                    return 0;

                ulong Next = 0;
                foreach (var R in ReadDirRecords(Inode))
                {
                    if ((R.Name == ".") || (R.Name == ".."))
                        continue;
                    if (R.Name == Part)
                    {
                        Next = R.Inode;
                        break;
                    }
                }

                if (Next == 0)
                    return 0;

                Current = Next;
            }

            PathToBlkno[Path] = Current;
            return Current;
        }

        // ------------------------------------------------------- IFilesystemReader

        public byte[] Read(string Path)
        {
            ulong Blkno = Resolve(Path);
            if (Blkno == 0)
                return null;

            var Inode = ReadInode(Blkno);
            if (!Inode.IsRegular)
                return null;

            return ReadFileData(Inode);
        }

        public string ReadLink(string Path)
        {
            ulong Blkno = Resolve(Path);
            if (Blkno == 0)
                return null;

            var Inode = ReadInode(Blkno);
            if (!Inode.IsSymlink)
                return null;

            if (Inode.FastSymlink != null)
                return Encoding.UTF8.GetString(Inode.FastSymlink);

            byte[] Target = ReadFileData(Inode);
            long Len = Math.Min(Target.LongLength, (long)Inode.Size);
            return Encoding.UTF8.GetString(Target, 0, (int)Len);
        }

        public DeviceInfo ReadDevice(string Path)
        {
            ulong Blkno = Resolve(Path);
            if (Blkno == 0)
                return null;

            var Inode = ReadInode(Blkno);
            if (!Inode.IsCharacter && !Inode.IsBlock)
                return null;

            DecodeRdev(Inode.Rdev, out uint Major, out uint Minor);
            return new DeviceInfo(Major, Minor);
        }

        /// <summary>Decode ocfs2's i_rdev (huge_encode_dev / new_encode_dev layout).</summary>
        private static void DecodeRdev(ulong Rdev, out uint Major, out uint Minor)
        {
            uint Low = (uint)(Rdev & 0xFFFFFFFF);
            uint High = (uint)(Rdev >> 32);

            Major = ((Low >> 8) & 0xFFF) | ((High & 0xFFFFF) << 12);
            Minor = (Low & 0xFF) | ((Low >> 12) & 0xFFF00) | ((High >> 20) << 20);
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            ulong Blkno = Resolve(Path);
            if (Blkno == 0)
                return null;

            var DirInode = ReadInode(Blkno);
            if (!DirInode.IsDirectory)
                return null;

            var Res = new List<FilesystemEntry>();
            var Seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var R in ReadDirRecords(DirInode))
            {
                if ((R.Name == ".") || (R.Name == ".."))
                    continue;
                if (!Seen.Add(R.Name))
                    continue;

                var Inode = ReadInode(R.Inode);
                if ((Inode.Flags & ValidFlag) == 0)
                {
                    IsComplete = false;
                    continue;
                }

                FilesystemItemType Type = FsHelperGetType(Inode.Mode);
                if (Type == FilesystemItemType.Unknown)
                {
                    IsComplete = false;
                    continue;
                }

                string ChildPath = (Path == "/") ? ("/" + R.Name) : (Path.TrimEnd('/') + "/" + R.Name);
                uint Size = (uint)Math.Min(Inode.Size, (ulong)uint.MaxValue);
                var Entry = new FilesystemEntry(Type, ChildPath, Inode.Uid, Inode.Gid, (uint)(Inode.Mode & 0xFFF), Size)
                {
                    Xattrs = ReadInodeXattrs(Inode),
                    Modified = (Inode.Mtime != 0)
                        ? Universal.Helper.FsHelper.UnixSecondsToTime((long)Inode.Mtime)
                        : DateTime.MinValue,
                    Created = (Inode.Ctime != 0)
                        ? Universal.Helper.FsHelper.UnixSecondsToTime((long)Inode.Ctime)
                        : DateTime.MinValue,
                    InodeId = R.Inode,
                    LinkCount = Inode.LinksCount
                };

                Res.Add(Entry);
            }

            return Res.ToArray();
        }

        private static FilesystemItemType FsHelperGetType(ushort Mode) =>
            Universal.Helper.FsHelper.GetFsNodeType(Mode);

        // -------------------------------------------------------------- xattrs

        internal Dictionary<string, byte[]> ReadInodeXattrs(Ocfs2Inode Inode)
        {
            Dictionary<string, byte[]> Res = null;

            if ((Inode.DynFeatures & InlineXattrFlag) != 0 && (Inode.XattrInlineSize > 0))
                Res = ReadInlineXattrs(Inode);

            else if ((Inode.DynFeatures & HasXattrFlag) != 0 && (Inode.XattrLoc != 0))
                Res = ReadXattrBlock(Inode);

            return (Res != null && Res.Count > 0) ? Res : null;
        }

        private Dictionary<string, byte[]> ReadInlineXattrs(Ocfs2Inode Inode)
        {
            int Size = Inode.XattrInlineSize;
            if ((Size <= 0) || (Size > BlockSize))
                return null;

            int Start = BlockOffset(Inode.Blkno) + BlockSize - Size;
            return ParseXattrHeader(Start, Size);
        }

        private Dictionary<string, byte[]> ReadXattrBlock(Ocfs2Inode Inode)
        {
            if (!InRange(Inode.XattrLoc))
            {
                IsComplete = false;
                return null;
            }

            int Off = BlockOffset(Inode.XattrLoc);
            if (!SignatureAt(Data, Off, XattrBlockSignature))
            {
                IsComplete = false;
                return null;
            }

            int Flags = ReadU16(Data, Off + 0x20);
            if ((Flags & 0x1) != 0)
            {
                // The xattr tree stores entries in b-tree leaves; not decoded.
                IsComplete = false;
                return null;
            }

            return ParseXattrHeader(Off + 0x30, BlockSize - 0x30);
        }

        private Dictionary<string, byte[]> ParseXattrHeader(int HeaderOffset, int Available)
        {
            if ((HeaderOffset < 0) || (Available < 0x10) || (HeaderOffset + 0x10 > Data.Length))
                return null;

            int Count = ReadU16(Data, HeaderOffset + 0x00);
            if ((Count <= 0) || (Count > 256))
                return null;

            if ((0x10 + Count * 0x10) > Available)
                return null;

            var Res = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            for (int I = 0; I < Count; I++)
            {
                int Entry = HeaderOffset + 0x10 + I * 0x10;
                if ((Entry + 0x10) > Data.Length)
                    break;

                int NameOff = ReadU16(Data, Entry + 0x04);
                int NameLen = Data[Entry + 0x06];
                int Type = Data[Entry + 0x07];
                long ValueSize = (long)ReadU64(Data, Entry + 0x08);

                bool Local = (Type & 0x80) != 0;
                string Prefix = XattrPrefix(Type & 0x7F);
                if (Prefix == null)
                    continue;

                int NamePos = HeaderOffset + NameOff;
                if ((NamePos < 0) || ((NamePos + NameLen) > Data.Length) || (NameLen <= 0))
                    continue;

                string Name = Prefix + Encoding.UTF8.GetString(Data, NamePos, NameLen);
                if (!Local)
                {
                    // Value lives in an extent-backed xattr value root: not decoded.
                    IsComplete = false;
                    continue;
                }

                int ValuePos = NamePos + ((NameLen + 3) & ~3);
                if ((ValueSize < 0) || (ValuePos + ValueSize > Data.Length))
                {
                    IsComplete = false;
                    continue;
                }

                byte[] Value = new byte[ValueSize];
                Array.Copy(Data, ValuePos, Value, 0, (int)ValueSize);
                Res[Name] = Value;
            }

            return Res;
        }

        private static string XattrPrefix(int Type)
        {
            // enum ocfs2_xattr_type (fs/ocfs2/xattr.h): 1..5
            switch (Type)
            {
                case 1: return "user.";
                case 2: return "system.posix_acl_access";
                case 3: return "system.posix_acl_default";
                case 4: return "trusted.";
                case 5: return "security.";
                default: return null;
            }
        }

        // ------------------------------------------------------- optional info

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            var Inode = ReadInode(RootBlkno);
            if ((Inode.Flags & ValidFlag) == 0)
            {
                User = 0;
                Group = 0;
                Mode = 0;
                return false;
            }

            User = Inode.Uid;
            Group = Inode.Gid;
            Mode = (uint)(Inode.Mode & 0xFFF);
            return true;
        }

        public Dictionary<string, byte[]> GetRootXattrs() => ReadInodeXattrs(ReadInode(RootBlkno));

        public string GetDirectoryIdentity(string Path)
        {
            ulong Blkno = Resolve(Path);
            return (Blkno == 0) ? null : ("ocfs2:" + Blkno.ToString());
        }
    }
}
