using NyaFs.Filesystem.Universal;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NyaIO.Data;
using System.IO;

namespace NyaFs.Filesystem.Ext2
{
    public class Ext2FsBuilder : Ext2FsBase, IFilesystemBuilder, IFilesystemStreamBuilder, IXattrBuilder, IFilesystemTimeBuilder, IFilesystemHardlinkBuilder
    {
        uint DiskBlockSize;
        internal uint INodeIndex = 2;
        protected uint MaxBlockGroupCount = 0;
        uint DataBlockIndex = 0x1;

        /// <summary>
        /// Number of blocks occupied by the primary group descriptor table (64-byte
        /// descriptors with the 64bit feature take more than one block on large volumes).
        /// </summary>
        internal uint GdtBlocksCount = 1;

        private List<BuilderDirectory> Dirs = new List<BuilderDirectory>();
        private readonly Dictionary<string, Types.ExtINode> NodeByPath = new Dictionary<string, Types.ExtINode>(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, byte[]>> Xattrs = new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.Ordinal);
        private readonly Dictionary<string, (DateTime Created, DateTime Modified)> Times = new Dictionary<string, (DateTime, DateTime)>(StringComparer.Ordinal);

        private uint[] BlockMap;

        public Ext2FsBuilder(uint DiskBlockSize) : this(DiskBlockSize, new MemoryStore(DiskBlockSize))
        {
        }

        public Ext2FsBuilder(uint DiskBlockSize, IRandomAccessStore Store) : base(Store)
        {
            // BlockMap addresses single blocks: only one bit per filesystem block is needed (the
            // builder always uses 1 KiB blocks), so the map is Length/32768 dwords instead of one
            // dword per 32 bytes of image.
            BlockMap = new uint[DiskBlockSize / 32768 + 2];
            BlockMap.Fill(0u);

            this.DiskBlockSize = DiskBlockSize;
            Fill(0x00);

            InitSuperblock();
            InitBlockGroups();
            InitBlockBitmapTables();
            InitINodeBitmapTables();

            DuplicateSuperblocks();
        }

        private bool IsBlockFree(uint Block)
        {
            Block = Block - 1;
            uint MapIndex = Block / 32;
            int MapBit = Convert.ToInt32(Block % 32);

            return (BlockMap[MapIndex] & (1u << MapBit)) == 0;
        }

        internal void MarkBlockBusy(uint Block, bool MarkInBG = true)
        {
            Block = Block - 1;
            uint MapIndex = Block / 32;
            int MapBit = Convert.ToInt32(Block % 32);
            bool IsFree = (BlockMap[MapIndex] & (1u << MapBit)) == 0;

            if (IsFree)
            {
                BlockMap[MapIndex] |= (1u << MapBit);

                if (MarkInBG)
                    MarkBlockAsUsedInBlockGroup(Block);
            }
        }

        public void InitSuperblock()
        {
            Superblock.LogBlockSize = 0; // BlockSize => 0x400
            Superblock.LogClusterSize = 0;
            Superblock.BlocksPerGroup = InitialBlocksPerGroup; // bitmap bits count for a 1k block
            Superblock.CheckInterval = 0x9a7ec800;
            Superblock.ClustersPerGroup = InitialBlocksPerGroup;
            Superblock.CreatorOS = 0x00;
            Superblock.DefaultReservedGid = 0x00;
            Superblock.DefaultReservedUid = 0x00;
            Superblock.Errors = 0x00;
            Superblock.FirstDataBlock = 0x01;
            Superblock.InodesPerGroup = ComputeInodesPerGroup();
            Superblock.LastCheckTime = DateTime.Now;
            Superblock.WriteTime = DateTime.Now;
            Superblock.Magic = 0xef53;
            Superblock.MaxMountCount = 20;
            Superblock.MinorRevisionLevel = 0;
            Superblock.MountCount = 0;
            Superblock.MTime = 0;
            Superblock.RevLevel = InitialRevLevel;
            Superblock.RootBlocksCount = 0x666;
            Superblock.State = InitialState;

            // Variant-specific layout/features. These values must be in place before the
            // block groups are laid out (the descriptor size changes the group metadata
            // layout and the inode size changes the inode table size).
            Superblock.INodeSize = InitialINodeSize;
            Superblock.FeatureCompatible = InitialFeatureCompatible;
            Superblock.FeatureIncompatible = InitialFeatureIncompatible;
            Superblock.FeatureReadonly = InitialFeatureReadonly;

            if (InitialGroupDescSize != 0)
                Superblock.GroupDescSize = InitialGroupDescSize;

            if (InitialMetadataChecksum)
            {
                Superblock.ChecksumType = 1; // crc32c
                Superblock.ChecksumSeed = ExtChecksum.Seed(Superblock.UUID);
            }

            Superblock.DefHashVersion = InitialHashVersion;
        }

        // ---- variant hooks (ext2 = plain 128-byte inodes, ext3 = journal, ext4 = modern) ----

        protected virtual uint InitialRevLevel => 0;
        protected virtual uint InitialINodeSize => 0;
        protected virtual uint InitialGroupDescSize => 0;
        protected virtual uint InitialFeatureCompatible => 0;
        protected virtual uint InitialFeatureIncompatible => 0;
        protected virtual uint InitialFeatureReadonly => 0;
        protected virtual bool InitialMetadataChecksum => false;

        /// <summary>
        /// s_def_hash_version (COMPAT_DIR_INDEX). ext2/ext3 keep 0 (the historical value), ext4
        /// writes 1 (half_md4) like mke2fs.
        /// </summary>
        protected virtual uint InitialHashVersion => 0;

