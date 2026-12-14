using System;
using System.Collections.Generic;
using System.Text;
using NyaIO.Data;
using NyaFs.Filesystem.Universal;

namespace NyaFs.Filesystem.Ext2
{
    public class Ext2FsBase : StorePacket
    {
        internal Types.ExtSuperBlock Superblock;

        /// <summary>
        /// Inode structure size. ext2/ext3 => 128, ext4 (EXTRA_ISIZE) => 256 (taken from the superblock).
        /// </summary>
        protected uint INodeSize => ((Superblock.RevLevel >= 1) && (Superblock.INodeSize != 0)) ? Superblock.INodeSize : 128;

        /// <summary>
        /// Offset of the group descriptor table: the block right after the superblock block
        /// (block 2 for 1k-block filesystems, block 1 otherwise).
        /// </summary>
        protected uint GdtOffset => (Superblock.FirstDataBlock + 1) * Superblock.BlockSize;

        /// <summary>
        /// Group descriptor size (0x20 for 32-bit, 0x40 for 64-bit feature).
        /// </summary>
        protected uint GroupDescSize => (Superblock.GroupDescSize != 0) ? Superblock.GroupDescSize : 0x20;

        /// <summary>
        /// RO_COMPAT_METADATA_CSUM: metadata blocks (bitmaps, inodes, extent/dir/xattr blocks,
        /// group descriptors and the superblock) carry crc32c checksums.
        /// </summary>
        internal bool HasMetadataChecksum => (Superblock.FeatureReadonly & 0x400) != 0;

        /// <summary>
        /// INCOMPAT_64BIT: 64-byte group descriptors and 64-bit block numbers.
        /// </summary>
        internal bool Has64Bit => (Superblock.FeatureIncompatible & 0x80) != 0;

        /// <summary>
        /// INCOMPAT_CSUM_SEED: the checksum seed is stored in s_checksum_seed instead of
        /// being derived from the volume UUID.
        /// </summary>
        internal bool HasChecksumSeed => (Superblock.FeatureIncompatible & 0x2000) != 0;

        /// <summary>
        /// Seed for every metadata checksum: s_checksum_seed when the csum_seed feature is
        /// set (and populated), crc32c(~0, s_uuid) otherwise.
        /// </summary>
        internal uint ChecksumSeed
        {
            get
            {
                if (HasChecksumSeed && (Superblock.ChecksumSeed != 0))
                    return Superblock.ChecksumSeed;

                return ExtChecksum.Seed(Superblock.UUID);
            }
        }

        /// <summary>
        /// Number of blocks occupied by the inode table of one group.
        /// </summary>
        protected ulong INodeTableBlocks => ((ulong)INodeSize * Superblock.InodesPerGroup + Superblock.BlockSize - 1) / Superblock.BlockSize;

        public Ext2FsBase(byte[] Data) : this(new MemoryStore(Data))
        {
        }

        public Ext2FsBase(IRandomAccessStore Store) : base(Store)
        {
            Superblock = new Types.ExtSuperBlock(Store, 0x400);
        }

        /// <summary>
        /// Offset of an inode inside the store (the inode table location is 64-bit aware).
        /// </summary>
        internal long GetINodeOffset(uint Id)
        {
            var BGIndex = (Id - 1) / Superblock.InodesPerGroup;
            var INIndex = (Id - 1) % Superblock.InodesPerGroup;

            return (long)(GetINodeTableBlock(BGIndex) * Superblock.BlockSize) + (long)INodeSize * INIndex;
        }

        // The high halves of the group descriptor block numbers only exist (and are only
        // meaningful) when the 64bit feature is set. ext2/ext3 descriptors are 32 bytes, so
        // reading offsets 0x20+ would read the next descriptor / bitmap data.
        internal ulong GetBlockBitmapBlock(uint Group)
        {
            var BG = GetBlockGroup(Group);
            return Has64Bit ? BG.BlockBitmapBlock : BG.BlockBitmapLo;
        }

        internal ulong GetINodeBitmapBlock(uint Group)
        {
            var BG = GetBlockGroup(Group);
            return Has64Bit ? BG.INodeBitmapBlock : BG.INodeBitmapLo;
        }

        internal ulong GetINodeTableBlock(uint Group)
        {
            var BG = GetBlockGroup(Group);
            return Has64Bit ? BG.INodeTableBlock : BG.INodeTableLo;
        }

        /// <summary>
        /// Block group descriptor (the table location/size depends on the block size and 64bit feature).
        /// </summary>
        /// <param name="Id"></param>
        /// <returns></returns>
        internal Types.ExtBlockGroup GetBlockGroup(uint Id) => new Types.ExtBlockGroup(Store, Id, GdtOffset + Id * GroupDescSize);

