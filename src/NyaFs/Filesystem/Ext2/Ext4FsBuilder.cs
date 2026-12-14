using System;
using System.Collections.Generic;
using System.Text;
using NyaIO.Data;
using NyaFs.Filesystem.Universal;

namespace NyaFs.Filesystem.Ext2
{
    /// <summary>
    /// Modern ext4 filesystem builder: the ext3 layout (journal) plus the features that current
    /// mke2fs creates by default:
    ///
    ///   * 256-byte inodes with i_extra_isize / i_crtime (RO_COMPAT_EXTRA_ISIZE);
    ///   * extents (INCOMPAT_EXTENTS) - the extent tree lives in i_block, index blocks when
    ///     more than four extents are needed;
    ///   * 64-bit (INCOMPAT_64BIT): 64-byte group descriptors with the high halves of the block
    ///     numbers/counters and s_blocks_count_hi;
    ///   * metadata_csum (RO_COMPAT_METADATA_CSUM): crc32c checksums in the superblock, group
    ///     descriptors, inodes, block/inode bitmaps, extent blocks, directory blocks and
    ///     external xattr blocks. The seed is stored in s_checksum_seed (INCOMPAT_CSUM_SEED);
    ///   * INCOMPAT_FILETYPE: directory entries store the real inode type;
    ///   * INCOMPAT_FLEX_BG (16 groups per flex group) with the block bitmaps, inode bitmaps and
    ///     inode tables of each flex group packed into its first group;
    ///   * RO_COMPAT_SPARSE_SUPER: backup superblocks/GDTs only in groups 0, 1 and powers of
    ///     3, 5, 7;
    ///   * COMPAT_RESIZE_INODE: the reserved GDT blocks plus the unlinked resize inode 7 that
    ///     maps them (double indirect), exactly as mke2fs lays it out;
    ///   * COMPAT_ORPHAN_FILE: the unlinked, zeroed orphan file inode (32+ blocks) with the
    ///     per-block magic/checksum tail;
    ///   * COMPAT_EXT_ATTR, COMPAT_DIR_INDEX, RO_COMPAT_LARGE_FILE, RO_COMPAT_HUGE_FILE,
    ///     RO_COMPAT_DIR_NLINK and EXT2_FLAGS_SIGNED_HASH (signed r5 directory hashes).
    ///
    /// Directories are written as a real htree (dir_index): a `dx_root` index block plus leaf
    /// blocks, with `dx_node` blocks for larger directories (up to two levels, like e2fsprogs).
    /// Entries are hashed with s_def_hash_version = 1 (half_md4, signed) and s_hash_seed, the
    /// index blocks/leaves are sorted by hash and every index block carries the metadata_csum
    /// `dx_tail`. Directories that fit one block stay plain linear directories.
    ///
    /// ext2/ext3 output is untouched (they inherit the original 128-byte/32-byte layout).
    /// </summary>
    public class Ext4FsBuilder : Ext3FsBuilder
    {
        const uint INCOMPAT_FILETYPE = 0x0002;
        const uint INCOMPAT_EXTENTS = 0x0040;
        const uint INCOMPAT_64BIT = 0x0080;
        const uint INCOMPAT_FLEX_BG = 0x0200;
        const uint INCOMPAT_CSUM_SEED = 0x2000;
        const uint INCOMPAT_INLINE_DATA = 0x8000;

        const uint COMPAT_EXT_ATTR = 0x0008;
        const uint COMPAT_RESIZE_INODE = 0x0010;
        const uint COMPAT_DIR_INDEX = 0x0020;
        const uint COMPAT_ORPHAN_FILE = 0x1000;

        const uint RO_COMPAT_SPARSE_SUPER = 0x0001;
        const uint RO_COMPAT_LARGE_FILE = 0x0002;
        const uint RO_COMPAT_HUGE_FILE = 0x0008;
        const uint RO_COMPAT_DIR_NLINK = 0x0020;
        const uint RO_COMPAT_EXTRA_ISIZE = 0x0040;
        const uint RO_COMPAT_METADATA_CSUM = 0x0400;

        const uint EXT2_FLAGS_SIGNED_HASH = 0x0001;

        const uint EXT4_EXTENTS_FL = 0x80000;
        const uint EXT4_INDEX_FL = 0x1000;
        const uint EXT4_INLINE_DATA_FL = 0x10000000;

        const uint EXT4_INODE_SIZE = 256;
        const uint EXT4_GROUP_DESC_SIZE = 64;
        const uint EXT4_MIN_EXTRA_ISIZE = 0x20;

        /// <summary>mke2fs default: s_log_groups_per_flex = 4, i.e. 16 groups per flex group.</summary>
        const int LOG_GROUPS_PER_FLEX = 4;

        /// <summary>Unlinked reserved inode that maps the reserved GDT blocks (mke2fs/MKE2FS_RESIZE_INO).</summary>
        const uint RESIZE_INODE = 7;

        /// <summary>Unlinked inode holding the orphan file (first free inode after lost+found).</summary>
        const uint ORPHAN_FILE_INODE = 12;

        /// <summary>ext4_orphan_block_tail.ob_magic.</summary>
        const uint ORPHAN_BLOCK_MAGIC = 0x0B10CA04;

        /// <summary>mke2fs: filesystems below 512 MiB use inode_ratio 4096, larger ones 16384.</summary>
        const ulong SMALL_FS_LIMIT = 512UL << 20;

        const ushort EXTENT_MAGIC = 0xF30A;
        const int EXTENT_HEADER_SIZE = 12;
        const int EXTENT_ENTRY_SIZE = 12;
        const int ROOT_MAX_ENTRIES = 4;      // i_block holds a 12-byte header + 4 * 12-byte entries
        const int MAX_INITIALIZED_LEN = 32768;

        const int DIRENT_TAIL_SIZE = 12;     // ext4_dir_entry_tail

        const int XATTR_IBODY_HEADER = 4;    // struct ext4_xattr_ibody_header
        const int XATTR_INDEX_SYSTEM = 7;    // EXT4_XATTR_INDEX_SYSTEM
        const uint XATTR_MAGIC = 0xEA020000; // EXT4_XATTR_MAGIC

        /// <summary>s_reserved_gdt_blocks chosen by the layout (0 if the feature is off).</summary>
        internal uint ReservedGdtBlocks { get; private set; }

        /// <summary>Groups that carry a backup superblock/GDT (sparse_super order, group 0 excluded).</summary>
        private readonly List<uint> BackupGroups = new List<uint>();

        /// <summary>Blocks reserved by the layout (superblock/GDT/reserved GDT/metadata).</summary>
        private bool[] BlockUsed;

        /// <summary>
        /// Store small files and directories inside the inode (INCOMPAT_INLINE_DATA).
        /// When false the feature bit is absent and the output is byte-identical to the
        /// classic ext4 layout.
        /// </summary>
        public bool InlineData { get; }

        public Ext4FsBuilder(uint DiskBlockSize) : this(DiskBlockSize, new MemoryStore(DiskBlockSize), false)
        {
        }

        public Ext4FsBuilder(uint DiskBlockSize, bool InlineData) : this(DiskBlockSize, new MemoryStore(DiskBlockSize), InlineData)
        {
        }

        public Ext4FsBuilder(uint DiskBlockSize, IRandomAccessStore Store) : this(DiskBlockSize, Store, false)
        {
        }