        /// <summary>
        /// s_blocks_per_group. ext2/ext3 keep the historical 8192; ext4 uses the same value
        /// (mke2fs: 8 * block size), so both agree for 1k blocks.
        /// </summary>
        protected virtual uint InitialBlocksPerGroup => 0x2000;

        /// <summary>
        /// s_inodes_per_group. ext2/ext3 keep 2504; ext4 computes it from the volume size like
        /// mke2fs does (inode_ratio 4096/16384, inode table rounded up to whole blocks).
        /// </summary>
        protected virtual uint ComputeInodesPerGroup() => 0x9c8;

        /// <summary>
        /// s_blocks_count: the number of blocks in the filesystem (block numbers are
        /// 0..s_blocks_count-1). ext2/ext3 keep the historical "last block index" value so their
        /// output stays byte-identical; ext4 writes the real block count like mke2fs.
        /// </summary>
        protected virtual ulong ComputeBlocksCount() => ((ulong)Length - 0x400) / Superblock.BlockSize;

        /// <summary>
        /// Number of block groups: floor(blocks / blocks_per_group) (legacy ext2/ext3 layout).
        /// ext4 uses the rounded-up value so partial last groups are described too.
        /// </summary>
        protected virtual uint ComputeGroupCount() =>
            Convert.ToUInt32(Length / Superblock.BlockSize / Superblock.BlocksPerGroup);

        /// <summary>
        /// Does this group carry a copy of the superblock and the group descriptor table?
        /// ext2/ext3 write one in every group; ext4 honours sparse_super (groups 0, 1 and the
        /// powers of 3, 5 and 7).
        /// </summary>
        protected virtual bool HasBackupSuperblock(uint Group) => Group > 0;

        /// <summary>
        /// First block of a block group.
        /// </summary>
        internal ulong GetGroupStartBlock(uint Group) =>
            Superblock.FirstDataBlock + (ulong)Group * Superblock.BlocksPerGroup;

        /// <summary>
        /// Number of blocks in a block group (the last group may be shorter). Uses the
        /// "s_blocks_count is a block count" convention, i.e. valid blocks are
        /// first_data_block..s_blocks_count-1.
        /// </summary>
        internal uint GetGroupBlockCount(uint Group)
        {
            ulong Start = GetGroupStartBlock(Group);
            ulong Count = (ulong)Superblock.BlocksCount;

            if (Start >= Count)
                return 0;

            return Convert.ToUInt32(Math.Min(Count - Start, Superblock.BlocksPerGroup));
        }

        /// <summary>s_state: 0 (original ext2/ext3 output) or 1 = cleanly unmounted (ext4).</summary>
        protected virtual uint InitialState => 0;

        /// <summary>
        /// INCOMPAT_FILETYPE lets directory entries record the inode type. Only ext4 enables
        /// it (ext2/ext3 keep a zero type byte for byte-identical output).
        /// </summary>
        protected virtual bool UseDirectoryFileTypes => false;

        private void InitBlockGroups()
        {
            // The group descriptor table lives right after the (backup) superblock and can
            // span several blocks when the 64-bit descriptors do not fit in one block.
            Superblock.BlocksCount = Convert.ToUInt32(ComputeBlocksCount());
            MaxBlockGroupCount = ComputeGroupCount();

            GdtBlocksCount = Convert.ToUInt32(((ulong)Math.Max(MaxBlockGroupCount, 1) * GroupDescSize + Superblock.BlockSize - 1) / Superblock.BlockSize);
            if (GdtBlocksCount == 0)
                GdtBlocksCount = 1;

            Superblock.INodesCount = Superblock.InodesPerGroup * MaxBlockGroupCount;
            Superblock.FreeINodeCount = Superblock.INodesCount;
            Superblock.FreeBlocksCount = Superblock.BlocksCount - 1;

            LayoutBlockGroups();
        }

        /// <summary>
        /// Fill the group descriptors (metadata block locations and initial counters). The default
        /// is the classic layout: superblock, GDT copy, bitmaps and inode table in every group.
        /// ext4 overrides it to pack the metadata of a whole flex group into its first group.
        /// </summary>
        protected virtual void LayoutBlockGroups()
        {
            var GdtShift = GdtBlocksCount - 1;

            UInt32 Blocks = Superblock.BlocksCount;
            for (uint i = 0; i < MaxBlockGroupCount; i++)
            {
                var BG = GetBlockGroup(i);
                var BGBlock = (Blocks > Superblock.BlocksPerGroup) ? Superblock.BlocksPerGroup : Blocks;
                Blocks -= BGBlock;

                BG.BlockBitmapLo = 0x03 + i * Superblock.BlocksPerGroup + GdtShift;
                BG.INodeBitmapLo = 0x04 + i * Superblock.BlocksPerGroup + GdtShift;
                BG.INodeTableLo = 0x05 + i * Superblock.BlocksPerGroup + GdtShift;
                BG.UsedDirsCountLo = 0;
                BG.FreeINodesCountLo = Superblock.InodesPerGroup;
                BG.FreeBlocksCountLo = (i < MaxBlockGroupCount - 1) ? BGBlock : BGBlock - 1;
            }
        }