        internal Types.ExtBlockGroup GetBlockGroupByNodeId(uint Id) => GetBlockGroup(Id / Superblock.InodesPerGroup);
        internal Types.ExtBlockGroup GetBlockGroupByBlockId(uint Id) => GetBlockGroup(Id / Superblock.BlocksPerGroup);

        internal Types.ExtINode GetINode(uint Id)
        {
            return new Types.ExtINode(Id, Store, GetINodeOffset(Id), INodeSize);
        }

        /// <summary>
        /// Read the data blocks of an inode. Default implementation is the classic ext2/ext3 block map
        /// (direct + single/double/triple indirect); ext4 overrides it to walk the extent tree.
        /// </summary>
        internal virtual byte[] GetINodeBlockContent(Types.ExtINode Node)
        {
            byte[] Res = new byte[Node.SizeLo];
            var Blocks = Node.Block;

            long DataOffset = 0;
            {
                // Direct blocks
                DataOffset = ReadToArrayFromBlockTable(Res, DataOffset, Node.SizeLo, Blocks, 12);
                // Direct data block addressing!..
                if (DataOffset == Node.SizeLo)
                    return Res;
            }

            if (Blocks[12] != 0)
            {
                // Indirect blocks 1 level
                var IndirectTable = ReadUInt32Array((long)Blocks[12] * Superblock.BlockSize, Superblock.BlockSize / 4);
                DataOffset = ReadToArrayFromBlockTable(Res, DataOffset, Node.SizeLo, IndirectTable, IndirectTable.Length);

                if (DataOffset == Node.SizeLo)
                    return Res;
            }

            if (Blocks[13] != 0)
            {
                // Indirect blocks 2 level
                var IndirectTable2 = ReadUInt32Array((long)Blocks[13] * Superblock.BlockSize, Superblock.BlockSize / 4);
                DataOffset = ReadIndirectDataTable(Res, DataOffset, Node.SizeLo, IndirectTable2, IndirectTable2.Length);

                if (DataOffset == Node.SizeLo)
                    return Res;
            }

            if (Blocks[14] != 0)
            {
                // Indirect blocks 3 level
                var IndirectTable3Offset = (long)Blocks[14] * Superblock.BlockSize;
                var IndirectTable3 = ReadUInt32Array(IndirectTable3Offset, Superblock.BlockSize / 4);

                foreach (var IndirectOffset2 in IndirectTable3)
                {
                    if (IndirectOffset2 == 0)
                        continue;

                    var IndirectTable2 = ReadUInt32Array((long)IndirectOffset2 * Superblock.BlockSize, Superblock.BlockSize / 4);

                    DataOffset = ReadIndirectDataTable(Res, DataOffset, Node.SizeLo, IndirectTable2, IndirectTable2.Length);

                    if (DataOffset == Node.SizeLo)
                        return Res;
                }
            }

            if (DataOffset != Node.SizeLo)
                Console.WriteLine($"Invalid blocks content in Node");

            return Res;
        }

        private long ReadIndirectDataTable(byte[] Data, long Offset, long Size, uint[] IndirectTable2, int TableLength)
        {
            foreach (var IndirectOffset in IndirectTable2)
            {
                if (IndirectOffset > 0)
                {
                    var IndirectTable = ReadUInt32Array((long)IndirectOffset * Superblock.BlockSize, Superblock.BlockSize / 4);

                    Offset = ReadToArrayFromBlockTable(Data, Offset, Size, IndirectTable, IndirectTable.Length);

                    if (Offset == Size)
                        return Offset;
                }
            }

            return Offset;
        }

        private long ReadToArrayFromBlockTable(byte[] Data, long Offset, long Size, uint[] Blocks, int TableLength)
        {
            for (int i = 0; i < TableLength; i++)
            {
                var B = Blocks[i];
                if (B != 0)
                {
                    var ToRead = (Size - Offset);
                    var BlockOffset = (long)B * Superblock.BlockSize;
                    var TR = (ToRead > Superblock.BlockSize) ? Superblock.BlockSize : ToRead;
                    var ReadOutData = ReadArray(BlockOffset, TR);

                    Data.WriteArray(Offset, ReadOutData, TR);

                    Offset += TR;
                    if (Offset == Size)
                        return Offset;
                }
                else
                {
                    Offset += Superblock.BlockSize;

                    if (Offset == Size)
                        return Offset;
                }
            }

            return Offset;
        }

        internal byte[] GetINodeContent(Types.ExtINode Node)
        {
            var Size = Node.SizeLo;
            var Blocks = Node.Block;
            var Type = Node.NodeType;

            if (Size == 0)
                return new byte[] { };

            // Тип ноды
            switch (Type)
            {
                case Types.ExtINodeType.LINK:
                    if (Size > 60)
                        return GetINodeBlockContent(Node);
                    else
                        return Node.BlockRaw;

                default:
                    return GetINodeBlockContent(Node);
            }
        }
    }
}