        public Ext4FsBuilder(uint DiskBlockSize, IRandomAccessStore Store, bool InlineData) : base(DiskBlockSize, Store)
        {
            // Features that affect the on-disk layout are supplied through the virtual hooks so
            // that the block groups are laid out with the ext4 geometry from the first block.
            Superblock.MinExtraIsize = EXT4_MIN_EXTRA_ISIZE;
            Superblock.WantExtraIsize = EXT4_MIN_EXTRA_ISIZE;
            Superblock.Flags |= EXT2_FLAGS_SIGNED_HASH;

            // e2fsck requires s_r_blocks_count <= s_blocks_count / 2; the shared ext2 default
            // (1638) only exceeds that for volumes below 3.2 MiB, which mke2fs does not create.
            if (Superblock.RootBlocksCount > Superblock.BlocksCount / 2)
                Superblock.RootBlocksCount = Superblock.BlocksCount / 2;

            // INCOMPAT_INLINE_DATA does not change the geometry, so it can be applied after the
            // groups have been laid out (the backup superblocks are copied from the primary one
            // at the end of the build).
            this.InlineData = InlineData;
            if (InlineData)
                Superblock.FeatureIncompatible |= INCOMPAT_INLINE_DATA;

            // The two unlinked metadata inodes mke2fs always creates with these features. They are
            // pure data files (no directory entries), so they can be built after the layout.
            BuildResizeINode();
            BuildOrphanFile();
        }

        // ---- modern ext4 geometry/features ----

        protected override uint InitialINodeSize => EXT4_INODE_SIZE;
        protected override uint InitialGroupDescSize => EXT4_GROUP_DESC_SIZE;

        protected override uint InitialFeatureCompatible =>
            COMPAT_EXT_ATTR | COMPAT_RESIZE_INODE | COMPAT_DIR_INDEX | COMPAT_ORPHAN_FILE;

        protected override uint InitialFeatureIncompatible =>
            INCOMPAT_FILETYPE | INCOMPAT_EXTENTS | INCOMPAT_64BIT | INCOMPAT_CSUM_SEED | INCOMPAT_FLEX_BG;

        protected override uint InitialFeatureReadonly =>
            RO_COMPAT_SPARSE_SUPER | RO_COMPAT_LARGE_FILE | RO_COMPAT_HUGE_FILE | RO_COMPAT_DIR_NLINK |
            RO_COMPAT_EXTRA_ISIZE | RO_COMPAT_METADATA_CSUM;

        protected override bool InitialMetadataChecksum => true;

        protected override uint InitialState => 1; // cleanly unmounted (mke2fs default)

        /// <summary>mke2fs writes s_def_hash_version = 1 (half_md4) with dir_index.</summary>
        protected override uint InitialHashVersion => 1;

        protected override bool UseDirectoryFileTypes => true;

        protected override uint DirectoryTailReserve => DIRENT_TAIL_SIZE;

        /// <summary>
        /// s_inodes_per_group computed like mke2fs: blocks*blocksize/inode_ratio inodes spread over
        /// the groups, inflated to fill whole inode table blocks, rounded down to a multiple of 8
        /// and capped to one inode bitmap. 8 MiB..2 GiB therefore gets 2048 inodes/group for the
        /// "small" profile (inode_ratio 4096) and 512 for the "big" one (inode_ratio 16384).
        /// </summary>
        protected override uint ComputeInodesPerGroup()
        {
            ulong BlockSize = Superblock.BlockSize;
            ulong Bpg = Superblock.BlocksPerGroup;
            ulong BlocksCount = ComputeBlocksCount();
            ulong First = 1;

            ulong Groups = (BlocksCount > First)
                ? (BlocksCount - First + Bpg - 1) / Bpg
                : 1;
            if (Groups == 0)
                Groups = 1;

            ulong Ratio = ((ulong)Length < SMALL_FS_LIMIT) ? 4096UL : 16384UL;
            ulong INodes = (ulong)Length / Ratio;

            ulong Ipg = (INodes + Groups - 1) / Groups;
            if (Ipg < 16)
                Ipg = 16;

            // Inflate to whole inode table blocks, then round down to a multiple of 8.
            ulong ItableBlocks = (Ipg * EXT4_INODE_SIZE + BlockSize - 1) / BlockSize;
            Ipg = ItableBlocks * BlockSize / EXT4_INODE_SIZE;
            Ipg &= ~7UL;

            ulong Max = BlockSize * 8; // one inode bitmap
            if (Ipg > Max)
                Ipg = Max;

            return (uint)Ipg;
        }

        /// <summary>
        /// Block groups are rounded up so a partial last group is described (mke2fs behaviour).
        /// </summary>
        protected override uint ComputeGroupCount()
        {
            ulong Bpg = Superblock.BlocksPerGroup;
            ulong First = Superblock.FirstDataBlock;
            ulong BlocksCount = ComputeBlocksCount();

            if (BlocksCount <= First)
                return 1;

            return Convert.ToUInt32((BlocksCount - First + Bpg - 1) / Bpg);
        }

        /// <summary>mke2fs writes the real block count (block 0 included), not the last index.</summary>
        protected override ulong ComputeBlocksCount() => (ulong)Length / Superblock.BlockSize;

        /// <summary>ext4 stores the block count, so the last allocatable block is BlocksCount - 1.</summary>
        protected override uint LastAllocatableBlock =>
            (Superblock.BlocksCount > 0) ? Superblock.BlocksCount - 1 : 0;

        /// <summary>
        /// sparse_super: group 0 (primary), group 1 and the powers of 3, 5 and 7 get a copy of the
        /// superblock and the group descriptor table; every other group does not.
        /// </summary>
        protected override bool HasBackupSuperblock(uint Group)
        {
            if (Group <= 1)
                return true;
            if ((Group & 1) == 0)
                return false;

            return IsPowerOf(Group, 3) || IsPowerOf(Group, 5) || IsPowerOf(Group, 7);
        }

        private static bool IsPowerOf(uint Value, uint Base)
        {
            while (Value % Base == 0)
                Value /= Base;

            return Value == 1;
        }

        // ---- flex_bg / sparse_super / resize_inode layout ----

        /// <summary>
        /// mke2fs calc_reserved_gdt_blocks(): enough GDT blocks to grow the filesystem 1024x,
        /// capped at one block pointer array (blocksize/4 = 256 for 1k blocks).
        /// </summary>
        private uint ComputeReservedGdtBlocks(uint Groups)
        {
            ulong Bpg = Superblock.BlocksPerGroup;
            ulong BlockSize = Superblock.BlockSize;
            ulong Gdpb = BlockSize / GroupDescSize;               // descriptors per GDT block
            ulong DescBlocks = GdtBlocksCount;

            ulong MaxBlocks = 0xFFFFFFFF;
            ulong Blocks = (ulong)Length / BlockSize;
            if (Blocks < MaxBlocks / 1024)
                MaxBlocks = Blocks * 1024;

            ulong RsvGroups = (MaxBlocks - Superblock.FirstDataBlock + Bpg - 1) / Bpg;
            ulong RsvGdb = (RsvGroups + Gdpb - 1) / Gdpb;
            if (RsvGdb <= DescBlocks)
                return 0;
            RsvGdb -= DescBlocks;

            ulong Cap = BlockSize / 4; // EXT2_ADDR_PER_BLOCK
            if (RsvGdb > Cap)
                RsvGdb = Cap;

            return Convert.ToUInt32(RsvGdb);
        }