        protected virtual void InitBlockBitmapTables()
        {
            var INodeTableBlockCount = Convert.ToUInt32(((ulong)Superblock.InodesPerGroup * INodeSize + Superblock.BlockSize - 1) / Superblock.BlockSize);

            for (uint i = 0; i < MaxBlockGroupCount; i++)
            {
                var BG = GetBlockGroup(i);
                uint BlockBitmapTableOffset = BG.BlockBitmapLo * Superblock.BlockSize;

                // Fill all as busy (padding)
                for (uint Idx = 0; Idx < Superblock.BlockSize; Idx++)
                    WriteByte(BlockBitmapTableOffset + Idx, 0xFF);

                // Mark as free
                for (uint Idx = 0; Idx < BG.FreeBlocksCountLo; Idx++)
                {
                    var ByteOffset = BlockBitmapTableOffset + Idx / 8;
                    var BitOffset = Convert.ToInt32(Idx % 8);

                    var RawBitmapValue = ReadByte(ByteOffset);
                    RawBitmapValue &= Convert.ToByte(~(1 << BitOffset) & 0xFF);
                    WriteByte(ByteOffset, RawBitmapValue);
                }

                MarkBlockBusy(0x01 + i * Superblock.BlocksPerGroup); // Copy of superblock
                for (uint GdtBlock = 0; GdtBlock < GdtBlocksCount; GdtBlock++)
                    MarkBlockBusy(0x02 + GdtBlock + i * Superblock.BlocksPerGroup); // Copy of blockgroup

                MarkBlockBusy(BG.BlockBitmapLo);
                MarkBlockBusy(BG.INodeBitmapLo);
                for (uint inb = 0; inb < INodeTableBlockCount; inb++)
                    MarkBlockBusy(BG.INodeTableLo + inb);
            }
        }

        protected virtual void InitINodeBitmapTables()
        {
            for (uint i = 0; i < MaxBlockGroupCount; i++)
            {
                var BG = GetBlockGroup(i);

                uint INodeBitmapTableOffset = BG.INodeBitmapLo * Superblock.BlockSize;

                // Fill all as busy (padding)
                for (uint Idx = 0; Idx < Superblock.BlockSize; Idx++)
                    WriteByte(INodeBitmapTableOffset + Idx, 0xFF);

                // Mark as free
                for (uint Idx = 0; Idx < Superblock.InodesPerGroup; Idx++)
                {
                    var ByteOffset = INodeBitmapTableOffset + Idx / 8;
                    var BitOffset = Convert.ToInt32(Idx % 8);

                    var RawBitmapValue = ReadByte(ByteOffset);
                    RawBitmapValue &= Convert.ToByte(~(1 << BitOffset) & 0xFF);
                    WriteByte(ByteOffset, RawBitmapValue);
                }
            }

            for (uint i = 1; i < 11; i++) MarkINodeAsUsed(i);
        }

        private void DuplicateSuperblocks()
        {
            byte[] SBRaw = ReadArray(0x400, 0x400);
            int GdtBytes = Convert.ToInt32(GdtBlocksCount * Superblock.BlockSize);
            byte[] BGRaw = ReadArray(0x800, GdtBytes);
            for (uint i = 1; i < MaxBlockGroupCount; i++)
            {
                if (!HasBackupSuperblock(i))
                    continue;

                long Offset = (long)i * Superblock.BlocksPerGroup * Superblock.BlockSize;

                WriteArray(Offset + 0x400, SBRaw, 0x400);
                WriteArray(Offset + 0x800, BGRaw, GdtBytes);

                var SB = new Types.ExtSuperBlock(Store, Offset + 0x400);
                SB.BlockGroup = i;

                OnSuperblockCopied(SB);
            }
        }

        /// <summary>
        /// Hook for formats that protect the superblock (ext4 recomputes s_checksum for every
        /// backup copy after s_block_group_nr changed).
        /// </summary>
        private protected virtual void OnSuperblockCopied(Types.ExtSuperBlock Superblock) { }

        /// <summary>
        /// Get builded filesystem image
        /// </summary>
        /// <returns></returns>
        public byte[] GetFilesystemImage()
        {
            using (var Output = new MemoryStream())
            {
                WriteFilesystemImage(Output);
                return Output.ToArray();
            }
        }

        public void WriteFilesystemImage(Stream Output)
        {
            ApplyTimes();

            foreach (var D in Dirs)
            {
                StoreDirectoryContent(D);
                D.Node.LinksCount = Convert.ToUInt32(D.Entries.Count(E => GetINode(E.INode).FsNodeType == Universal.Types.FilesystemItemType.Directory));
            }

            WriteXattrs();
            FinalizeFilesystem();
            DuplicateSuperblocks();
            if (Store is StreamStore)
                Output.Flush();
            else
                CopyTo(Output);
        }

        /// <summary>
        /// Write the payload of a directory. The default packs the entries into filesystem
        /// blocks; ext4 overrides this to keep small directories inline in the inode.
        /// </summary>
        private protected virtual void StoreDirectoryContent(BuilderDirectory D)
        {
            var Content = D.Content;
            FinalizeDirectoryContent(D.Node, Content);
            SetNodeBlockContent(D.Node, Content);
        }

        /// <summary>
        /// Hook called after the directory payload has been generated and before it is stored.
        /// ext4 uses it to append the per-block checksum tail.
        /// </summary>
        private protected virtual void FinalizeDirectoryContent(Types.ExtINode Node, byte[] Content) { }

        /// <summary>
        /// Hook called once all data/inodes/xattrs are on disk, before the superblock copies are
        /// written. ext4 computes the inode/bitmap/group-descriptor/superblock checksums here.
        /// </summary>
        protected virtual void FinalizeFilesystem() { }

        private BuilderDirectory GetParentDirectory(string Path)
        {
            var Parent = Universal.Helper.FsHelper.GetParentDirPath(Path);

            foreach (var D in Dirs)
            {
                if (D.Path == Parent)
                    return D;
            }

            return null;
        }

