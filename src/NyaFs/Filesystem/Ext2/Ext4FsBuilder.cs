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
        const uint INCOMPAT_INLINE_DATA = 0x8000;

        const uint RO_COMPAT_EXTRA_ISIZE = 0x0040;
        const uint RO_COMPAT_METADATA_CSUM = 0x0400;

        const uint EXT4_EXTENTS_FL = 0x80000;
        const uint EXT4_INLINE_DATA_FL = 0x10000000;

        const uint EXT4_INODE_SIZE = 256;
        const uint EXT4_GROUP_DESC_SIZE = 64;
        const uint EXT4_MIN_EXTRA_ISIZE = 0x20;

        const ushort EXTENT_MAGIC = 0xF30A;
        const int EXTENT_HEADER_SIZE = 12;
        const int EXTENT_ENTRY_SIZE = 12;
        const int ROOT_MAX_ENTRIES = 4;      // i_block holds a 12-byte header + 4 * 12-byte entries
        const int MAX_INITIALIZED_LEN = 32768;

        const int DIRENT_TAIL_SIZE = 12;     // ext4_dir_entry_tail

        const int XATTR_IBODY_HEADER = 4;    // struct ext4_xattr_ibody_header
        const int XATTR_INDEX_SYSTEM = 7;    // EXT4_XATTR_INDEX_SYSTEM
        const uint XATTR_MAGIC = 0xEA020000; // EXT4_XATTR_MAGIC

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

            // INCOMPAT_INLINE_DATA does not change the geometry, so it can be applied after the
            // groups have been laid out (the backup superblocks are copied from the primary one
            // at the end of the build).
            this.InlineData = InlineData;
            if (InlineData)
                Superblock.FeatureIncompatible |= INCOMPAT_INLINE_DATA;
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

            base.StoreDirectoryContent(D);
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