        /// <summary>
        /// ext4 layout: sparse superblocks, the resize inode's reserved GDT columns and, for every
        /// flex group (16 groups), the block bitmaps, inode bitmaps and inode tables of all of its
        /// groups packed into the first group (mke2fs' flex_bg allocation).
        /// </summary>
        protected override void LayoutBlockGroups()
        {
            uint Groups = MaxBlockGroupCount;

            Superblock.LogGroupsPerFlex = LOG_GROUPS_PER_FLEX;

            BackupGroups.Clear();
            for (uint g = 1; g < Groups; g++)
            {
                if (HasBackupSuperblock(g))
                    BackupGroups.Add(g);
            }

            ReservedGdtBlocks = ComputeReservedGdtBlocks(Groups);
            Superblock.ReservedGdtBlocks = ReservedGdtBlocks;

            // mke2fs clears resize_inode when it cannot reserve a GDT block (only possible for
            // volumes far below the supported range); without the feature inode 7 must not exist.
            if (ReservedGdtBlocks == 0)
                Superblock.FeatureCompatible &= ~COMPAT_RESIZE_INODE;

            BlockUsed = new bool[(ulong)Superblock.BlocksCount + 1];

            // Superblock, GDT and the reserved GDT column of every group that has a backup.
            for (uint g = 0; g < Groups; g++)
            {
                var BG = GetBlockGroup(g);
                BG.UsedDirsCountLo = 0;
                BG.FreeINodesCountLo = Superblock.InodesPerGroup;

                if (!HasBackupSuperblock(g))
                    continue;

                ulong Start = GetGroupStartBlock(g);
                ulong Count = 1 + GdtBlocksCount + ReservedGdtBlocks;
                for (ulong k = 0; k < Count; k++)
                    ReserveLayoutBlock(Start + k);
            }

            uint FlexSize = 1u << LOG_GROUPS_PER_FLEX;
            uint ItableBlocks = Convert.ToUInt32(INodeTableBlocks);

            for (uint Flex = 0; Flex < Groups; Flex += FlexSize)
            {
                uint FirstGroup = Flex;
                uint LastGroup = Math.Min(Groups - 1, Flex + FlexSize - 1);
                ulong Cursor = GetGroupStartBlock(FirstGroup);

                // mke2fs' table_offset: the distance between the first block bitmap and the first
                // inode bitmap (and between the first inode bitmap and the first inode table) of a
                // flex group. For the last flex group it is the number of groups in it, except
                // for the single-group case where mke2fs keeps a full flex stride (16).
                ulong TableOffset = FlexSize;
                if (LastGroup == Groups - 1)
                {
                    uint Offset = LastGroup & (FlexSize - 1);
                    TableOffset = (Offset == 0) ? FlexSize : (ulong)Offset + 1;
                }

                for (uint g = FirstGroup; g <= LastGroup; g++)
                    GetBlockGroup(g).BlockBitmapLo = Convert.ToUInt32(AllocateLayoutRun(1, ref Cursor));

                Cursor = GetBlockGroup(FirstGroup).BlockBitmapLo + TableOffset;

                for (uint g = FirstGroup; g <= LastGroup; g++)
                    GetBlockGroup(g).INodeBitmapLo = Convert.ToUInt32(AllocateLayoutRun(1, ref Cursor));

                Cursor = GetBlockGroup(FirstGroup).INodeBitmapLo + TableOffset;

                for (uint g = FirstGroup; g <= LastGroup; g++)
                    GetBlockGroup(g).INodeTableLo = Convert.ToUInt32(AllocateLayoutRun(ItableBlocks, ref Cursor));
            }
        }

        private void ReserveLayoutBlock(ulong Block)
        {
            if (Block > Superblock.BlocksCount)
                return;

            BlockUsed[Block] = true;
            ReserveBlockInMap(Convert.ToUInt32(Block));
        }

        /// <summary>
        /// First free run of <paramref name="Count"/> blocks at or after <paramref name="Cursor"/>,
        /// skipping metadata (backup superblocks/GDTs/reserved GDT columns) that the flex group
        /// metadata may run into, exactly like ext2fs_get_free_blocks2().
        /// </summary>
        private ulong AllocateLayoutRun(uint Count, ref ulong Cursor)
        {
            ulong First = Superblock.FirstDataBlock;
            ulong Last = Superblock.BlocksCount;
            ulong b = Math.Max(Cursor, First);

            while (true)
            {
                if (b + Count - 1 > Last)
                    throw new InvalidOperationException("EXT4: no room left for the block group metadata");

                ulong Skip = 0;
                for (ulong k = 0; k < Count; k++)
                {
                    if (BlockUsed[b + k])
                    {
                        Skip = k + 1;
                        break;
                    }
                }

                if (Skip != 0)
                {
                    b += Skip;
                    continue;
                }

                for (ulong k = 0; k < Count; k++)
                    ReserveLayoutBlock(b + k);

                Cursor = b + Count;
                return b;
            }
        }

        /// <summary>
        /// Write the block bitmaps from the layout (blocks used by the superblock/GDT/reserved GDT
        /// columns and by the flex group metadata are marked busy) and publish the free counters.
        /// </summary>
        protected override void InitBlockBitmapTables()
        {
            ulong TotalFree = 0;

            for (uint g = 0; g < MaxBlockGroupCount; g++)
            {
                var BG = GetBlockGroup(g);
                long Offset = (long)BG.BlockBitmapLo * Superblock.BlockSize;
                ulong Start = GetGroupStartBlock(g);
                uint Count = GetGroupBlockCount(g);

                // Padding (blocks outside this group / outside the filesystem) stays busy.
                for (uint Idx = 0; Idx < Superblock.BlockSize; Idx++)
                    WriteByte(Offset + Idx, 0xFF);

                uint Free = 0;
                for (uint i = 0; i < Count; i++)
                {
                    if (BlockUsed[Start + i])
                        continue;

                    Free++;

                    var ByteOffset = Offset + i / 8;
                    var BitOffset = Convert.ToInt32(i % 8);
                    var RawBitmapValue = ReadByte(ByteOffset);
                    WriteByte(ByteOffset, Convert.ToByte(RawBitmapValue & ~(1 << BitOffset) & 0xFF));
                }

                BG.FreeBlocksCountLo = Free;
                TotalFree += Free;
            }

            Superblock.FreeBlocksCount = Convert.ToUInt32(TotalFree);
        }

        // ---- resize_inode (COMPAT_RESIZE_INODE) ----

        /// <summary>
        /// Build inode 7 exactly like mke2fs/res_gdt.c: the double indirect block holds one pointer
        /// per reserved GDT block (at index desc_blocks + i mod addr_per_block) and each of those
        /// reserved GDT blocks lists the corresponding block of every group with a backup
        /// superblock (pblk + j * blocks_per_group). i_size is the largest file size addressable
        /// through a double indirect block; i_blocks counts the dindir, the primary reserved GDT
        /// blocks and the backup copies in 512-byte sectors (huge_file is never set on it).
        /// </summary>
        private void BuildResizeINode()
        {
            if (ReservedGdtBlocks == 0)
                return;

            ulong BlockSize = Superblock.BlockSize;
            ulong Apb = BlockSize / 4;                                        // address pointers per block
            ulong First = Superblock.FirstDataBlock;
            ulong PrimaryStart = First + 1 + GdtBlocksCount;

            var Node = GetINode(RESIZE_INODE);
            Node.Mode = (uint)Types.ExtINodeType.REG | 0x180;                 // 0600
            Node.UID = 0;
            Node.GID = 0;
            Node.LinksCount = 1;
            Node.DTime = 0;
            Node.BlocksCount = 0;
            Node.BlocksLo = 0;
            Node.Flags = 0;                                                   // classic block map, no extents
            Node.Block = new uint[15];

            uint Now = Universal.Helper.FsHelper.ConvertToUnixTimestamp(DateTime.Now);
            Node.ATime = Now;
            Node.MTime = Now;
            Node.CTime = Now;
            if (INodeSize >= 0xA0)
            {
                Node.WriteUInt16(0x80, EXT4_MIN_EXTRA_ISIZE);
                Node.WriteUInt32(0x90, Now);                                  // i_crtime
            }

            MarkINodeAsUsed(RESIZE_INODE);

            ulong UsedBlocks = 1;                                             // the double indirect block
            uint Dindir = GetNewBlock();
            var DindirData = new byte[BlockSize];

            for (ulong i = 0; i < ReservedGdtBlocks; i++)
            {
                ulong Primary = PrimaryStart + i;
                int Index = Convert.ToInt32((GdtBlocksCount + i) % Apb);
                PutU32(DindirData, Index * 4, Convert.ToUInt32(Primary));
                UsedBlocks++;

                var Ind = new byte[BlockSize];
                for (int k = 0; k < BackupGroups.Count; k++)
                {
                    ulong Backup = Primary + (ulong)BackupGroups[k] * Superblock.BlocksPerGroup;
                    PutU32(Ind, k * 4, Convert.ToUInt32(Backup));
                    UsedBlocks++;
                }

                WriteArray(Convert.ToInt64(Primary * BlockSize), Ind, Ind.Length);
            }

            WriteArray((long)Dindir * Superblock.BlockSize, DindirData, DindirData.Length);

            Node.UpdateBlockByIndex(13, Dindir);                              // i_block[EXT2_DIND_BLOCK]

            ulong Size = (Apb * Apb + Apb + 12) * BlockSize;
            Node.SizeLo = Convert.ToUInt32(Size & 0xFFFFFFFF);
            Node.SizeHi = Convert.ToUInt32(Size >> 32);
            Node.BlocksLo = Convert.ToUInt32(UsedBlocks * (BlockSize / 512));
        }

