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
    ///   * INCOMPAT_FILETYPE: directory entries store the real inode type.
    ///
    /// ext2/ext3 output is untouched (they inherit the original 128-byte/32-byte layout).
    /// </summary>
    public class Ext4FsBuilder : Ext3FsBuilder
    {
        const uint INCOMPAT_FILETYPE = 0x0002;
        const uint INCOMPAT_EXTENTS = 0x0040;
        const uint INCOMPAT_64BIT = 0x0080;
        const uint INCOMPAT_CSUM_SEED = 0x2000;

        const uint RO_COMPAT_EXTRA_ISIZE = 0x0040;
        const uint RO_COMPAT_METADATA_CSUM = 0x0400;

        const uint EXT4_EXTENTS_FL = 0x80000;

        const uint EXT4_INODE_SIZE = 256;
        const uint EXT4_GROUP_DESC_SIZE = 64;
        const uint EXT4_MIN_EXTRA_ISIZE = 0x20;

        const ushort EXTENT_MAGIC = 0xF30A;
        const int EXTENT_HEADER_SIZE = 12;
        const int EXTENT_ENTRY_SIZE = 12;
        const int ROOT_MAX_ENTRIES = 4;      // i_block holds a 12-byte header + 4 * 12-byte entries
        const int MAX_INITIALIZED_LEN = 32768;

        const int DIRENT_TAIL_SIZE = 12;     // ext4_dir_entry_tail

        public Ext4FsBuilder(uint DiskBlockSize) : this(DiskBlockSize, new MemoryStore(DiskBlockSize))
        {
        }

        public Ext4FsBuilder(uint DiskBlockSize, IRandomAccessStore Store) : base(DiskBlockSize, Store)
        {
            // Features that affect the on-disk layout are supplied through the virtual hooks so
            // that the block groups are laid out with the ext4 geometry from the first block.
            Superblock.MinExtraIsize = EXT4_MIN_EXTRA_ISIZE;
            Superblock.WantExtraIsize = EXT4_MIN_EXTRA_ISIZE;
        }

        // ---- modern ext4 geometry/features ----

        protected override uint InitialINodeSize => EXT4_INODE_SIZE;
        protected override uint InitialGroupDescSize => EXT4_GROUP_DESC_SIZE;

        protected override uint InitialFeatureIncompatible =>
            INCOMPAT_FILETYPE | INCOMPAT_EXTENTS | INCOMPAT_64BIT | INCOMPAT_CSUM_SEED;

        protected override uint InitialFeatureReadonly =>
            RO_COMPAT_EXTRA_ISIZE | RO_COMPAT_METADATA_CSUM;

        protected override bool InitialMetadataChecksum => true;

        protected override uint InitialState => 1; // cleanly unmounted (mke2fs default)

        protected override bool UseDirectoryFileTypes => true;

        protected override uint DirectoryTailReserve => DIRENT_TAIL_SIZE;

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