        internal void MarkINodeAsUsed(uint Index)
        {
            Index = Index - 1;
            var BG = GetBlockGroupByNodeId(Index);
            var INodeBitmapTableOffset = BG.INodeBitmapLo * Superblock.BlockSize;
            var Idx = BG.GetLocalNodeIndex(Index, Superblock.InodesPerGroup);

            var ByteOffset = INodeBitmapTableOffset + Idx / 8;
            var BitOffset = Convert.ToInt32(Idx % 8);

            var RawBitmapValue = ReadByte(ByteOffset);
            bool IsFree = (RawBitmapValue & (1 << BitOffset)) == 0;

            if (IsFree)
            {
                RawBitmapValue |= Convert.ToByte(1 << BitOffset);
                WriteByte(ByteOffset, RawBitmapValue);

                BG.FreeINodesCountLo--;
                Superblock.FreeINodeCount--;
            }
        }

        internal Types.ExtINode CreateNewINode(Types.ExtINodeType Type, uint User, uint Group, uint Mode)
        {
            var Index = INodeIndex++;
            var INode = GetINode(Index);
            INode.GID = Group;
            INode.UID = User;
            INode.Mode = Mode | Convert.ToUInt32(Type);
            INode.CTime = Universal.Helper.FsHelper.ConvertToUnixTimestamp(DateTime.Now);
            INode.MTime = INode.CTime;
            INode.ATime = INode.CTime;
            INode.DTime = 0;
            INode.BlocksLo = 0;
            INode.Block.Fill(0u);
            INode.LinksCount = 1;

            // Large inodes (ext4) carry the extra area; ext4 requires a non-zero i_extra_isize
            // so i_crtime/i_checksum_hi are addressable.
            if (INodeSize >= 0xA0)
                INode.WriteUInt16(0x80, 0x20);

            MarkINodeAsUsed(Index);

            return INode;
        }

        private void AddNestedNode(string Path, Func<Types.ExtINode> NodeGetter)
        {
            var Parent = GetParentDirectory(Path);
            if (Parent != null)
            {
                var N = NodeGetter();
                NodeByPath[NormPath(Path)] = N;
                Parent.Entries.Add(new Types.ExtDirectoryEntry(Convert.ToUInt32(N.Index), DirEntryType(N.NodeType), Universal.Helper.FsHelper.GetName(Path)));

                var BG = GetBlockGroupByNodeId(N.Index);
                if (N.NodeType == Types.ExtINodeType.DIR)
                {
                    BG.UsedDirsCountLo++;

                    var D = new BuilderDirectory(Path, N, Superblock.BlockSize, DirectoryTailReserve);
                    Dirs.Add(D);

                    D.Entries.Add(new Types.ExtDirectoryEntry(Convert.ToUInt32(N.Index), DirEntryType(Types.ExtINodeType.DIR), "."));
                    D.Entries.Add(new Types.ExtDirectoryEntry(Convert.ToUInt32(Parent.Node.Index), DirEntryType(Types.ExtINodeType.DIR), ".."));
                }
            }
            else
                throw new InvalidOperationException("No parent dir!..");
        }

        /// <summary>
        /// Type byte stored in directory entries. ext2/ext3 write 0 (the feature is off);
        /// ext4 records the real type.
        /// </summary>
        private protected Types.ExtINodeType DirEntryType(Types.ExtINodeType Type) =>
            UseDirectoryFileTypes ? Type : Types.ExtINodeType.NONE;

        /// <summary>
        /// Bytes reserved at the end of every directory block (12 for the ext4 metadata_csum
        /// dirent tail).
        /// </summary>
        protected virtual uint DirectoryTailReserve => 0;


        /// <summary>
        /// Create block device
        /// </summary>
        /// <param name="Path">Path to block device</param>
        /// <param name="Major">Major number</param>
        /// <param name="Minor">Minor number</param>
        /// <param name="User">Owner user</param>
        /// <param name="Group">Owner group</param>
        /// <param name="Mode">Access mode</param>
        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode)
        {
            AddNestedNode(Path, () =>
            {
                var N = CreateNewINode(Types.ExtINodeType.BLOCK, User, Group, Mode);
                //Log.Write(0, $"INode {N.Index}: {N.FsNodeType} offset {N.getOffset():x08} {Path}");
                // ext2/3/4 store device numbers with old_encode_dev: (major << 8) | minor
                N.UpdateBlockByIndex(0, ((Major & 0xFFF) << 8) | (Minor & 0xFF));
                return N;
            });
        }