        // ---- orphan_file (COMPAT_ORPHAN_FILE) ----

        /// <summary>
        /// mke2fs ext2fs_default_orphan_file_blocks(): 32 blocks below 128K blocks, blocks/4096
        /// below 2M blocks and 512 above.
        /// </summary>
        private uint ComputeOrphanFileBlocks()
        {
            ulong Blocks = (ulong)Length / Superblock.BlockSize;

            if (Blocks < 128UL * 1024)
                return 32;

            if (Blocks < 2UL * 1024 * 1024)
                return Convert.ToUInt32(Blocks / 4096);

            return 512;
        }

        /// <summary>
        /// Build the unlinked orphan file (inode 12, mode 0600, nlink 1): a zeroed regular file of
        /// s_blocksize-sized blocks, each carrying the ext4_orphan_block_tail magic and its crc32c
        /// checksum. Not linked into any directory; s_orphan_file_inum points at it.
        /// </summary>
        private void BuildOrphanFile()
        {
            uint BlocksCount = ComputeOrphanFileBlocks();
            if (BlocksCount == 0)
                return;

            ulong BlockSize = Superblock.BlockSize;

            var Node = GetINode(ORPHAN_FILE_INODE);
            Node.UID = 0;
            Node.GID = 0;
            Node.LinksCount = 1;
            Node.Mode = (uint)Types.ExtINodeType.REG | 0x180;   // 0600
            Node.DTime = 0;
            Node.Block = new uint[15];
            Node.BlocksCount = 0;

            uint Now = Universal.Helper.FsHelper.ConvertToUnixTimestamp(DateTime.Now);
            Node.ATime = Now;
            Node.MTime = Now;
            Node.CTime = Now;
            if (INodeSize >= 0xA0)
            {
                Node.WriteUInt16(0x80, EXT4_MIN_EXTRA_ISIZE);
                Node.WriteUInt32(0x90, Now);                    // i_crtime
            }

            MarkINodeAsUsed(ORPHAN_FILE_INODE);

            var Blocks = new List<uint>();
            for (uint i = 0; i < BlocksCount; i++)
            {
                var Block = GetNewBlock();
                var Data = new byte[BlockSize];

                PutU32(Data, (int)BlockSize - 8, ORPHAN_BLOCK_MAGIC);
                if (HasMetadataChecksum)
                {
                    var Crc = ExtChecksum.UpdateLe32(ChecksumSeed, ORPHAN_FILE_INODE);
                    Crc = ExtChecksum.UpdateLe32(Crc, Node.Generation);
                    Crc = ExtChecksum.UpdateLe64(Crc, Block);
                    Crc = ExtChecksum.Update(Crc, Data, 0, Convert.ToInt32(BlockSize) - 8);
                    PutU32(Data, (int)BlockSize - 4, Crc);
                }

                WriteArray((long)Block * Superblock.BlockSize, Data, Data.Length);
                Blocks.Add(Block);
            }

            ulong Size = (ulong)BlocksCount * BlockSize;
            Node.SizeLo = Convert.ToUInt32(Size & 0xFFFFFFFF);
            Node.SizeHi = Convert.ToUInt32(Size >> 32);

            StoreBlocks(Node, Blocks);

            Superblock.OrphanFileINode = ORPHAN_FILE_INODE;
        }

        // ---- extent tree ----

        internal override void StoreBlocks(Types.ExtINode Node, List<uint> Blocks)
        {
            if (Blocks.Count == 0)
                return;

            var Exts = BuildExtents(Blocks);
            Node.Flags |= EXT4_EXTENTS_FL;

            uint ExtraBlocks = 0;
            WriteExtentTree(Node, Exts, ref ExtraBlocks);

            Node.BlocksLo = Convert.ToUInt32((Blocks.Count + ExtraBlocks) * (Superblock.BlockSize / 512));
        }

        struct Extent
        {
            public uint Logical;
            public ushort Len;
            public ulong Phys;
        }

        /// <summary>
        /// Merge runs of physically consecutive blocks into extents.
        /// </summary>
        private static List<Extent> BuildExtents(List<uint> Blocks)
        {
            var Res = new List<Extent>();

            int i = 0;
            while (i < Blocks.Count)
            {
                int Len = 1;
                while ((i + Len < Blocks.Count) && (Blocks[i + Len] == Blocks[i + Len - 1] + 1) && (Len < MAX_INITIALIZED_LEN))
                    Len++;

                Res.Add(new Extent { Logical = Convert.ToUInt32(i), Len = Convert.ToUInt16(Len), Phys = Blocks[i] });
                i += Len;
            }

            return Res;
        }

        private void WriteExtentTree(Types.ExtINode Node, List<Extent> Exts, ref uint ExtraBlocks)
        {
            int Cap = (int)((Superblock.BlockSize - EXTENT_HEADER_SIZE) / EXTENT_ENTRY_SIZE);

            int Depth = 0;
            long Capacity = ROOT_MAX_ENTRIES;
            while (Capacity < Exts.Count)
            {
                Depth++;
                Capacity = ROOT_MAX_ENTRIES * PowLong(Cap, Depth);
            }

            var Root = new byte[60];
            WriteExtentNode(Node, Exts, Depth, Root, 0, ROOT_MAX_ENTRIES, ref ExtraBlocks);
            Node.SetINodeBlockArea(Root);
        }

        private void WriteExtentNode(Types.ExtINode Node, List<Extent> Exts, int Depth, byte[] Buffer, int Offset, int MaxEntries, ref uint ExtraBlocks)
        {
            int Cap = (int)((Superblock.BlockSize - EXTENT_HEADER_SIZE) / EXTENT_ENTRY_SIZE);

            // For a leaf the header entry count is the number of extents; for an index it is
            // the number of child blocks (which may be far fewer than the extent count).
            int ChildCount = 0;
            int Entries = Exts.Count;
            if (Depth > 0)
            {
                long PerChild = PowLong(Cap, Depth);
                ChildCount = Convert.ToInt32((Exts.Count + PerChild - 1) / PerChild);
                Entries = ChildCount;
            }

            PutU16(Buffer, Offset + 0, EXTENT_MAGIC);
            PutU16(Buffer, Offset + 2, Convert.ToUInt16(Entries));    // entries
            PutU16(Buffer, Offset + 4, Convert.ToUInt16(MaxEntries)); // max
            PutU16(Buffer, Offset + 6, Convert.ToUInt16(Depth));      // depth
            PutU32(Buffer, Offset + 8, 0);                            // generation

            int Base = Offset + EXTENT_HEADER_SIZE;

            if (Depth == 0)
            {
                for (int i = 0; i < Exts.Count; i++)
                {
                    int E = Base + i * EXTENT_ENTRY_SIZE;
                    PutU32(Buffer, E + 0, Exts[i].Logical);
                    PutU16(Buffer, E + 4, Exts[i].Len);
                    PutU16(Buffer, E + 6, Convert.ToUInt16(Exts[i].Phys >> 32));
                    PutU32(Buffer, E + 8, Convert.ToUInt32(Exts[i].Phys & 0xFFFFFFFF));
                }
            }
            else
            {
                long PerChild = PowLong(Cap, Depth);

                for (int c = 0; c < ChildCount; c++)
                {
                    int Start = Convert.ToInt32(c * PerChild);
                    int Count = Convert.ToInt32(Math.Min(PerChild, Exts.Count - Start));
                    var ChildExts = Exts.GetRange(Start, Count);

                    var ChildBlock = GetNewBlock();
                    ExtraBlocks++;

                    var ChildBuf = new byte[Superblock.BlockSize];
                    WriteExtentNode(Node, ChildExts, Depth - 1, ChildBuf, 0, Cap, ref ExtraBlocks);
                    WriteArray(ChildBlock * Superblock.BlockSize, ChildBuf, ChildBuf.Length);

                    int E = Base + c * EXTENT_ENTRY_SIZE;
                    PutU32(Buffer, E + 0, ChildExts[0].Logical); // ei_block
                    PutU32(Buffer, E + 4, ChildBlock);           // ei_leaf_lo
                    PutU16(Buffer, E + 8, 0);                    // ei_leaf_hi
                    PutU16(Buffer, E + 10, 0);                   // ei_unused
                }
            }

            // The in-inode root has no tail; every full extent block ends with a 4-byte crc32c
            // at 12 + eh_max * 12 (ext4_extent_tail).
            if ((Buffer.Length == Superblock.BlockSize) && HasMetadataChecksum)
                PutU32(Buffer, EXTENT_HEADER_SIZE + MaxEntries * EXTENT_ENTRY_SIZE,
                    ExtentBlockChecksum(Node, Buffer, EXTENT_HEADER_SIZE + MaxEntries * EXTENT_ENTRY_SIZE));
        }

