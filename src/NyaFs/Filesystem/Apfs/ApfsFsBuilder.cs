using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFs.Filesystem.Apfs
{
    /// <summary>
    /// APFS container builder for a fresh, empty, single-volume container.
    ///
    /// The layout follows <c>mkapfs</c>: 4096 byte blocks, the container
    /// superblock at block 0 with a checkpoint superblock copy and a checkpoint
    /// map in the descriptor area, the reaper/space manager/free queue roots in
    /// the checkpoint data area, the container and volume object maps, the
    /// volume superblock, an empty catalog root holding the <c>root</c> and
    /// <c>private-dir</c> inodes, and empty extent-reference and snapshot
    /// metadata trees.
    ///
    /// Only an empty volume is supported in this stage; any file, directory,
    /// symlink, device, fifo or socket is rejected by <see cref="CheckFilesystem"/>.
    /// </summary>
    public sealed class ApfsFsBuilder : IFilesystemBuilder
    {
        public const int BlockSize = 4096;

        /// <summary>Smallest container <c>mkapfs</c> accepts.</summary>
        public const long MinimumBytes = 512L * 1024;

        /// <summary>Largest image produced by this builder.</summary>
        public const long MaximumBytes = 2L * 1024 * 1024 * 1024 - BlockSize;

        private const uint Xid = 1;
        private const ulong SpacemanOid = 1024;
        private const ulong ReaperOid = 1025;
        private const ulong FirstVolumeOid = 1026;
        private const ulong CatRootOid = 1027;
        private const ulong IpFreeQueueOid = 1028;
        private const ulong MainFreeQueueOid = 1029;

        private const uint ObjEphemeral = 0x80000000;
        private const uint ObjPhysical = 0x40000000;

        private const uint TypeNxSuperblock = 0x01;
        private const uint TypeBtree = 0x02;
        private const uint TypeSpaceman = 0x05;
        private const uint TypeSpacemanCib = 0x07;
        private const uint TypeSpacemanFreeQueue = 0x09;
        private const uint TypeOmap = 0x0B;
        private const uint TypeCheckpointMap = 0x0C;
        private const uint TypeFs = 0x0D;
        private const uint TypeFsTree = 0x0E;
        private const uint TypeBlockrefTree = 0x0F;
        private const uint TypeSnapMetaTree = 0x10;
        private const uint TypeNxReaper = 0x11;

        private const int BtreeRoot = 0x01;
        private const int BtreeLeaf = 0x02;
        private const int BtreeFixed = 0x04;

        private const int ObjHeaderSize = 0x20;
        private const int BtreeNodeHeaderSize = 0x38;
        private const int BtreeInfoSize = 40;
        private const int BlocksPerChunk = 8 * BlockSize;
        private const int ChunkInfoSize = 32;
        private const int CibHeaderSize = 0x28;
        private const int CibAddrHeaderSize = 0x28;

        private const int MaxNameBytes = 255;
        private const int SymlinkMode = 0xA1FF;

        private static readonly byte[] NxMagic = Encoding.ASCII.GetBytes("NXSB");
        private static readonly byte[] VolumeMagic = Encoding.ASCII.GetBytes("APSB");

        private readonly string Label;
        private readonly long RequestedBytes;

        private int UnsupportedItems;
        private string UnsupportedReason;
        private uint RootUid;
        private uint RootGid;
        private uint RootMode = 0x1ED;

        public ApfsFsBuilder(long RequestedBytes, string Label = null)
        {
            this.RequestedBytes = RequestedBytes;
            this.Label = Label ?? "";
        }

        // ------------------------------------------------------------------ model

        private static string GetName(string Path)
        {
            int Pos = Path.LastIndexOf('/');
            return (Pos >= 0) ? Path.Substring(Pos + 1) : Path;
        }

        private static bool IsRoot(string Path) =>
            string.IsNullOrEmpty(Path) || (Path == "/");

        public void Directory(string Path, uint User, uint Group, uint Mode)
        {
            if (IsRoot(Path))
            {
                RootUid = User;
                RootGid = Group;
                RootMode = Mode & 0xFFF;
                return;
            }

            Reject("directories", GetName(Path));
        }

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode) =>
            Reject("files", GetName(Path));

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            Reject("symlinks", GetName(Path));

        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Reject("character devices", GetName(Path));

        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Reject("block devices", GetName(Path));

        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Reject("fifos", GetName(Path));

        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Reject("sockets", GetName(Path));

        private void Reject(string What, string Name)
        {
            UnsupportedItems++;
            if (UnsupportedReason == null)
                UnsupportedReason = $"APFS writer only supports an empty volume (found {What} '{Name}')";
        }

        // ------------------------------------------------------------- validation

        /// <summary>Suggested image size for a filesystem tree.</summary>
        public static long ImageSize(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            long Size = MinimumBytes;
            if ((Fs != null) && (Fs.Fs != null) && (Fs.Fs.Root != null))
            {
                long Entries = CountEntries(Fs.Fs.Root);
                Size = Math.Max(MinimumBytes, Entries * 256 + (1L << 20));
            }

            if (Size > MaximumBytes)
                Size = MaximumBytes;

            return (Size + BlockSize - 1) & ~(long)(BlockSize - 1);
        }

        private static long CountEntries(Universal.Items.Dir Dir)
        {
            long Res = 0;
            foreach (var Item in Dir.Items)
            {
                Res++;
                if (Item is Universal.Items.Dir Sub)
                    Res += CountEntries(Sub);
            }

            return Res;
        }

        /// <summary>Validate the filesystem tree; logs the first problem.</summary>
        public bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
            {
                Log.Error(0, "APFS writer has no filesystem tree");
                return false;
            }

            if (Encoding.UTF8.GetByteCount(Label) > MaxNameBytes)
            {
                Log.Error(0, $"APFS volume name is longer than {MaxNameBytes} bytes");
                return false;
            }

            if (Label.IndexOf('\0') >= 0)
            {
                Log.Error(0, "APFS volume name contains a NUL byte");
                return false;
            }

            if ((Fs.Fs.Root.Items != null) && (Fs.Fs.Root.Items.Count > 0))
            {
                Log.Error(0, "APFS writer only supports an empty volume");
                return false;
            }

            if ((Fs.Fs.Root.Xattrs != null) && (Fs.Fs.Root.Xattrs.Count > 0))
            {
                Log.Error(0, "APFS writer does not support extended attributes");
                return false;
            }

            long Size = (Fs.FsSize > 0) ? Fs.FsSize : ImageSize(Fs);
            if (Size < MinimumBytes)
            {
                Log.Error(0, $"APFS volume is too small (at least {MinimumBytes / 1024} KiB is required)");
                return false;
            }
            if (Size > MaximumBytes)
            {
                Log.Error(0, $"APFS volume is limited to {MaximumBytes} bytes");
                return false;
            }

            if (UnsupportedItems > 0)
            {
                Log.Error(0, UnsupportedReason);
                return false;
            }

            return true;
        }

        // ---------------------------------------------------------------- layout

        private static int CpointDescBlocks(int Blocks)
        {
            if (Blocks < 512 * 1024 / 4)
                return 8;
            if (Blocks < 1024 * 1024 / 4)
                return 12;
            if (Blocks < 50 * 1024 * 1024 / 4)
            {
                uint Off512M = (uint)((Blocks - 1024 * 1024 / 4) / (512 * 1024 / 4));
                return 20 + (int)(60 * Off512M / 23);
            }

            return 280;
        }

        private static int CpointDataBlocks(int Blocks)
        {
            if (Blocks < 4545)
                return 52;
            if (Blocks < 13633)
                return 124;
            if (Blocks < 36353)
                return 160 + 36 * ((Blocks - 13633) / 4544);
            if (Blocks < 131777)
                return 308 + 4 * ((Blocks - 36353) / 4544);
            if (Blocks < 262144)
                return 648 + 4 * ((Blocks - 131777) / 4544);
            if (Blocks == 262144)
                return 992;
            if (Blocks < 1048576)
            {
                int Off512M = (Blocks - 262144) / 131072;
                long Base = 261280L + (long)Off512M * 131776L;
                return 1248 + 488 * Off512M + 4 * (int)(((long)Blocks - Base) / 2272);
            }
            if (Blocks < 4063232)
                return 4112 + 256 * ((Blocks - 1048576) / 131072);

            return 27672;
        }

        private static ushort IpFreeQueueNodeLimit(ulong Chunks)
        {
            int Res = (int)(3 * (Chunks + 751) / 1127) - 1;
            if (Res == 2)
                Res = 3;
            return (ushort)Math.Max(Res, 1);
        }

        private static ushort MainFreeQueueNodeLimit(ulong Blocks)
        {
            long Res;
            if (Blocks < 0x40000)
                Res = 1 + (long)(Blocks - 1) / 4544;
            else if (Blocks < 0x100000)
                Res = 116 + ((long)Blocks - 261281) / 2272;
            else
                Res = 512;

            if (Res == 2)
                Res = 3;
            return (ushort)Math.Max(Res, 1);
        }

        // ------------------------------------------------------------------ build

        public byte[] GetFilesystemImage()
        {
            if (UnsupportedItems > 0)
                throw new InvalidOperationException(UnsupportedReason);

            long Size = (RequestedBytes > 0) ? RequestedBytes : MinimumBytes;
            Size = (Size + BlockSize - 1) & ~(long)(BlockSize - 1);
            if (Size < MinimumBytes)
                Size = MinimumBytes;
            if (Size > MaximumBytes)
                throw new ArgumentOutOfRangeException(nameof(RequestedBytes),
                    $"APFS container is limited to {MaximumBytes} bytes");

            int Blocks = checked((int)(Size / BlockSize));
            int DescBlocks = CpointDescBlocks(Blocks);
            int DataBlocks = CpointDataBlocks(Blocks);
            int CpointEnd = 1 + DescBlocks + DataBlocks;

            int MainOmap = CpointEnd;
            int MainOmapRoot = MainOmap + 1;
            int FirstVolume = MainOmapRoot + 1;
            int VolOmap = FirstVolume + 1;
            int VolOmapRoot = VolOmap + 1;
            int CatRoot = VolOmapRoot + 1;
            int ExtrefRoot = CatRoot + 1;
            int SnapRoot = ExtrefRoot + 1;
            int IpBmapBase = CpointEnd + 10;

            // Space manager geometry.
            int Chunks = (Blocks + BlocksPerChunk - 1) / BlocksPerChunk;
            int ChunksPerCib = (BlockSize - CibHeaderSize) / ChunkInfoSize;
            int Cibs = (Chunks + ChunksPerCib - 1) / ChunksPerCib;
            int CibsPerCab = (BlockSize - CibAddrHeaderSize) / 8;
            int Cabs = (Cibs + CibsPerCab - 1) / CibsPerCab;
            if (Cabs == 1)
                Cabs = 0;

            ulong IpBlocks = (ulong)(Chunks + Cibs + Cabs) * 3;
            int IpBmSize = (int)((IpBlocks + BlocksPerChunk - 1) / BlocksPerChunk);
            int IpBmapBlocks = 16 * IpBmSize;
            int IpBase = IpBmapBase + IpBmapBlocks;

            int BmAddrOff = 0x150 + 8 * IpBmSize;
            int BmFreeNextOff = BmAddrOff + ((2 * IpBmSize + 7) & ~7);
            int CibAddrBase = BmFreeNextOff + IpBmapBlocks * 2;
            int EntryCount = (Cabs > 1) ? Cabs : Cibs;
            int SpacemanBytes = ((EntryCount * 8 + CibAddrBase + BlockSize - 1) / BlockSize) * BlockSize;

            int SpacemanBlocks = SpacemanBytes / BlockSize;
            int EphemeralBlocks = 1 + SpacemanBlocks + 2;
            if (EphemeralBlocks >= DataBlocks / 4)
                throw new InvalidOperationException("APFS space manager does not fit the checkpoint data area");

            int ReaperBlock = 1 + DescBlocks;
            int SpacemanBlock = ReaperBlock + 1;
            int IpQueueBlock = SpacemanBlock + SpacemanBlocks;
            int MainQueueBlock = IpQueueBlock + 1;

            int UsedChunksEnd = (IpBase + (int)IpBlocks + BlocksPerChunk - 1) / BlocksPerChunk;
            ulong UsedBlocks = CountUsedBlocks(Blocks, DescBlocks, DataBlocks, IpBmapBlocks, IpBase, IpBlocks, UsedChunksEnd);

            // The output array must stay within the CLR limit.
            long TotalBytes = (long)Blocks * BlockSize;
            if (TotalBytes > int.MaxValue - 64)
                throw new ArgumentOutOfRangeException(nameof(RequestedBytes), "APFS image is too large for a byte array");

            var Img = new byte[TotalBytes];

            // ------------------------------------------------------------ NXSB
            var Nx = new byte[BlockSize];
            Nx[0x20] = NxMagic[0]; Nx[0x21] = NxMagic[1]; Nx[0x22] = NxMagic[2]; Nx[0x23] = NxMagic[3];
            ApfsUtil.WriteU32(Nx, 0x24, BlockSize);
            ApfsUtil.WriteU64(Nx, 0x28, (ulong)Blocks);
            ApfsUtil.WriteU64(Nx, 0x30, 0);
            ApfsUtil.WriteU64(Nx, 0x38, 0);
            ApfsUtil.WriteU64(Nx, 0x40, 0x2);  // APFS_NX_INCOMPAT_VERSION2
            WriteUuid(Nx, 0x48);
            ApfsUtil.WriteU64(Nx, 0x58, 1124);
            ApfsUtil.WriteU64(Nx, 0x60, 2);
            ApfsUtil.WriteU32(Nx, 0x68, (uint)DescBlocks);
            ApfsUtil.WriteU32(Nx, 0x6C, (uint)DataBlocks);
            ApfsUtil.WriteU64(Nx, 0x70, 1);
            ApfsUtil.WriteU64(Nx, 0x78, (ulong)(1 + DescBlocks));
            ApfsUtil.WriteU32(Nx, 0x80, 2);
            ApfsUtil.WriteU32(Nx, 0x84, (uint)EphemeralBlocks);
            ApfsUtil.WriteU32(Nx, 0x88, 0);
            ApfsUtil.WriteU32(Nx, 0x8C, 2);
            ApfsUtil.WriteU32(Nx, 0x90, 0);
            ApfsUtil.WriteU32(Nx, 0x94, (uint)EphemeralBlocks);
            ApfsUtil.WriteU64(Nx, 0x98, SpacemanOid);
            ApfsUtil.WriteU64(Nx, 0xA0, (ulong)MainOmap);
            ApfsUtil.WriteU64(Nx, 0xA8, ReaperOid);
            ApfsUtil.WriteU32(Nx, 0xB0, 0);
            ApfsUtil.WriteU32(Nx, 0xB4, MaxVolumes(Size));
            ApfsUtil.WriteU64(Nx, 0xB8, FirstVolumeOid);

            ulong MinBlockCount = (Size < 128L * 1024 * 1024)
                ? MainFreeQueueNodeLimit((ulong)Blocks)
                : 8UL;
            ApfsUtil.WriteU64(Nx, 0x520, (MinBlockCount << 32) | (4UL << 16) | 1);

            WriteObjectHeader(Nx, 0, BlockSize, 1, ObjEphemeral | TypeNxSuperblock, 0);
            Array.Copy(Nx, 0, Img, 0, BlockSize);
            Array.Copy(Nx, 0, Img, 2 * BlockSize, BlockSize);

            // -------------------------------------------------- checkpoint areas
            var Cpm = new byte[BlockSize];
            ApfsUtil.WriteU32(Cpm, 0x20, 1);
            ApfsUtil.WriteU32(Cpm, 0x24, 4);
            WriteCheckpointMapEntry(Cpm, 0x28, ObjEphemeral | TypeNxReaper, 0, BlockSize, ReaperOid, (ulong)ReaperBlock);
            WriteCheckpointMapEntry(Cpm, 0x50, ObjEphemeral | TypeSpaceman, 0, SpacemanBytes, SpacemanOid, (ulong)SpacemanBlock);
            WriteCheckpointMapEntry(Cpm, 0x78, ObjEphemeral | TypeBtree, TypeSpacemanFreeQueue, BlockSize, IpFreeQueueOid, (ulong)IpQueueBlock);
            WriteCheckpointMapEntry(Cpm, 0xA0, ObjEphemeral | TypeBtree, TypeSpacemanFreeQueue, BlockSize, MainFreeQueueOid, (ulong)MainQueueBlock);
            WriteObjectHeader(Cpm, 0, BlockSize, 1, ObjPhysical | TypeCheckpointMap, 0);
            Array.Copy(Cpm, 0, Img, BlockSize, BlockSize);

            // ------------------------------------------------------------ reaper
            var Reaper = new byte[BlockSize];
            ApfsUtil.WriteU64(Reaper, 0x20, 1);
            ApfsUtil.WriteU32(Reaper, 0x40, 1);
            ApfsUtil.WriteU32(Reaper, 0x6C, BlockSize - 0x70);
            WriteObjectHeader(Reaper, 0, BlockSize, ReaperOid, ObjEphemeral | TypeNxReaper, 0);
            Blit(Img, ReaperBlock, Reaper);

            // ---------------------------------------------------------- spaceman
            var Sm = new byte[SpacemanBytes];
            ApfsUtil.WriteU32(Sm, 0x20, BlockSize);
            ApfsUtil.WriteU32(Sm, 0x24, BlocksPerChunk);
            ApfsUtil.WriteU32(Sm, 0x28, (uint)ChunksPerCib);
            ApfsUtil.WriteU32(Sm, 0x2C, (uint)CibsPerCab);
            ApfsUtil.WriteU64(Sm, 0x30, (ulong)Blocks);
            ApfsUtil.WriteU64(Sm, 0x38, (ulong)Chunks);
            ApfsUtil.WriteU32(Sm, 0x40, (uint)Cibs);
            ApfsUtil.WriteU32(Sm, 0x44, (uint)Cabs);
            ApfsUtil.WriteU64(Sm, 0x48, (ulong)Blocks - UsedBlocks);
            ApfsUtil.WriteU32(Sm, 0x50, (uint)CibAddrBase);
            // Tier 2 device: empty except for its address offset.
            ApfsUtil.WriteU32(Sm, 0x80, (uint)(CibAddrBase + EntryCount * 8));

            ApfsUtil.WriteU32(Sm, 0x90, 0);
            ApfsUtil.WriteU32(Sm, 0x94, 16);
            ApfsUtil.WriteU64(Sm, 0x98, IpBlocks);
            ApfsUtil.WriteU32(Sm, 0xA0, (uint)IpBmSize);
            ApfsUtil.WriteU32(Sm, 0xA4, (uint)IpBmapBlocks);
            ApfsUtil.WriteU64(Sm, 0xA8, (ulong)IpBmapBase);
            ApfsUtil.WriteU64(Sm, 0xB0, (ulong)IpBase);

            ApfsUtil.WriteU64(Sm, 0xC8 + 8, IpFreeQueueOid);
            ApfsUtil.WriteU16(Sm, 0xC8 + 24, IpFreeQueueNodeLimit((ulong)Chunks));
            ApfsUtil.WriteU64(Sm, 0xF0 + 8, MainFreeQueueOid);
            ApfsUtil.WriteU16(Sm, 0xF0 + 24, MainFreeQueueNodeLimit((ulong)Blocks));

            ApfsUtil.WriteU32(Sm, 0x144, 0x150);
            ApfsUtil.WriteU32(Sm, 0x148, (uint)BmAddrOff);
            ApfsUtil.WriteU32(Sm, 0x14C, (uint)BmFreeNextOff);
            ApfsUtil.WriteU32(Sm, 0x150, 1);
            ApfsUtil.WriteU32(Sm, 0x154, 0);

            for (int I = 0; I < IpBmSize; I++)
                ApfsUtil.WriteU16(Sm, BmAddrOff + I * 2, (ushort)I);
            ApfsUtil.WriteU16(Sm, 0x140, (ushort)IpBmSize);
            ApfsUtil.WriteU16(Sm, 0x142, (ushort)(IpBmapBlocks - 1));

            for (int I = 0; I < IpBmSize; I++)
                ApfsUtil.WriteU64(Sm, 0x150 + I * 8, Xid);

            for (int I = 0; I < IpBmapBlocks; I++)
            {
                ushort Next = (I < IpBmSize) ? (ushort)0xFFFF
                    : ((I == IpBmapBlocks - 1) ? (ushort)0xFFFF : (ushort)(I + 1));
                ApfsUtil.WriteU16(Sm, BmFreeNextOff + I * 2, Next);
            }

            int FirstCib = IpBase + UsedChunksEnd;
            int FirstCab = FirstCib + Cibs;
            if (Cabs == 0)
                for (int I = 0; I < Cibs; I++)
                    ApfsUtil.WriteU64(Sm, CibAddrBase + I * 8, (ulong)(FirstCib + I));
            else
                for (int I = 0; I < Cabs; I++)
                    ApfsUtil.WriteU64(Sm, CibAddrBase + I * 8, (ulong)(FirstCab + I));

            WriteObjectHeader(Sm, 0, SpacemanBytes, SpacemanOid, ObjEphemeral | TypeSpaceman, 0);
            Array.Copy(Sm, 0, Img, SpacemanBlock * BlockSize, SpacemanBytes);

            // --------------------------------------------------------- free queues
            WriteEmptyBtree(Img, (ulong)IpQueueBlock, IpFreeQueueOid, ObjEphemeral | TypeBtree,
                TypeSpacemanFreeQueue, true, 576, 0x0C, 16, 8, 16, 8);
            WriteEmptyBtree(Img, (ulong)MainQueueBlock, MainFreeQueueOid, ObjEphemeral | TypeBtree,
                TypeSpacemanFreeQueue, true, 576, 0x0C, 16, 8, 16, 8);

            // --------------------------------------------------------------- omaps
            WriteOmap(Img, MainOmap, MainOmapRoot, 1, FirstVolumeOid, (ulong)FirstVolume);
            WriteOmap(Img, VolOmap, VolOmapRoot, 0, CatRootOid, (ulong)CatRoot);

            // --------------------------------------------------------------- volume
            WriteVolume(Img, FirstVolume, FirstVolumeOid, VolOmap, CatRootOid, ExtrefRoot, SnapRoot);

            // ------------------------------------------------------------- b-trees
            WriteCatalogRoot(Img, CatRoot, CatRootOid);
            WriteEmptyBtree(Img, (ulong)ExtrefRoot, (ulong)ExtrefRoot, ObjPhysical | TypeBtree,
                TypeBlockrefTree, false, 128, 0x50, 0, 0, 0, 0);
            WriteEmptyBtree(Img, (ulong)SnapRoot, (ulong)SnapRoot, ObjPhysical | TypeBtree,
                TypeSnapMetaTree, false, 128, 0x50, 0, 0, 0, 0);

            // ------------------------------------------------------------ bitmaps
            for (int I = 0; I < IpBmapBlocks; I++)
                Array.Clear(Img, (IpBmapBase + I) * BlockSize, BlockSize);

            var IpBitmap = new byte[IpBmSize * BlockSize];
            MarkBitmap(IpBitmap, (ulong)(IpBase - IpBase), (ulong)UsedChunksEnd);
            MarkBitmap(IpBitmap, (ulong)(FirstCib - IpBase), (ulong)Cibs);
            if (Cabs > 0)
                MarkBitmap(IpBitmap, (ulong)(FirstCab - IpBase), (ulong)Cabs);
            Array.Copy(IpBitmap, 0, Img, IpBmapBase * BlockSize, IpBitmap.Length);

            var MainBitmap = new byte[UsedChunksEnd * BlockSize];
            MarkBitmap(MainBitmap, 0, 1);
            MarkBitmap(MainBitmap, 1, (ulong)DescBlocks);
            MarkBitmap(MainBitmap, (ulong)(1 + DescBlocks), (ulong)DataBlocks);
            MarkBitmap(MainBitmap, (ulong)MainOmap, 2);
            MarkBitmap(MainBitmap, (ulong)FirstVolume, 6);
            MarkBitmap(MainBitmap, (ulong)IpBmapBase, (ulong)IpBmapBlocks);
            MarkBitmap(MainBitmap, (ulong)IpBase, IpBlocks);
            Array.Copy(MainBitmap, 0, Img, IpBase * BlockSize, MainBitmap.Length);

            // ------------------------------------------------------------- chunk CIB
            WriteChunkInfoBlocks(Img, FirstCib, Cibs, FirstCab, Cabs, Blocks, DescBlocks, DataBlocks,
                IpBmapBlocks, IpBase, IpBlocks, UsedChunksEnd, ChunksPerCib, CibsPerCab);

            return Img;
        }

        private static ulong CountUsedBlocks(int Blocks, int DescBlocks, int DataBlocks,
            int IpBmapBlocks, int IpBase, ulong IpBlocks, int UsedChunksEnd)
        {
            ulong Res = 0;
            for (int Chunk = 0; Chunk < UsedChunksEnd; Chunk++)
                Res += (ulong)CountUsedInChunk(Chunk, UsedChunksEnd, DescBlocks, DataBlocks,
                    IpBmapBlocks, IpBase, IpBlocks);
            return Res;
        }

        private static int CountUsedInChunk(int Chunk, int UsedChunksEnd, int DescBlocks,
            int DataBlocks, int IpBmapBlocks, int IpBase, ulong IpBlocks)
        {
            if (Chunk >= UsedChunksEnd)
                return 0;

            int FirstChunkIp = (int)Math.Min(IpBlocks, (ulong)(BlocksPerChunk - IpBase));
            if (Chunk == 0)
                return 1 + DescBlocks + DataBlocks + 2 + 6 + IpBmapBlocks + FirstChunkIp;

            if (Chunk != UsedChunksEnd - 1)
                return BlocksPerChunk;

            long Rest = (long)IpBlocks - FirstChunkIp;
            return (int)(Rest % BlocksPerChunk);
        }

        private static uint MaxVolumes(long Size)
        {
            uint Res = (uint)((Size + (512L * 1024 * 1024) - 1) / (512L * 1024 * 1024));
            if (Res < 1)
                Res = 1;
            if (Res > 100)
                Res = 100;
            return Res;
        }

        private void WriteChunkInfoBlocks(byte[] Img, int FirstCib, int Cibs, int FirstCab, int Cabs,
            int Blocks, int DescBlocks, int DataBlocks, int IpBmapBlocks, int IpBase, ulong IpBlocks,
            int UsedChunksEnd, int ChunksPerCib, int CibsPerCab)
        {
            int Chunks = (Blocks + BlocksPerChunk - 1) / BlocksPerChunk;
            int Chunk = 0;
            for (int CibIndex = 0; CibIndex < Cibs; CibIndex++)
            {
                var Cib = new byte[BlockSize];
                ApfsUtil.WriteU32(Cib, 0x20, (uint)CibIndex);
                int Count = 0;
                int Pos = 0x28;
                for (int I = 0; I < ChunksPerCib && Chunk < Chunks; I++, Chunk++)
                {
                    long Start = (long)Chunk * BlocksPerChunk;
                    long Remaining = Blocks - Start;
                    int BlockCount = (int)Math.Min(BlocksPerChunk, Remaining);
                    int Used = CountUsedInChunk(Chunk, UsedChunksEnd, DescBlocks, DataBlocks,
                        IpBmapBlocks, IpBase, IpBlocks);

                    ApfsUtil.WriteU64(Cib, Pos, Xid);
                    ApfsUtil.WriteU64(Cib, Pos + 8, (ulong)Start);
                    ApfsUtil.WriteU32(Cib, Pos + 16, (uint)BlockCount);
                    ApfsUtil.WriteU32(Cib, Pos + 20, (uint)(BlockCount - Used));
                    if (Chunk < UsedChunksEnd)
                        ApfsUtil.WriteU64(Cib, Pos + 24, (ulong)(IpBase + Chunk));
                    Pos += ChunkInfoSize;
                    Count++;
                }

                ApfsUtil.WriteU32(Cib, 0x24, (uint)Count);
                WriteObjectHeader(Cib, 0, BlockSize, (ulong)(FirstCib + CibIndex), ObjPhysical | TypeSpacemanCib, 0);
                Blit(Img, FirstCib + CibIndex, Cib);
            }

            if (Cabs > 0)
            {
                int Index = 0;
                for (int CabIndex = 0; CabIndex < Cabs; CabIndex++)
                {
                    var Cab = new byte[BlockSize];
                    ApfsUtil.WriteU32(Cab, 0x20, (uint)CabIndex);
                    int I;
                    for (I = 0; I < CibsPerCab && Index < Cibs; I++, Index++)
                        ApfsUtil.WriteU64(Cab, 0x28 + I * 8, (ulong)(FirstCib + Index));
                    ApfsUtil.WriteU32(Cab, 0x24, (uint)I);
                    WriteObjectHeader(Cab, 0, BlockSize, (ulong)(FirstCab + CabIndex), ObjPhysical | 0x06, 0);
                    Blit(Img, FirstCab + CabIndex, Cab);
                }
            }
        }

        // --------------------------------------------------------------- objects

        private static void WriteObjectHeader(byte[] Block, int Offset, int Size, ulong Oid, uint Type, uint Subtype)
        {
            ApfsUtil.WriteU64(Block, Offset + 8, Oid);
            ApfsUtil.WriteU64(Block, Offset + 16, Xid);
            ApfsUtil.WriteU32(Block, Offset + 24, Type);
            ApfsUtil.WriteU32(Block, Offset + 28, Subtype);
            ApfsUtil.WriteU64(Block, Offset + 0, ApfsUtil.Fletcher64(Block, Offset + 8, Size - 8));
        }

        private static void WriteCheckpointMapEntry(byte[] Block, int Offset, uint Type, uint Subtype,
            int Size, ulong Oid, ulong Paddr)
        {
            ApfsUtil.WriteU32(Block, Offset, Type);
            ApfsUtil.WriteU32(Block, Offset + 4, Subtype);
            ApfsUtil.WriteU32(Block, Offset + 8, (uint)Size);
            ApfsUtil.WriteU32(Block, Offset + 12, 0);
            ApfsUtil.WriteU64(Block, Offset + 16, 0);
            ApfsUtil.WriteU64(Block, Offset + 24, Oid);
            ApfsUtil.WriteU64(Block, Offset + 32, Paddr);
        }

        private static void Blit(byte[] Img, int Block, byte[] Data) =>
            Array.Copy(Data, 0, Img, Block * BlockSize, Data.Length);

        private static void WriteEmptyBtree(byte[] Img, ulong Bno, ulong Oid, uint Type, uint Subtype,
            bool Fixed, int TocLen, uint InfoFlags, int KeySize, int ValSize, int LongestKey, int LongestVal)
        {
            var Node = new byte[BlockSize];
            ApfsUtil.WriteU16(Node, 0x20, (ushort)(BtreeRoot | BtreeLeaf | (Fixed ? BtreeFixed : 0)));
            ApfsUtil.WriteU16(Node, 0x22, 0);
            ApfsUtil.WriteU32(Node, 0x24, 0);
            ApfsUtil.WriteU16(Node, 0x28, 0);
            ApfsUtil.WriteU16(Node, 0x2A, (ushort)TocLen);
            ApfsUtil.WriteU16(Node, 0x2C, 0);
            ApfsUtil.WriteU16(Node, 0x2E, (ushort)(BlockSize - BtreeNodeHeaderSize - TocLen - BtreeInfoSize));
            ApfsUtil.WriteU16(Node, 0x30, 0xFFFF);
            ApfsUtil.WriteU16(Node, 0x34, 0xFFFF);

            int Info = BlockSize - BtreeInfoSize;
            ApfsUtil.WriteU32(Node, Info, InfoFlags);
            ApfsUtil.WriteU32(Node, Info + 4, BlockSize);
            ApfsUtil.WriteU32(Node, Info + 8, (uint)KeySize);
            ApfsUtil.WriteU32(Node, Info + 12, (uint)ValSize);
            ApfsUtil.WriteU32(Node, Info + 16, (uint)LongestKey);
            ApfsUtil.WriteU32(Node, Info + 20, (uint)LongestVal);
            ApfsUtil.WriteU64(Node, Info + 24, 0);
            ApfsUtil.WriteU64(Node, Info + 32, 1);

            WriteObjectHeader(Node, 0, BlockSize, Oid, Type, Subtype);
            Blit(Img, checked((int)Bno), Node);
        }

        private static void WriteOmap(byte[] Img, int OmapBlock, int RootBlock, uint Flags,
            ulong KeyOid, ulong ValuePaddr)
        {
            var Omap = new byte[BlockSize];
            ApfsUtil.WriteU32(Omap, 0x20, Flags);
            ApfsUtil.WriteU32(Omap, 0x24, 0);
            ApfsUtil.WriteU32(Omap, 0x28, ObjPhysical | TypeBtree);
            ApfsUtil.WriteU32(Omap, 0x2C, ObjPhysical | TypeBtree);
            ApfsUtil.WriteU64(Omap, 0x30, (ulong)RootBlock);
            WriteObjectHeader(Omap, 0, BlockSize, (ulong)OmapBlock, ObjPhysical | TypeOmap, 0);
            Blit(Img, OmapBlock, Omap);

            var Node = new byte[BlockSize];
            ApfsUtil.WriteU16(Node, 0x20, (ushort)(BtreeRoot | BtreeLeaf | BtreeFixed));
            ApfsUtil.WriteU16(Node, 0x22, 0);
            ApfsUtil.WriteU32(Node, 0x24, 1);

            const int TocLen = 448;
            ApfsUtil.WriteU16(Node, 0x28, 0);
            ApfsUtil.WriteU16(Node, 0x2A, TocLen);

            int KeyPos = BtreeNodeHeaderSize + TocLen;
            int ValPos = BlockSize - BtreeInfoSize - 16;
            ApfsUtil.WriteU16(Node, BtreeNodeHeaderSize, 0);
            ApfsUtil.WriteU16(Node, BtreeNodeHeaderSize + 2, 16);

            const int FreeLen = BlockSize - BtreeNodeHeaderSize - TocLen - 16 - 16 - BtreeInfoSize;
            ApfsUtil.WriteU16(Node, 0x2C, 16);
            ApfsUtil.WriteU16(Node, 0x2E, FreeLen);
            ApfsUtil.WriteU16(Node, 0x30, 0xFFFF);
            ApfsUtil.WriteU16(Node, 0x34, 0xFFFF);

            ApfsUtil.WriteU64(Node, KeyPos, KeyOid);
            ApfsUtil.WriteU64(Node, KeyPos + 8, Xid);
            ApfsUtil.WriteU32(Node, ValPos, 0);
            ApfsUtil.WriteU32(Node, ValPos + 4, BlockSize);
            ApfsUtil.WriteU64(Node, ValPos + 8, ValuePaddr);

            int Info = BlockSize - BtreeInfoSize;
            ApfsUtil.WriteU32(Node, Info, 0x10);
            ApfsUtil.WriteU32(Node, Info + 4, BlockSize);
            ApfsUtil.WriteU32(Node, Info + 8, 16);
            ApfsUtil.WriteU32(Node, Info + 12, 16);
            ApfsUtil.WriteU32(Node, Info + 16, 16);
            ApfsUtil.WriteU32(Node, Info + 20, 16);
            ApfsUtil.WriteU64(Node, Info + 24, 1);
            ApfsUtil.WriteU64(Node, Info + 32, 1);

            WriteObjectHeader(Node, 0, BlockSize, (ulong)RootBlock, ObjPhysical | TypeBtree, TypeOmap);
            Blit(Img, RootBlock, Node);
        }

        private void WriteVolume(byte[] Img, int Block, ulong Oid, int OmapBlock, ulong RootTreeOid,
            int ExtrefBlock, int SnapBlock)
        {
            var Vol = new byte[BlockSize];
            Vol[0x20] = VolumeMagic[0]; Vol[0x21] = VolumeMagic[1];
            Vol[0x22] = VolumeMagic[2]; Vol[0x23] = VolumeMagic[3];
            ApfsUtil.WriteU32(Vol, 0x24, 0);
            ApfsUtil.WriteU64(Vol, 0x28, 0x2);       // APFS_FEATURE_HARDLINK_MAP_RECORDS
            ApfsUtil.WriteU64(Vol, 0x30, 0);
            ApfsUtil.WriteU64(Vol, 0x38, 0x1);       // APFS_INCOMPAT_CASE_INSENSITIVE
            ApfsUtil.WriteU64(Vol, 0x58, 5);

            // wrapped_meta_crypto_state
            ApfsUtil.WriteU16(Vol, 0x60, 5);
            ApfsUtil.WriteU16(Vol, 0x62, 0);
            ApfsUtil.WriteU32(Vol, 0x64, 0);
            ApfsUtil.WriteU32(Vol, 0x68, 6);
            ApfsUtil.WriteU32(Vol, 0x6C, 0);
            ApfsUtil.WriteU16(Vol, 0x70, 1);

            ApfsUtil.WriteU32(Vol, 0x74, TypeBtree);
            ApfsUtil.WriteU32(Vol, 0x78, ObjPhysical | TypeBtree);
            ApfsUtil.WriteU32(Vol, 0x7C, ObjPhysical | TypeBtree);
            ApfsUtil.WriteU64(Vol, 0x80, (ulong)OmapBlock);
            ApfsUtil.WriteU64(Vol, 0x88, RootTreeOid);
            ApfsUtil.WriteU64(Vol, 0x90, (ulong)ExtrefBlock);
            ApfsUtil.WriteU64(Vol, 0x98, (ulong)SnapBlock);
            ApfsUtil.WriteU64(Vol, 0xB0, 16);

            WriteUuid(Vol, 0xF0);
            ApfsUtil.WriteU64(Vol, 0x100, 0);
            ApfsUtil.WriteU64(Vol, 0x108, 1);        // APFS_FS_UNENCRYPTED

            byte[] Formatter = Encoding.ASCII.GetBytes("NyaImageTool APFS");
            Array.Copy(Formatter, 0, Vol, 0x110, Math.Min(Formatter.Length, 32));
            ApfsUtil.WriteU64(Vol, 0x130, NowNanos());
            ApfsUtil.WriteU64(Vol, 0x138, Xid);

            byte[] Name = Encoding.UTF8.GetBytes(Label);
            Array.Copy(Name, 0, Vol, 0x2C0, Math.Min(Name.Length, 255));
            ApfsUtil.WriteU32(Vol, 0x3C0, 3);

            WriteObjectHeader(Vol, 0, BlockSize, Oid, TypeFs, 0);
            Blit(Img, Block, Vol);
        }

        private void WriteCatalogRoot(byte[] Img, int Block, ulong Oid)
        {
            var Records = new List<KeyValuePair<byte[], byte[]>>
            {
                new KeyValuePair<byte[], byte[]>(
                    DentKey(1, "private-dir"), DentValue(PrivateIno)),
                new KeyValuePair<byte[], byte[]>(
                    DentKey(1, "root"), DentValue(RootIno)),
                new KeyValuePair<byte[], byte[]>(
                    InodeKey(RootIno), InodeValue(RootIno, "root")),
                new KeyValuePair<byte[], byte[]>(
                    InodeKey(PrivateIno), InodeValue(PrivateIno, "private-dir"))
            };

            var Node = new byte[BlockSize];
            ApfsUtil.WriteU16(Node, 0x20, (ushort)(BtreeRoot | BtreeLeaf));
            ApfsUtil.WriteU16(Node, 0x22, 0);
            ApfsUtil.WriteU32(Node, 0x24, (uint)Records.Count);

            const int TocLen = 128;
            ApfsUtil.WriteU16(Node, 0x28, 0);
            ApfsUtil.WriteU16(Node, 0x2A, TocLen);

            int KeyCursor = BtreeNodeHeaderSize + TocLen;
            int KeyArea = KeyCursor;
            int ValEnd = BlockSize - BtreeInfoSize;
            int ValAreaEnd = ValEnd;
            int TotalVal = 0;

            for (int I = 0; I < Records.Count; I++)
            {
                byte[] Key = Records[I].Key;
                byte[] Val = Records[I].Value;

                ApfsUtil.WriteU16(Node, BtreeNodeHeaderSize + I * 8, (ushort)(KeyCursor - KeyArea));
                ApfsUtil.WriteU16(Node, BtreeNodeHeaderSize + I * 8 + 2, (ushort)Key.Length);
                Array.Copy(Key, 0, Node, KeyCursor, Key.Length);
                KeyCursor += Key.Length;

                ValEnd -= Val.Length;
                TotalVal += Val.Length;
                ApfsUtil.WriteU16(Node, BtreeNodeHeaderSize + I * 8 + 4, (ushort)(ValAreaEnd - ValEnd));
                ApfsUtil.WriteU16(Node, BtreeNodeHeaderSize + I * 8 + 6, (ushort)Val.Length);
                Array.Copy(Val, 0, Node, ValEnd, Val.Length);
            }

            int KeyLen = KeyCursor - KeyArea;
            int FreeLen = BlockSize - BtreeNodeHeaderSize - TocLen - KeyLen - TotalVal - BtreeInfoSize;
            ApfsUtil.WriteU16(Node, 0x2C, (ushort)KeyLen);
            ApfsUtil.WriteU16(Node, 0x2E, (ushort)FreeLen);
            ApfsUtil.WriteU16(Node, 0x30, 0xFFFF);
            ApfsUtil.WriteU16(Node, 0x34, 0xFFFF);

            int Info = BlockSize - BtreeInfoSize;
            ApfsUtil.WriteU32(Node, Info, 0x40);
            ApfsUtil.WriteU32(Node, Info + 4, BlockSize);
            ApfsUtil.WriteU32(Node, Info + 8, 0);
            ApfsUtil.WriteU32(Node, Info + 12, 0);
            ApfsUtil.WriteU32(Node, Info + 16, 24);
            ApfsUtil.WriteU32(Node, Info + 20, 116);
            ApfsUtil.WriteU64(Node, Info + 24, 4);
            ApfsUtil.WriteU64(Node, Info + 32, 1);

            WriteObjectHeader(Node, 0, BlockSize, Oid, TypeBtree, TypeFsTree);
            Blit(Img, Block, Node);
        }

        private const ulong RootIno = 2;
        private const ulong PrivateIno = 3;

        private static byte[] InodeKey(ulong Ino)
        {
            var Key = new byte[8];
            ApfsUtil.WriteU64(Key, 0, Ino | (3UL << 60));
            return Key;
        }

        private static byte[] DentKey(ulong Parent, string Name)
        {
            byte[] Bytes = Encoding.UTF8.GetBytes(Name);
            int Len = Bytes.Length + 1;
            var Key = new byte[12 + Len];

            ApfsUtil.WriteU64(Key, 0, Parent | (9UL << 60));
            uint Hash = 0xFFFFFFFF;
            foreach (byte B in Bytes)
            {
                Hash = Crc32C(Hash, B);
                Hash = Crc32C(Hash, 0);
                Hash = Crc32C(Hash, 0);
                Hash = Crc32C(Hash, 0);
            }

            Hash = (Hash & 0x3FFFFF) << 10;
            ApfsUtil.WriteU32(Key, 8, Hash | (uint)Len);
            Array.Copy(Bytes, 0, Key, 12, Bytes.Length);
            return Key;
        }

        private static byte[] DentValue(ulong Child)
        {
            var Val = new byte[18];
            ApfsUtil.WriteU64(Val, 0, Child);
            ApfsUtil.WriteU64(Val, 8, NowNanos());
            ApfsUtil.WriteU16(Val, 16, 4);          // S_IFDIR >> 12
            return Val;
        }

        private static byte[] InodeValue(ulong Ino, string Name)
        {
            byte[] Bytes = Encoding.UTF8.GetBytes(Name);
            int NameLen = Bytes.Length + 1;
            int Padded = (NameLen + 7) & ~7;
            var Val = new byte[0x5C + 4 + 4 + Padded];

            ApfsUtil.WriteU64(Val, 0x00, 1);        // parent id (volume root parent)
            ApfsUtil.WriteU64(Val, 0x08, Ino);
            ulong Now = NowNanos();
            ApfsUtil.WriteU64(Val, 0x10, Now);
            ApfsUtil.WriteU64(Val, 0x18, Now);
            ApfsUtil.WriteU64(Val, 0x20, Now);
            ApfsUtil.WriteU64(Val, 0x28, Now);
            ApfsUtil.WriteU64(Val, 0x30, 0x8000);   // APFS_INODE_NO_RSRC_FORK
            ApfsUtil.WriteU32(Val, 0x48, 0);        // owner
            ApfsUtil.WriteU32(Val, 0x4C, 0);        // group
            ApfsUtil.WriteU16(Val, 0x50, (ushort)(0x4000 | 0x1ED));

            ApfsUtil.WriteU16(Val, 0x5C, 1);
            ApfsUtil.WriteU16(Val, 0x5E, (ushort)Padded);
            Val[0x60] = 4;                          // APFS_INO_EXT_TYPE_NAME
            Val[0x61] = 2;                          // APFS_XF_DO_NOT_COPY
            ApfsUtil.WriteU16(Val, 0x62, (ushort)NameLen);
            Array.Copy(Bytes, 0, Val, Val.Length - Padded, Bytes.Length);
            return Val;
        }

        private static uint Crc32C(uint Crc, byte Value)
        {
            Crc ^= Value;
            for (int I = 0; I < 8; I++)
                Crc = ((Crc & 1) != 0) ? (0x82F63B78u ^ (Crc >> 1)) : (Crc >> 1);
            return Crc;
        }

        private static ulong NowNanos()
        {
            long Ticks = DateTime.UtcNow.Ticks - 621355968000000000L;
            return (ulong)(Ticks * 100);
        }

        private static void WriteUuid(byte[] Raw, int Offset)
        {
            var Uuid = Guid.NewGuid().ToByteArray();
            Array.Copy(Uuid, 0, Raw, Offset, 16);
        }

        private static void MarkBitmap(byte[] Bitmap, ulong Paddr, ulong Length)
        {
            for (ulong I = Paddr; I < Paddr + Length; I++)
            {
                long Bit = (long)I;
                if ((Bit / 8) >= Bitmap.LongLength)
                    break;
                Bitmap[Bit / 8] |= (byte)(1 << (int)(Bit % 8));
            }
        }
    }
}