        /// <summary>
        /// Create char device
        /// </summary>
        /// <param name="Path">Path to char device</param>
        /// <param name="Major">Major number</param>
        /// <param name="Minor">Minor number</param>
        /// <param name="User">Owner user</param>
        /// <param name="Group">Owner group</param>
        /// <param name="Mode">Access mode</param>
        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode)
        {
            AddNestedNode(Path, () =>
            {
                var N = CreateNewINode(Types.ExtINodeType.CHAR, User, Group, Mode);
                //Log.Write(0, $"INode {N.Index}: {N.FsNodeType} offset {N.getOffset():x08} {Path}");
                // ext2/3/4 store device numbers with old_encode_dev: (major << 8) | minor
                N.UpdateBlockByIndex(0, ((Major & 0xFFF) << 8) | (Minor & 0xFF));
                return N;
            });
        }

        /// <summary>
        /// Create directory
        /// </summary>
        /// <param name="Path">Path to directory (parent dir must exists)</param>
        /// <param name="User">Owner user</param>
        /// <param name="Group">Owner group</param>
        /// <param name="Mode">Access mode</param>
        public void Directory(string Path, uint User, uint Group, uint Mode)
        {
            if (Path == "/")
            {
                if (Dirs.Count == 0)
                {
                    var N = CreateNewINode(Types.ExtINodeType.DIR, User, Group, Mode);
                    NodeByPath[""] = N;
                    //Log.Write(0, $"INode {N.Index}: {N.FsNodeType} offset {N.getOffset():x08} {Path}");
                    var D = new BuilderDirectory(Path, N, Superblock.BlockSize, DirectoryTailReserve);
                    Dirs.Add(D);

                    var BG = GetBlockGroupByNodeId(N.Index);
                    BG.UsedDirsCountLo++;

                    D.Entries.Add(new Types.ExtDirectoryEntry(Convert.ToUInt32(N.Index), DirEntryType(Types.ExtINodeType.DIR), "."));
                    D.Entries.Add(new Types.ExtDirectoryEntry(Convert.ToUInt32(N.Index), DirEntryType(Types.ExtINodeType.DIR), ".."));

                    INodeIndex += 12; // skip reserved items
                }
                else
                    throw new ArgumentException("Cannot create new root node");
            }
            else
                AddNestedNode(Path, () =>
                {
                    var N = CreateNewINode(Types.ExtINodeType.DIR, User, Group, Mode);
                    //Log.Write(0, $"INode {N.Index}: {N.FsNodeType} offset {N.getOffset():x08} {Path}");
                    return N;
                });
        }

        /// <summary>
        /// Create fifo
        /// </summary>
        /// <param name="Path">Path to fifo</param>
        /// <param name="User">Owner user</param>
        /// <param name="Group">Owner group</param>
        /// <param name="Mode">Access mode</param>
        public void Fifo(string Path, uint User, uint Group, uint Mode)
        {
            AddNestedNode(Path, () =>
            {
                var N = CreateNewINode(Types.ExtINodeType.FIFO, User, Group, Mode);
                //Log.Write(0, $"INode {N.Index}: {N.FsNodeType} offset {N.getOffset():x08} {Path}");
                return N;
            });
        }

        /// <summary>
        /// Create file
        /// </summary>
        /// <param name="Path">Path to file</param>
        /// <param name="Content">File content</param>
        /// <param name="User">Owner user</param>
        /// <param name="Group">Owner group</param>
        /// <param name="Mode">Access mode</param>
        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode)
        {
            AddNestedNode(Path, () =>
            {
                var N = CreateNewINode(Types.ExtINodeType.REG, User, Group, Mode);
                SetNodeBlockContent(N, Content);

                //Log.Write(0, $"INode {N.Index}: {N.FsNodeType} offset {N.getOffset():x08} {Path}");
                return N;
            });
        }

        /// <summary>
        /// Create socket
        /// </summary>
        /// <param name="Path">Path to socket</param>
        /// <param name="User">Owner user</param>
        /// <param name="Group">Owner group</param>
        /// <param name="Mode">Access mode</param>
        public void Socket(string Path, uint User, uint Group, uint Mode)
        {
            AddNestedNode(Path, () => CreateNewINode(Types.ExtINodeType.SOCK, User, Group, Mode));
        }

        /// <summary>
        /// Create symlink
        /// </summary>
        /// <param name="Path">Path to symlink</param>
        /// <param name="Target">Target path</param>
        /// <param name="User">Owner user</param>
        /// <param name="Group">Owner group</param>
        /// <param name="Mode">Access mode</param>
        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode)
        {
            AddNestedNode(Path, () =>
            {
                var N = CreateNewINode(Types.ExtINodeType.LINK, User, Group, Mode);

                if (Target.Length <= 60)
                    N.SetText(Target);
                else
                    SetNodeBlockContent(N, UTF8Encoding.UTF8.GetBytes(Target));

                //Log.Write(0, $"INode {N.Index}: {N.FsNodeType} offset {N.getOffset():x08} {Path}");
                return N;
            });
        }


        /// <summary>
        /// Add another directory entry for an inode that was already written (hard link).
        ///
        /// No new inode, data blocks or extended attributes are created: the entry points at the
        /// inode of <paramref name="TargetPath"/> and i_links_count is increased, so both names
        /// share content, xattrs and timestamps. ext3/ext4 journals are untouched (the builder
        /// writes a fresh volume anyway).
        /// </summary>
        public void HardLink(string Path, string TargetPath, uint User, uint Group, uint Mode)
        {
            var Target = NormPath(TargetPath);
            if (!NodeByPath.TryGetValue(Target, out var Node) || (Node == null))
                throw new ArgumentException($"EXT: hard link target '{TargetPath}' does not exist");

            if (Node.NodeType == Types.ExtINodeType.DIR)
                throw new ArgumentException($"EXT: directory '{TargetPath}' cannot be hard linked");

            var NewPath = NormPath(Path);
            if (NodeByPath.TryGetValue(NewPath, out var Existing))
            {
                // Re-running a write on the same builder instance must not add the entry twice.
                if (ReferenceEquals(Existing, Node))
                    return;

                throw new ArgumentException($"EXT: hard link name '{Path}' already exists");
            }

            var Parent = GetParentDirectory(Path);
            if (Parent == null)
                throw new InvalidOperationException($"EXT: no parent directory for hard link '{Path}'");

            var Name = Universal.Helper.FsHelper.GetName(NewPath);
            if ((Name.Length == 0) || (Name == ".") || (Name == ".."))
                throw new ArgumentException($"EXT: invalid hard link name '{Path}'");
            if (Name.Length > 255)
                throw new ArgumentException($"EXT: hard link name '{Name}' is longer than 255 bytes");
            if (Parent.Entries.Exists(E => E.Name == Name))
                throw new ArgumentException($"EXT: hard link name '{Path}' already exists");

            Parent.Entries.Add(new Types.ExtDirectoryEntry(Convert.ToUInt32(Node.Index), DirEntryType(Node.NodeType), Name));
            NodeByPath[NewPath] = Node;
            Node.LinksCount = Node.LinksCount + 1;
        }


        void MarkBlockAsUsedInBlockGroup(uint Index)
        {
            var BG = GetBlockGroupByBlockId(Index);

            // Mark block as used
            var BlockBitmapTableOffset = BG.BlockBitmapLo * Superblock.BlockSize;
            var Idx = BG.GetLocalNodeIndex(Index, Superblock.BlocksPerGroup);

            //System.Diagnostics.Debug.WriteLine($"Block {Index}: BG {BG.Id}-{Idx}");

            var ByteOffset = BlockBitmapTableOffset + Idx / 8;
            var BitOffset = Convert.ToInt32(Idx % 8);

            var RawBitmapValue = ReadByte(ByteOffset);
            var IsFree = (RawBitmapValue & (1 << BitOffset)) == 0;
            if (IsFree)
            {
                RawBitmapValue |= Convert.ToByte(1 << BitOffset);
                WriteByte(ByteOffset, RawBitmapValue);

                BG.FreeBlocksCountLo--;
                Superblock.FreeBlocksCount--;
            }
        }

        /// <summary>
        /// Mark a block as used in the in-memory allocation map only. ext4 uses it after writing
        /// the block bitmaps itself (the group descriptor/bitmap bookkeeping is done separately).
        /// </summary>
        internal void ReserveBlockInMap(uint Block)
        {
            Block = Block - 1;
            BlockMap[Block / 32] |= 1u << Convert.ToInt32(Block % 32);
        }

        /// <summary>
        /// Last block number that may be allocated. ext2/ext3 store the last block index in
        /// s_blocks_count (legacy), ext4 stores the block count like mke2fs.
        /// </summary>
        protected virtual uint LastAllocatableBlock => Superblock.BlocksCount;

        internal uint GetNewBlock()
        {
            var Index = DataBlockIndex++;
            while (true)
            {
                if (Index > LastAllocatableBlock)
                    throw new InvalidOperationException(
                        "EXT: no room left for the filesystem data (the image size is too small)");

                if (IsBlockFree(Index))
                    break;

                Index = DataBlockIndex++;
            }

            var BG = GetBlockGroupByBlockId(Index);
            MarkBlockBusy(Index);
            return Index;
        }


        internal void AddBlockToNode(Types.ExtINode Node, uint Block)
        {
            var Index = Node.BlocksCount;
            if (Index < 12)
            {
                Node.UpdateBlockByIndex(Index, Block);
            }
            else if (Index < 12 + (Superblock.BlockSize / 4))
            {
                uint Offset = Index - 12;
                // One-level indirect table
                if (Offset == 0)
                {
                    Node.UpdateBlockByIndex(12, GetNewBlock());// Create new block...
                    Node.BlocksLo += 2;
                }

                uint IndBlock = Node.Block[12];
                FillDirectBlockTable(IndBlock, Offset, Block);
            }
            else if (Index < 12 + (Superblock.BlockSize / 4) + (Superblock.BlockSize / 4) * (Superblock.BlockSize / 4))
            {
                uint Offset = Index - 12 - (Superblock.BlockSize / 4);

                // Second-level indirect table
                if (Offset == 0)
                {
                    Node.UpdateBlockByIndex(13, GetNewBlock());// Create new block...
                    Node.BlocksLo += 2;
                }

                uint IndBlock = Node.Block[13];
                FillIndirectBlockTable(Node, IndBlock, Offset, 1, Block);
            }
            else
            {
                uint Offset = Index - 12 - (Superblock.BlockSize / 4) - (Superblock.BlockSize / 4) * (Superblock.BlockSize / 4);

                // Third-level indirect table
                if (Offset == 0)
                {
                    Node.UpdateBlockByIndex(14, GetNewBlock());// Create new block...
                    Node.BlocksLo += 2;
                }

                uint IndBlock = Node.Block[14];
                FillIndirectBlockTable(Node, IndBlock, Offset, 2, Block);
            }

            Node.BlocksCount++;
            Node.BlocksLo += 2;
        }

        uint GetBlockInIUndirectTableIndex(uint Level)
        {
            uint Res = Superblock.BlockSize / 4;
            for (uint i = 0; i < Level - 1; i++)
            {
                Res *= Superblock.BlockSize / 4;
            }
            return Res;
        }

        void FillIndirectBlockTable(Types.ExtINode N, uint IndirectBlock, uint Offset, uint Level, uint Block)
        {
            long BlockOffset = IndirectBlock * Superblock.BlockSize;
            uint BlocksInIndex = GetBlockInIUndirectTableIndex(Level);

            uint Index = Offset / BlocksInIndex;
            uint NestedBlockOffset = Offset % BlocksInIndex;

            uint IndBlock = 0;
            if (NestedBlockOffset == 0)
            {
                IndBlock = GetNewBlock();
                WriteUInt32(BlockOffset + Index * 4, IndBlock);
                N.BlocksLo += 2;
            }
            else
                IndBlock = ReadUInt32(BlockOffset + Index * 4);

            if (Level > 1)
                FillIndirectBlockTable(N, IndBlock, NestedBlockOffset, Level - 1, Block);
            else
                FillDirectBlockTable(IndBlock, NestedBlockOffset, Block);
        }

        void FillDirectBlockTable(uint IndirectBlock, uint Offset, uint Block)
        {
            long BlockOffset = IndirectBlock * Superblock.BlockSize;
            WriteUInt32(BlockOffset + Offset * 4, Block);
        }

        internal virtual void SetNodeBlockContent(Types.ExtINode Node, byte[] Content)
        {
            long Offset = 0;
            Node.SizeLo = Convert.ToUInt32(Content.Length);

            var Blocks = new List<uint>();

            while (Offset < Content.Length)
            {
                var ToSave = Content.Length - Offset;
                var BlockSize = (ToSave > Superblock.BlockSize) ? Superblock.BlockSize : ToSave;

                var Block = GetNewBlock();
                long BlockOffset = Block * Superblock.BlockSize;
                var ToWrite = Content.ReadArray(Offset, BlockSize);
                WriteArray(BlockOffset, ToWrite, ToWrite.Length);

                Blocks.Add(Block);

                Offset += BlockSize;
            }

            StoreBlocks(Node, Blocks);
        }

        /// <summary>
        /// Record the allocated data blocks in the inode. The default implementation writes the
        /// classic ext2/ext3 block map (direct + indirect); ext4 overrides it to write an extent tree.
        /// </summary>
        internal virtual void StoreBlocks(Types.ExtINode Node, List<uint> Blocks)
        {
            foreach (var Block in Blocks)
                AddBlockToNode(Node, Block);
        }

        // ---- extended attributes (external xattr block) ----

        private sealed class XattrInfo
        {
            public byte Index;
            public byte[] Name;
            public byte[] Value;
        }

        private static string NormPath(string Path)
        {
            var P = (Path ?? "").Replace('\\', '/');
            while (P.StartsWith("/")) P = P.Substring(1);
            return P.TrimEnd('/');
        }

        public void Xattr(string Path, string Name, byte[] Value)
        {
            var P = NormPath(Path);
            if (!Xattrs.TryGetValue(P, out var D))
            {
                D = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                Xattrs[P] = D;
            }
            D[Name] = Value ?? Array.Empty<byte>();
        }

        public void SetItemTimes(string Path, DateTime Created, DateTime Modified)
        {
            Times[NormPath(Path)] = (Created, Modified);
        }

        /// <summary>
        /// Apply the timestamps collected through <see cref="SetItemTimes"/> to the inodes.
        /// ext has no birth time, so Created is mapped onto i_ctime (change time).
        /// </summary>
        private void ApplyTimes()
        {
            if (Times.Count == 0)
                return;

            foreach (var KV in Times)
            {
                if (!NodeByPath.TryGetValue(KV.Key, out var Node))
                    continue;

                var Created = KV.Value.Created;
                var Modified = KV.Value.Modified;

                if (!Universal.Helper.FsHelper.HasTimestamp(Modified))
                    continue;

                var M = Universal.Helper.FsHelper.ToUnixSeconds(Modified);
                var C = Universal.Helper.FsHelper.HasTimestamp(Created) ? Universal.Helper.FsHelper.ToUnixSeconds(Created) : M;

                Node.MTime = Convert.ToUInt32(M);
                Node.ATime = Convert.ToUInt32(M);
                Node.CTime = Convert.ToUInt32(C);

                if (INodeSize >= 0x94)
                {
                    var ExtraIsize = Node.GetUInt16(0x80);
                    var Crtime = Node.GetUInt32(0x90);
                    if ((ExtraIsize >= 0x14) && (Crtime == 0))
                        Node.WriteUInt32(0x90, Convert.ToUInt32(C));
                }
            }
        }

        private void WriteXattrs()
        {
            if (Xattrs.Count == 0)
                return;

            Superblock.FeatureCompatible |= 0x0008; // EXT2_FEATURE_COMPAT_EXT_ATTR

            foreach (var KV in Xattrs)
            {
                if (!NodeByPath.TryGetValue(KV.Key, out var Node))
                    continue;

                var Block = GetNewBlock();
                var Data = BuildXattrBlock(KV.Value);
                FinalizeXattrBlock(Block, Data);
                WriteArray(Block * Superblock.BlockSize, Data, Data.Length);

                Node.FileAcl = Block;
                Node.BlocksLo += Superblock.BlockSize / 512;
            }
        }

        /// <summary>
        /// Hook for formats that checksum the external xattr block (ext4 metadata_csum).
        /// </summary>
        protected virtual void FinalizeXattrBlock(uint Block, byte[] Data) { }

        private byte[] BuildXattrBlock(Dictionary<string, byte[]> Attrs)
        {
            var Infos = new List<XattrInfo>();
            foreach (var KV in Attrs)
            {
                if (!SplitXattrName(KV.Key, out byte Index, out string Rest))
                    throw new ArgumentException($"EXT: unsupported xattr name '{KV.Key}'");

                Infos.Add(new XattrInfo
                {
                    Index = Index,
                    Name = Encoding.UTF8.GetBytes(Rest),
                    Value = KV.Value ?? Array.Empty<byte>()
                });
            }

            Infos.Sort((A, B) =>
            {
                if (A.Index != B.Index) return A.Index.CompareTo(B.Index);
                return string.CompareOrdinal(Encoding.UTF8.GetString(A.Name), Encoding.UTF8.GetString(B.Name));
            });

            int EntriesSize = 0;
            foreach (var I in Infos)
                EntriesSize += 16 + Align4(I.Name.Length);
            int ValuesStart = 32 + EntriesSize + 4;

            var Buf = new byte[Superblock.BlockSize];
            WriteU32(Buf, 0, 0xEA020000);   // h_magic
            WriteU32(Buf, 4, 1);            // h_refcount
            WriteU32(Buf, 8, 1);            // h_blocks
            WriteU32(Buf, 12, 0);           // h_hash
            WriteU32(Buf, 16, 0);           // h_checksum

            int ValuePos = (int)Superblock.BlockSize;
            int Off = 32;
            uint BlockHash = 0;

            foreach (var I in Infos)
            {
                ValuePos = (ValuePos - I.Value.Length) & ~3;
                if (ValuePos < ValuesStart)
                    throw new ArgumentException("EXT: xattrs are too large for one block");

                Array.Copy(I.Value, 0, Buf, ValuePos, I.Value.Length);

                uint EntryHash = 0;
                for (int n = 0; n < I.Name.Length; n++)
                    EntryHash = (EntryHash << 5) ^ (EntryHash >> 27) ^ I.Name[n];

                int Words = (I.Value.Length + 3) >> 2;
                for (int w = 0; w < Words; w++)
                {
                    int P = ValuePos + w * 4;
                    uint V = (uint)(Buf[P] | (Buf[P + 1] << 8) | (Buf[P + 2] << 16) | (Buf[P + 3] << 24));
                    EntryHash = (EntryHash << 16) ^ (EntryHash >> 16) ^ V;
                }

                Buf[Off + 0] = (byte)I.Name.Length;
                Buf[Off + 1] = I.Index;
                WriteU16(Buf, Off + 2, (ushort)ValuePos);
                WriteU32(Buf, Off + 4, 0);
                WriteU32(Buf, Off + 8, (uint)I.Value.Length);
                WriteU32(Buf, Off + 12, EntryHash);
                Array.Copy(I.Name, 0, Buf, Off + 16, I.Name.Length);

                BlockHash = (BlockHash << 16) ^ (BlockHash >> 16) ^ EntryHash;

                Off += 16 + Align4(I.Name.Length);
            }

            WriteU32(Buf, 12, BlockHash);

            return Buf;
        }

        private static bool SplitXattrName(string Name, out byte Index, out string Rest)
        {
            if (Name == "system.posix_acl_access") { Index = 2; Rest = ""; return true; }
            if (Name == "system.posix_acl_default") { Index = 3; Rest = ""; return true; }
            if (Name.StartsWith("user.")) { Index = 1; Rest = Name.Substring(5); return true; }
            if (Name.StartsWith("trusted.")) { Index = 4; Rest = Name.Substring(8); return true; }
            if (Name.StartsWith("security.")) { Index = 6; Rest = Name.Substring(9); return true; }
            if (Name.StartsWith("system.")) { Index = 7; Rest = Name.Substring(7); return true; }

            Index = 0;
            Rest = null;
            return false;
        }

        private static int Align4(int V) => (V + 3) & ~3;

        private static void WriteU16(byte[] D, int O, ushort V)
        {
            D[O] = (byte)V;
            D[O + 1] = (byte)(V >> 8);
        }

        private static void WriteU32(byte[] D, int O, uint V)
        {
            D[O] = (byte)V;
            D[O + 1] = (byte)(V >> 8);
            D[O + 2] = (byte)(V >> 16);
            D[O + 3] = (byte)(V >> 24);
        }

        internal class BuilderDirectory
        {
            public Types.ExtINode Node;
            public string Path;

            private readonly int BlockSize;
            private readonly int TailReserve;

            public BuilderDirectory(string Path, Types.ExtINode Node, uint BlockSize = 0x400, uint TailReserve = 0)
            {
                this.Path = Path;
                this.Node = Node;
                this.BlockSize = Convert.ToInt32(BlockSize);
                this.TailReserve = Convert.ToInt32(TailReserve);
            }

            public List<Types.ExtDirectoryEntry> Entries = new List<Types.ExtDirectoryEntry>();

            public override string ToString() => $"{Node.Index}: {Path} {Content.Length:x04}";

            public byte[] Content
            {
                get
                {
                    // Entries are packed into full blocks; the last entry of a block is padded up
                    // to the usable area (the tail reserve stays untouched for the ext4 dirent tail).
                    int Capacity = BlockSize - TailReserve;

                    var Res = new List<byte>();
                    var Temp = new List<byte>();
                    int PrevSize = 0;
                    byte[] TempBlock = new byte[BlockSize];
                    for (int i = 0; i < Entries.Count; i++)
                    {
                        var E = Entries[i];
                        if (Temp.Count + E.getLength() > Capacity)
                        {
                            TempBlock.WriteArray(0, Temp.ToArray(), Temp.Count);
                            var Last = new Types.ExtDirectoryEntry(TempBlock, PrevSize);
                            Last.RecordLength += Convert.ToUInt32(Capacity - Temp.Count);

                            Res.AddRange(TempBlock);
                            Temp.Clear();
                        }

                        PrevSize = Temp.Count;
                        Temp.AddRange(E.getPacket());
                    }
                    if (Temp.Count > 0)
                    {
                        TempBlock.WriteArray(0, Temp.ToArray(), Temp.Count);
                        var Last = new Types.ExtDirectoryEntry(TempBlock, PrevSize);
                        Last.RecordLength += Convert.ToUInt32(Capacity - Temp.Count);

                        Res.AddRange(TempBlock);
                    }
                    return Res.ToArray();
                }
            }
        }
    }
}