        private uint ExtentBlockChecksum(Types.ExtINode Node, byte[] Block, int Length)
        {
            var Crc = ExtChecksum.UpdateLe32(ChecksumSeed, Node.Index);
            Crc = ExtChecksum.UpdateLe32(Crc, Node.Generation);
            return ExtChecksum.Update(Crc, Block, 0, Length);
        }

        private static long PowLong(int Base, int Exp)
        {
            long Res = 1;
            for (int i = 0; i < Exp; i++)
                Res *= Base;
            return Res;
        }

        // ---- metadata_csum ----

        /// <summary>
        /// Append the ext4_dir_entry_tail (12 bytes) with a crc32c over the directory block.
        /// The checksum covers inode number + generation + the first blocksize-12 bytes.
        /// </summary>
        private protected override void FinalizeDirectoryContent(Types.ExtINode Node, byte[] Content)
        {
            if (!HasMetadataChecksum)
                return;

            int BlockSize = Convert.ToInt32(Superblock.BlockSize);
            int Tail = BlockSize - DIRENT_TAIL_SIZE;

            for (int Offset = 0; Offset + BlockSize <= Content.Length; Offset += BlockSize)
            {
                Array.Clear(Content, Offset + Tail, DIRENT_TAIL_SIZE);

                var Crc = ExtChecksum.UpdateLe32(ChecksumSeed, Node.Index);
                Crc = ExtChecksum.UpdateLe32(Crc, Node.Generation);
                Crc = ExtChecksum.Update(Crc, Content, Offset, Tail);

                PutU16(Content, Offset + Tail + 4, DIRENT_TAIL_SIZE); // det_rec_len
                Content[Offset + Tail + 7] = 0xDE;                     // det_reserved_ft
                PutU32(Content, Offset + Tail + 8, Crc);             // det_checksum
            }
        }

        /// <summary>
        /// External xattr block checksum: crc32c(seed, block number as u64) over the whole
        /// block with h_checksum zeroed.
        /// </summary>
        protected override void FinalizeXattrBlock(uint Block, byte[] Data)
        {
            if (!HasMetadataChecksum)
                return;

            var Crc = ExtChecksum.UpdateLe64(ChecksumSeed, Block);
            Crc = ExtChecksum.Update(Crc, Data);
            PutU32(Data, 16, Crc); // h_checksum
        }

        protected override void FinalizeFilesystem()
        {
            if (!HasMetadataChecksum)
                return;

            FinalizeINodeChecksums();
            FinalizeBitmapChecksums();
            FinalizeGroupDescriptors();
            UpdateSuperblockChecksum(Superblock);
        }

        private protected override void OnSuperblockCopied(Types.ExtSuperBlock Superblock)
        {
            if (HasMetadataChecksum)
                UpdateSuperblockChecksum(Superblock);
        }

        /// <summary>
        /// s_checksum = crc32c(~0, superblock[0..0x3FC]); the per-filesystem seed is not used.
        /// </summary>
        private void UpdateSuperblockChecksum(Types.ExtSuperBlock Superblock)
        {
            var Raw = Superblock.ReadArray(0, 0x3FC);
            Superblock.Checksum = ExtChecksum.Superblock(Raw, 0x3FC);
        }

        /// <summary>
        /// Inode checksum: crc32c(seed, inode number, generation, inode bytes). Low 16 bits live
        /// in i_checksum_lo, the high 16 bits in i_checksum_hi when i_extra_isize >= 4.
        /// </summary>
        private void FinalizeINodeChecksums()
        {
            uint PerGroup = Superblock.InodesPerGroup;
            int BitmapBytes = Convert.ToInt32((PerGroup + 7) / 8);

            for (uint Group = 0; Group < MaxBlockGroupCount; Group++)
            {
                var BG = GetBlockGroup(Group);
                var Map = ReadArray((long)GetINodeBitmapBlock(Group) * Superblock.BlockSize, BitmapBytes);

                for (uint i = 0; i < PerGroup; i++)
                {
                    if ((Map[i / 8] & (1 << Convert.ToInt32(i % 8))) == 0)
                        continue;

                    WriteINodeChecksum(Group * PerGroup + i + 1);
                }
            }
        }

        private void WriteINodeChecksum(uint Id)
        {
            long Offset = GetINodeOffset(Id);
            int Size = Convert.ToInt32(INodeSize);

            var Raw = ReadArray(Offset, Size);
            var Generation = ReadU32(Raw, 0x64);
            int ExtraIsize = Convert.ToInt32(ReadU16(Raw, 0x80));

            PutU32(Raw, 0x7C, 0);
            PutU32(Raw, 0x82, 0);

            var Crc = ExtChecksum.UpdateLe32(ChecksumSeed, Id);
            Crc = ExtChecksum.UpdateLe32(Crc, Generation);
            Crc = ExtChecksum.Update(Crc, Raw);

            PutU16(Raw, 0x7C, Convert.ToInt32(Crc & 0xFFFF));
            if (ExtraIsize >= 4)
                PutU16(Raw, 0x82, Convert.ToInt32(Crc >> 16));

            WriteArray(Offset, Raw, Raw.Length);
        }

        /// <summary>
        /// Bitmap checksums: crc32c(seed, bitmap[0..blocks_per_group/8]) and
        /// crc32c(seed, bitmap[0..inodes_per_group/8]); with 64-byte descriptors the 32-bit
        /// result is split into bg_*_csum_lo/hi.
        /// </summary>
        private void FinalizeBitmapChecksums()
        {
            int BlockBitmapBytes = Convert.ToInt32(Superblock.BlocksPerGroup / 8);
            int INodeBitmapBytes = Convert.ToInt32((Superblock.InodesPerGroup + 7) / 8);

            for (uint Group = 0; Group < MaxBlockGroupCount; Group++)
            {
                var BG = GetBlockGroup(Group);

                var BlockMap = ReadArray((long)GetBlockBitmapBlock(Group) * Superblock.BlockSize, BlockBitmapBytes);
                var BlockCrc = ExtChecksum.Update(ChecksumSeed, BlockMap);
                BG.BlockBitmapChecksumLo = BlockCrc & 0xFFFF;
                BG.BlockBitmapChecksumHi = (GroupDescSize >= 64) ? (BlockCrc >> 16) : 0;

                var INodeMap = ReadArray((long)GetINodeBitmapBlock(Group) * Superblock.BlockSize, INodeBitmapBytes);
                var INodeCrc = ExtChecksum.Update(ChecksumSeed, INodeMap);
                BG.INodeBitmapChecksumLo = INodeCrc & 0xFFFF;
                BG.INodeBitmapChecksumHi = (GroupDescSize >= 64) ? (INodeCrc >> 16) : 0;
            }
        }

        /// <summary>
        /// Group descriptor checksum: crc32c(seed, group number, descriptor with bg_checksum
        /// zeroed) &amp; 0xFFFF.
        /// </summary>
        private void FinalizeGroupDescriptors()
        {
            for (uint Group = 0; Group < MaxBlockGroupCount; Group++)
            {
                var BG = GetBlockGroup(Group);
                var Raw = ReadArray(GdtOffset + Group * GroupDescSize, Convert.ToInt32(GroupDescSize));

                Raw[0x1E] = 0;
                Raw[0x1F] = 0;

                var Crc = ExtChecksum.UpdateLe32(ChecksumSeed, Group);
                Crc = ExtChecksum.Update(Crc, Raw);

                BG.Checksum = Crc & 0xFFFF;
            }
        }

        // ---- inline data (INCOMPAT_INLINE_DATA) ----

        /// <summary>
        /// Bytes available for the `system.data` inode-body xattr value (the inline data tail).
        /// Mirrors ext4 get_max_inline_xattr_value_size(): the inode body space left after
        /// i_extra_isize, minus the xattr header, the system.data entry itself (16-byte header +
        /// the 4-byte name, 4-byte aligned) and the 4-byte gap ext4 keeps before the value.
        /// With 256-byte inodes and i_extra_isize = 0x20 this is 68, i.e. 128 bytes of payload.
        /// </summary>
        internal int InlineValueCapacity
        {
            get
            {
                if (INodeSize <= 0xA4)
                    return 0;

                int First = 0x80 + Convert.ToInt32(EXT4_MIN_EXTRA_ISIZE) + XATTR_IBODY_HEADER;
                int Space = Convert.ToInt32(INodeSize) - First;
                int Entry = 16 + ((4 + 3) & ~3);          // struct ext4_xattr_entry + "data"
                int Free = Space - Entry - 3 - 4;         // EXT4_XATTR_ROUND and the 4-byte gap
                int Value = (Free + 3) & ~3;              // EXT4_XATTR_SIZE rounds up

                return (Value > 0) ? Value : 0;
            }
        }

        /// <summary>Largest payload that still fits into one inode.</summary>
        internal int InlineCapacity => INLINE_DATA_SIZE + InlineValueCapacity;

        /// <summary>
        /// Store a regular file payload. Small files go into the inode itself (i_block plus the
        /// system.data xattr value); larger ones use the regular extent layout.
        /// </summary>
        internal override void SetNodeBlockContent(Types.ExtINode Node, byte[] Content)
        {
            if (InlineData && (Node.NodeType == Types.ExtINodeType.REG) && TryStoreInlineContent(Node, Content))
                return;

            base.SetNodeBlockContent(Node, Content);
        }

        /// <summary>
        /// Write the payload into the inode: the first 60 bytes live in i_block, the rest in the
        /// value of the `system.data` inode-body xattr (index 7). No data blocks are allocated,
        /// i_blocks stays 0 (an external xattr block would still be counted) and the extent flag
        /// must be clear.
        /// </summary>
        private bool TryStoreInlineContent(Types.ExtINode Node, byte[] Content)
        {
            int Capacity = InlineValueCapacity;
            if ((Capacity == 0) || (Content.Length > INLINE_DATA_SIZE + Capacity))
                return false;

            var Head = new byte[INLINE_DATA_SIZE];
            Array.Copy(Content, 0, Head, 0, Math.Min(Content.Length, INLINE_DATA_SIZE));

            int TailSize = Math.Max(0, Content.Length - INLINE_DATA_SIZE);
            var Tail = new byte[TailSize];
            if (TailSize > 0)
                Array.Copy(Content, INLINE_DATA_SIZE, Tail, 0, TailSize);

            Node.SizeLo = Convert.ToUInt32(Content.Length);
            Node.SizeHi = 0;
            Node.BlocksLo = 0;
            Node.Flags &= ~EXT4_EXTENTS_FL;
            Node.Flags |= EXT4_INLINE_DATA_FL;
            Node.SetINodeBlockArea(Head);

            SetInlineXattr(Node, Tail);
            return true;
        }

        /// <summary>
        /// Write the `system.data` inode-body xattr that carries the inline data tail. An empty
        /// tail still gets an entry with e_value_size = 0, exactly like the kernel creates it.
        /// </summary>
        private void SetInlineXattr(Types.ExtINode Node, byte[] Value)
        {
            int Header = 0x80 + Convert.ToInt32(EXT4_MIN_EXTRA_ISIZE);
            int First = Header + XATTR_IBODY_HEADER;
            int End = Convert.ToInt32(INodeSize);

            int ValueOffset = 0;
            if (Value.Length > 0)
            {
                // xattr values grow down from the end of the inode, 4-byte aligned.
                int Position = (End - Value.Length) & ~3;
                if (Position < First + 20 + 4)
                    throw new InvalidOperationException("EXT: inline data does not fit into the inode");

                ValueOffset = Position - First;
                Node.WriteArray(Position, Value, Value.Length);
            }

            // struct ext4_xattr_ibody_header + struct ext4_xattr_entry + "data"
            var Raw = new byte[XATTR_IBODY_HEADER + 16 + 4];
            PutU32(Raw, 0, XATTR_MAGIC);
            Raw[4] = 4;                                  // e_name_len
            Raw[5] = XATTR_INDEX_SYSTEM;                 // e_name_index
            PutU16(Raw, 6, ValueOffset);                 // e_value_offs
            PutU32(Raw, 8, 0);                           // e_value_inum
            PutU32(Raw, 12, Convert.ToUInt32(Value.Length)); // e_value_size
            PutU32(Raw, 16, 0);                          // e_hash (ibody entries are not hashed)
            Raw[20] = (byte)'d';
            Raw[21] = (byte)'a';
            Raw[22] = (byte)'t';
            Raw[23] = (byte)'a';

            Node.WriteArray(Header, Raw, Raw.Length);
            Node.WriteUInt32(First + 20, 0);             // terminator of the entry list
        }

        /// <summary>
        /// Store a directory. Small directories keep their entries inline: i_block starts with
        /// the `..` inode number, the dirents follow at offset 4 and, once the 56 bytes of
        /// i_block are used up, continue in the system.data value.
        /// </summary>
        private protected override void StoreDirectoryContent(BuilderDirectory D)
        {
            if (InlineData && (D.Path != "/") && TryStoreInlineDirectory(D))
                return;

            if (TryStoreIndexedDirectory(D))
                return;

            base.StoreDirectoryContent(D);
        }

        // ---- dir_index htree ----

        /// <summary>Dirents of a dx root block start after "." (12) + ".." (12) + dx_root_info (8).</summary>
        const int DX_ROOT_HEADER = 32;

        /// <summary>Dirents of a dx node start right after the 8-byte fake dirent.</summary>
        const int DX_NODE_HEADER = 8;

        /// <summary>ext4_dx_tail: dt_reserved + dt_checksum (8 bytes at the end of an index block).</summary>
        const int DX_TAIL_SIZE = 8;

        /// <summary>One dirent of a directory plus the hash the htree sorts it by.</summary>
        private struct HashedEntry
        {
            public uint Hash;
            public byte[] Name;
            public Types.ExtDirectoryEntry Entry;
        }

        /// <summary>One dx_entry: the hash of the first name in the referenced child, plus its logical block.</summary>
        private sealed class DxEntry
        {
            public uint Hash;
            public uint Block;
        }

        /// <summary>
        /// Number of directory blocks a plain linear directory would need. A directory that fits
        /// into a single block stays linear (no EXT4_INDEX_FL), exactly like ext4.
        /// </summary>
        private static int CountDirectoryBlocks(List<Types.ExtDirectoryEntry> Entries, int Capacity)
        {
            int Blocks = 1;
            int Used = 0;

            foreach (var E in Entries)
            {
                int Length = Convert.ToInt32(E.getLength());
                if (Used + Length > Capacity)
                {
                    Blocks++;
                    Used = 0;
                }

                Used += Length;
            }

            return Blocks;
        }

        /// <summary>
        /// Build a hashed directory: dx_root, optional dx_node level, leaves. Returns false when
        /// the directory fits into one block (the caller then writes it linearly).
        /// </summary>
        private bool TryStoreIndexedDirectory(BuilderDirectory D)
        {
            int BlockSize = Convert.ToInt32(Superblock.BlockSize);
            int Capacity = BlockSize - DIRENT_TAIL_SIZE;

            // "." and ".." live in the dx root; the leaves hold the real names.
            var Payload = new List<Types.ExtDirectoryEntry>(D.Entries.Count);
            uint Parent = D.Node.Index;

            foreach (var E in D.Entries)
            {
                if (E.Name == ".")
                    continue;

                if (E.Name == "..")
                {
                    Parent = E.INode;
                    continue;
                }

                Payload.Add(E);
            }

            if (CountDirectoryBlocks(D.Entries, Capacity) <= 1)
                return false;

            var Sorted = HashDirectoryEntries(Payload);
            var Leaves = PackDirectoryLeaves(Sorted, Capacity);

            int CsumSize = HasMetadataChecksum ? DX_TAIL_SIZE : 0;
            int RootLimit = (BlockSize - DX_ROOT_HEADER - CsumSize) / 8;
            int NodeLimit = (BlockSize - DX_NODE_HEADER - CsumSize) / 8;

            int Levels;
            int Nodes = 0;

            if (Leaves.Count <= RootLimit)
                Levels = 0;
            else if (Leaves.Count <= RootLimit * NodeLimit)
            {
                Levels = 1;
                Nodes = (Leaves.Count + NodeLimit - 1) / NodeLimit;
            }
            else
                throw new InvalidOperationException(
                    "EXT4: the directory needs a 3-level htree, which requires the large_dir feature");

            int LeafStart = 1 + Nodes;
            var Blocks = new List<byte[]>(1 + Nodes + Leaves.Count);

            // The index root is always logical block 0; its first entry carries the implicit
            // hash 0 (the countlimit overlays that hash field), the rest hold the first hash of
            // the child they point at.
            var RootIndex = new List<DxEntry>();

            if (Levels == 0)
            {
                for (int l = 0; l < Leaves.Count; l++)
                    RootIndex.Add(new DxEntry
                    {
                        Hash = (l == 0) ? 0 : Leaves[l][0].Hash,
                        Block = Convert.ToUInt32(LeafStart + l)
                    });
            }
            else
            {
                for (int n = 0; n < Nodes; n++)
                {
                    int First = n * NodeLimit;
                    RootIndex.Add(new DxEntry
                    {
                        Hash = (n == 0) ? 0 : Leaves[First][0].Hash,
                        Block = Convert.ToUInt32(1 + n)
                    });
                }
            }

            Blocks.Add(BuildDxRoot(D.Node, Parent, Levels, RootIndex, BlockSize, RootLimit));

            if (Levels == 1)
            {
                for (int n = 0; n < Nodes; n++)
                {
                    int First = n * NodeLimit;
                    int Count = Math.Min(NodeLimit, Leaves.Count - First);
                    var NodeIndex = new List<DxEntry>(Count);

                    for (int k = 0; k < Count; k++)
                    {
                        int Leaf = First + k;
                        NodeIndex.Add(new DxEntry
                        {
                            Hash = (k == 0) ? 0 : Leaves[Leaf][0].Hash,
                            Block = Convert.ToUInt32(LeafStart + Leaf)
                        });
                    }

                    Blocks.Add(BuildDxNode(D.Node, NodeIndex, BlockSize, NodeLimit));
                }
            }

            foreach (var Leaf in Leaves)
                Blocks.Add(BuildLeafBlock(D.Node, Leaf, BlockSize, Capacity));

            var Phys = new List<uint>(Blocks.Count);
            foreach (var Block in Blocks)
            {
                var P = GetNewBlock();
                WriteArray((long)P * Superblock.BlockSize, Block, Block.Length);
                Phys.Add(P);
            }

            ulong Size = (ulong)Blocks.Count * Superblock.BlockSize;
            D.Node.SizeLo = Convert.ToUInt32(Size & 0xFFFFFFFF);
            D.Node.SizeHi = Convert.ToUInt32(Size >> 32);
            D.Node.Flags |= EXT4_INDEX_FL;

            StoreBlocks(D.Node, Phys);
            return true;
        }

        /// <summary>
        /// Hash every dirent name with s_def_hash_version / s_hash_seed and sort by (hash, name).
        /// Equal hashes stay together so the index keys never cut a hash run.
        /// </summary>
        private List<HashedEntry> HashDirectoryEntries(List<Types.ExtDirectoryEntry> Entries)
        {
            var Seed = Superblock.HashSeed;
            uint Version = Superblock.DefHashVersion;
            bool Unsigned = (Superblock.Flags & 0x2) != 0; // EXT2_FLAGS_UNSIGNED_HASH

            var Res = new List<HashedEntry>(Entries.Count);

            foreach (var E in Entries)
            {
                var Packet = E.getPacket();
                int NameLength = Math.Min(Convert.ToInt32(E.NameLength), Math.Max(0, Packet.Length - 8));
                var Name = new byte[NameLength];
                Array.Copy(Packet, 8, Name, 0, NameLength);

                Res.Add(new HashedEntry
                {
                    Hash = ExtDirectoryHash.Hash(Name, Seed, Version, Unsigned),
                    Name = Name,
                    Entry = E
                });
            }

            Res.Sort((A, B) =>
            {
                int C = A.Hash.CompareTo(B.Hash);
                if (C != 0)
                    return C;

                int Length = Math.Min(A.Name.Length, B.Name.Length);
                for (int i = 0; i < Length; i++)
                {
                    if (A.Name[i] != B.Name[i])
                        return A.Name[i].CompareTo(B.Name[i]);
                }

                return A.Name.Length.CompareTo(B.Name.Length);
            });

            return Res;
        }

        /// <summary>
        /// Pack the sorted dirents into leaf blocks. A leaf never splits a run of equal hashes
        /// unless that run alone is larger than one block.
        /// </summary>
        private static List<List<HashedEntry>> PackDirectoryLeaves(List<HashedEntry> Sorted, int Capacity)
        {
            var Res = new List<List<HashedEntry>>();
            var Cur = new List<HashedEntry>();
            int Used = 0;
            int i = 0;

            while (i < Sorted.Count)
            {
                int End = i;
                int Group = 0;
                while ((End < Sorted.Count) && (Sorted[End].Hash == Sorted[i].Hash))
                {
                    Group += Convert.ToInt32(Sorted[End].Entry.getLength());
                    End++;
                }

                if (Used + Group <= Capacity)
                {
                    for (int k = i; k < End; k++)
                        Cur.Add(Sorted[k]);

                    Used += Group;
                    i = End;
                    continue;
                }

                if (Cur.Count > 0)
                {
                    Res.Add(Cur);
                    Cur = new List<HashedEntry>();
                    Used = 0;
                    continue;
                }

                int Split = i;
                while ((Split < End) &&
                       (Used + Convert.ToInt32(Sorted[Split].Entry.getLength()) <= Capacity))
                {
                    Cur.Add(Sorted[Split]);
                    Used += Convert.ToInt32(Sorted[Split].Entry.getLength());
                    Split++;
                }

                if (Split == i)
                    throw new InvalidOperationException("EXT4: a directory entry does not fit into one block");

                Res.Add(Cur);
                Cur = new List<HashedEntry>();
                Used = 0;
                i = Split;
            }

            if (Cur.Count > 0)
                Res.Add(Cur);

            return Res;
        }

        /// <summary>
        /// The dx_root block: "." (rec_len 12), ".." (rec_len blocksize-12), dx_root_info and the
        /// dx entries. The metadata_csum dx_tail closes the block.
        /// </summary>
        private byte[] BuildDxRoot(Types.ExtINode Node, uint Parent, int Levels, List<DxEntry> Entries,
            int BlockSize, int Limit)
        {
            var Buf = new byte[BlockSize];

            PutU32(Buf, 0, Node.Index);
            PutU16(Buf, 4, 12);
            Buf[6] = 1;
            Buf[7] = 2; // EXT2_FT_DIR
            Buf[8] = (byte)'.';

            PutU32(Buf, 12, Parent);
            PutU16(Buf, 16, BlockSize - 12);
            Buf[18] = 2;
            Buf[19] = 2;
            Buf[20] = (byte)'.';
            Buf[21] = (byte)'.';

            // struct dx_root_info
            PutU32(Buf, 24, 0);                        // reserved_zero
            Buf[28] = (byte)Superblock.DefHashVersion; // hash_version
            Buf[29] = 8;                               // info_length = sizeof(dx_root_info)
            Buf[30] = (byte)Levels;                    // indirect_levels
            Buf[31] = 0;                               // unused_flags

            WriteDxEntries(Buf, DX_ROOT_HEADER, Limit, Entries);
            FinalizeDxBlock(Node, Buf, DX_ROOT_HEADER, Entries.Count);
            return Buf;
        }

        /// <summary>
        /// A second-level index block: an 8-byte fake dirent (inode 0, rec_len = blocksize), the
        /// dx entries and the dx_tail.
        /// </summary>
        private byte[] BuildDxNode(Types.ExtINode Node, List<DxEntry> Entries, int BlockSize, int Limit)
        {
            var Buf = new byte[BlockSize];

            PutU32(Buf, 0, 0);
            PutU16(Buf, 4, BlockSize);
            Buf[6] = 0;
            Buf[7] = 0;

            WriteDxEntries(Buf, DX_NODE_HEADER, Limit, Entries);
            FinalizeDxBlock(Node, Buf, DX_NODE_HEADER, Entries.Count);
            return Buf;
        }

        /// <summary>
        /// dx_entry array: entry 0's hash field holds limit/count (struct dx_countlimit), so the
        /// first child block lives in entry 0's block field.
        /// </summary>
        private static void WriteDxEntries(byte[] Buf, int Offset, int Limit, List<DxEntry> Entries)
        {
            if ((Entries.Count == 0) || (Entries.Count > Limit))
                throw new InvalidOperationException("EXT4: invalid htree index entry count");

            PutU16(Buf, Offset + 0, Limit);
            PutU16(Buf, Offset + 2, Entries.Count);
            PutU32(Buf, Offset + 4, Entries[0].Block);

            for (int i = 1; i < Entries.Count; i++)
            {
                PutU32(Buf, Offset + i * 8 + 0, Entries[i].Hash);
                PutU32(Buf, Offset + i * 8 + 4, Entries[i].Block);
            }
        }

        /// <summary>
        /// Write the dx_tail (8 bytes at the end of the index block) and its crc32c:
        /// crc32c(seed, inode, generation, dirent[0..count_offset+count*8), dt_reserved, 0^4).
        /// The tail starts right after the last addressable dx_entry slot, so the bytes before it
        /// belong to the entries and must not be touched. dt_reserved mirrors what a converted
        /// leaf's dirent tail leaves there in kernel-created images (rec_len 12 / 0xDE); only
        /// dt_checksum is meaningful.
        /// </summary>
        private void FinalizeDxBlock(Types.ExtINode Node, byte[] Buf, int CountOffset, int Count)
        {
            int BlockSize = Buf.Length;
            int Tail = BlockSize - DX_TAIL_SIZE;

            PutU32(Buf, Tail, 0xDE00000C);

            if (!HasMetadataChecksum)
                return;

            var Crc = ExtChecksum.UpdateLe32(ChecksumSeed, Node.Index);
            Crc = ExtChecksum.UpdateLe32(Crc, Node.Generation);
            Crc = ExtChecksum.Update(Crc, Buf, 0, CountOffset + Count * 8);
            Crc = ExtChecksum.Update(Crc, Buf, Tail, 4);         // dt_reserved
            Crc = ExtChecksum.UpdateLe32(Crc, 0);                // dt_checksum

            PutU32(Buf, BlockSize - 4, Crc);
        }

        /// <summary>
        /// A leaf block: the packed dirents plus the ext4_dir_entry_tail (metadata_csum).
        /// </summary>
        private byte[] BuildLeafBlock(Types.ExtINode Node, List<HashedEntry> Entries, int BlockSize, int Capacity)
        {
            var Buf = new byte[BlockSize];
            int Offset = 0;
            int Previous = 0;

            foreach (var E in Entries)
            {
                var Packet = E.Entry.getPacket();
                Array.Copy(Packet, 0, Buf, Offset, Packet.Length);

                Previous = Offset;
                Offset += Packet.Length;
            }

            if (Entries.Count == 0)
            {
                PutU32(Buf, 0, 0);
                PutU16(Buf, 4, Capacity);
            }
            else
            {
                var Last = new Types.ExtDirectoryEntry(Buf, Previous);
                Last.RecordLength += Convert.ToUInt32(Capacity - Offset);
            }

            FinalizeDirectoryContent(Node, Buf);
            return Buf;
        }

        private bool TryStoreInlineDirectory(BuilderDirectory D)
        {
            int CapacityA = INLINE_DATA_SIZE - INLINE_DOTDOT_SIZE;   // bytes after the `..` inode number
            int CapacityB = InlineValueCapacity;    // bytes in the system.data value
            if (CapacityB <= 0)
                return false;

            uint Parent = 0;
            var Entries = new List<Types.ExtDirectoryEntry>();
            foreach (var E in D.Entries)
            {
                if (E.Name == "..")
                    Parent = E.INode;
                else if (E.Name != ".")
                    Entries.Add(E);
            }

            // ext4 keeps two independent areas: a dirent never crosses the 60-byte boundary.
            // Every entry first tries i_block and then the xattr value, exactly like
            // ext4_try_add_inline_entry() does for each new name.
            var AreaA = new List<Types.ExtDirectoryEntry>();
            var AreaB = new List<Types.ExtDirectoryEntry>();
            int UsedA = 0;
            int UsedB = 0;

            foreach (var E in Entries)
            {
                int Length = Convert.ToInt32(E.getLength());

                if (UsedA + Length <= CapacityA)
                {
                    AreaA.Add(E);
                    UsedA += Length;
                    continue;
                }

                if (UsedB + Length > CapacityB)
                    return false; // does not fit: fall back to a regular block directory

                AreaB.Add(E);
                UsedB += Length;
            }

            var Head = new byte[INLINE_DATA_SIZE];
            PutU32(Head, 0, Parent);
            WriteInlineDirArea(Head, INLINE_DOTDOT_SIZE, CapacityA, AreaA);

            var Value = new byte[(AreaB.Count > 0) ? CapacityB : 0];
            if (AreaB.Count > 0)
                WriteInlineDirArea(Value, 0, CapacityB, AreaB);

            D.Node.SizeLo = Convert.ToUInt32(INLINE_DATA_SIZE + Value.Length);
            D.Node.SizeHi = 0;
            D.Node.BlocksLo = 0;
            D.Node.Flags &= ~EXT4_EXTENTS_FL;
            D.Node.Flags |= EXT4_INLINE_DATA_FL;
            D.Node.SetINodeBlockArea(Head);

            SetInlineXattr(D.Node, Value);
            return true;
        }

        /// <summary>
        /// Pack the dirents of one inline area; the last record covers the rest of the area
        /// (an empty area becomes a single free dirent with inode 0).
        /// </summary>
        private static void WriteInlineDirArea(byte[] Buffer, int Start, int Capacity, List<Types.ExtDirectoryEntry> Entries)
        {
            int Offset = Start;
            int Last = Start;

            foreach (var E in Entries)
            {
                var Packet = E.getPacket();
                Array.Copy(Packet, 0, Buffer, Offset, Packet.Length);

                Last = Offset;
                Offset += Packet.Length;
            }

            if (Entries.Count == 0)
            {
                PutU32(Buffer, Start, 0);
                PutU16(Buffer, Start + 4, Capacity);
            }
            else
                PutU16(Buffer, Last + 4, Start + Capacity - Last);
        }

        // ---- little-endian helpers for raw buffers ----

        private static ushort ReadU16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static uint ReadU32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static void PutU16(byte[] Data, int Offset, int Value)
        {
            Data[Offset + 0] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        private static void PutU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset + 0] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }
    }
}
