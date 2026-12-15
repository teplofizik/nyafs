using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.Text;
using FsFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFs.Filesystem.Xfs
{
    /// <summary>
    /// Builds a fresh, minimal XFS v5 (CRC enabled) data volume.
    ///
    /// Feature set: crc=1, finobt=0, rmapbt=0, reflink=0, inobtcount=0,
    /// bigtime=0, sparse=0, nrext64=0. Geometry: 4096-byte blocks, 512-byte
    /// sectors, 512-byte inodes, 2 allocation groups, a 1024-block internal log
    /// at the start of the last AG, 4 AGFL blocks per AG and 64-inode chunks.
    ///
    /// Data forks: inline/shortform, extent lists (up to the inode literal
    /// capacity) and bmbt (BMA3) leaves for longer extent lists. Files may span
    /// several allocation groups. Directories use shortform, a single XDB3
    /// block, XDD3 data blocks with one leaf1 block, or the node/leafn/free
    /// format. Symlinks are local while they fit the literal area, otherwise
    /// remote. Character/block devices, fifos and sockets are supported.
    ///
    /// Extended attributes use the shortform list while they fit, otherwise a
    /// v5 attribute leaf (XFS_ATTR3_LEAF_MAGIC), a node plus several leaves and
    /// remote value blocks (XFS_ATTR3_RMT_MAGIC) for values that do not fit the
    /// leaf inline area. Values up to 64 KiB are supported.
    /// </summary>
    public sealed class XfsWriter : Writer
    {
        private const int BlockSize = 4096;
        private const int SectorSize = 512;
        private const int InodeSize = 512;
        private const int InodesPerBlock = 8;
        private const int InodesPerChunk = 64;
        private const int ChunkBlocks = 8;
        private const int InopBlog = 3;
        private const int BlockLog = 12;
        private const int SectLog = 9;
        private const int AgCount = 2;
        private const int MinAgBlocks = 4096;
        private const int LogBlocks = 1024;
        private const int LogStartAgBno = 4;
        private const int AgflBlocks = 4;
        private const int InodeCoreSize = 176;
        private const int LitinoSize = InodeSize - InodeCoreSize;
        private const int ShortFormHeaderSize = 6;
        private const int DirDataHeaderSize = 64;
        private const int DirBlockLeafEntrySize = 8;
        private const int DirBlockTailSize = 8;
        private const int DirLeafAreaOffset = 8388608;
        private const int DirFreeAreaOffset = 16777216;
        private const int DirDataCapacity = BlockSize - DirDataHeaderSize - 8;
        private const int DirLeafEntryCapacity = (BlockSize - 64) / DirBlockLeafEntrySize;
        private const int DirNodeEntryCapacity = (BlockSize - 64) / 8;
        private const int DirFreeBestCapacity = (BlockSize - 64) / 2;
        private const int BmbtLeafRecordCapacity = (BlockSize - 72) / 16;
        private const int AttrShortFormMinForkBytes = 144;
        private const int AttrLeafHdrSize = 80;
        private const int AttrLeafEntrySize = 8;
        private const int AttrNodeHdrSize = 0x40;
        private const int AttrRmtHdrSize = 56;
        private const int AttrRmtPayload = BlockSize - AttrRmtHdrSize;
        private const int AttrLocalMaxEntrySize = (BlockSize >> 1) + (BlockSize >> 2);
        private const int MaxAttrValue = 65536;
        private const long MinimumImageSize = 32L << 20;
        private const long MaximumImageSize = 0x7FF00000L;
        private const int MaxShortBtreeRecords = (BlockSize - 56) / 8;
        private const int MaxInobtRecords = (BlockSize - 56) / 16;
        private const int MaxFreeExtents = MaxShortBtreeRecords;
        private const int BmbtLongHeaderSize = 72;

        private const uint SbMagic = 0x58465342;   // XFSB
        private const uint AgfMagic = 0x58414746;  // XAGF
        private const uint AgiMagic = 0x58414749;  // XAGI
        private const uint AgflMagic = 0x5841464C; // XAFL
        private const uint BnoMagic = 0x41423342;  // AB3B
        private const uint CntMagic = 0x41423343;  // AB3C
        private const uint InobtMagic = 0x49414233; // IAB3
        private const uint BmbtMagic = 0x424d4133;  // BMA3
        private const uint DirBlockMagic = 0x58444233; // XDB3
        private const uint DirDataMagic = 0x58444433;  // XDD3
        private const uint DirFreeMagic = 0x58444633;  // XDF3
        private const uint AttrLeafMagic = 0x3BEE;  // attribute leaf (v3)
        private const uint AttrRmtMagic = 0x5841524D; // XARM
        private const ushort DirLeaf1Magic = 0x3DF1;
        private const ushort DirLeafNMagic = 0x3DFF;
        private const ushort DirNodeMagic = 0x3EBE;
        private const ushort InodeMagic = 0x494E;  // IN

        private const int DirFtypeFile = 1;
        private const int DirFtypeDir = 2;
        private const int DirFtypeChar = 3;
        private const int DirFtypeBlock = 4;
        private const int DirFtypeFifo = 5;
        private const int DirFtypeSocket = 6;
        private const int DirFtypeSymLink = 7;

        private const byte AttrFlagRoot = 0x02;
        private const byte AttrFlagSecure = 0x04;

        private static readonly byte[] VolumeUuid =
        {
            0x4E, 0x79, 0x61, 0x46, 0x73, 0x58, 0x66, 0x73,
            0x5F, 0x76, 0x35, 0x5F, 0x00, 0x00, 0x00, 0x01
        };

        private enum NodeKind
        {
            File,
            Directory,
            SymLink,
            Character,
            Block,
            Fifo,
            Socket
        }

        private sealed class PlanException : Exception
        {
            public readonly bool NoSpace;

            public PlanException(string Message, bool NoSpace = false) : base(Message)
            {
                this.NoSpace = NoSpace;
            }
        }

        private sealed class Extent
        {
            public ulong StartOff;
            public ulong StartBlock;
            public uint Blocks;
        }

        private sealed class AttrInfo
        {
            public string Name;      // suffix stored on disk
            public byte[] NameBytes;
            public byte[] Value;
            public byte Flags;
            public bool Remote;
            public int NameSize;     // on-disk name/value struct size (aligned)
            public int ValueBlock;   // first logical dablk of a remote value
            public int RemoteBlocks;
            public uint Hash;
        }

        private sealed class AttrLeaf
        {
            public readonly List<AttrInfo> Entries = new List<AttrInfo>();
            public int Index;
            public int Logical;
            public int NameBytes;
            public int EntriesEnd;
            public int FirstUsed;
        }

        private sealed class AttrBlock
        {
            public int Logical;
            public ulong Fsb;
            public int Kind;         // 0 leaf, 1 node, 2 remote
            public AttrLeaf Leaf;
            public AttrInfo Remote;
            public int RemoteOffset;
            public int RemoteBytes;
        }

        private sealed class Node
        {
            public string Name;
            public string Path;
            public NodeKind Kind;
            public uint Mode;
            public uint Uid;
            public uint Gid;
            public DateTime Modified;
            public DateTime Created;
            public byte[] Content;       // file data or remote symlink target
            public byte[] LinkTarget;    // local symlink target
            public uint Rdev;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();

            public uint Ino;
            public int Nlink;

            /// <summary>First directory entry of this inode; set on the hard links that follow it.</summary>
            public Node LinkTo;
            /// <summary>Number of hard link entries that point at this inode (1 for a single name).</summary>
            public int LinkNames;

            // attributes
            public readonly List<AttrInfo> Attrs = new List<AttrInfo>();
            public int AttrServiceBytes;
            public int AttrBytes;
            public int ForkOff;
            public int DataForkBytes;
            public bool HasAttrs;

            // non-shortform attribute fork
            public int AttrFormat;       // 1 shortform, 2 extents
            public int AttrLeafCount;
            public bool AttrHasNode;
            public readonly List<AttrLeaf> AttrLeaves = new List<AttrLeaf>();
            public readonly List<AttrBlock> AttrBlocks = new List<AttrBlock>();
            public readonly List<Extent> AttrExtents = new List<Extent>();
            public int AttrDiskBlocks;
            public int AttrANextents;

            // directory layout
            public bool ShortForm;
            public int SfSize;
            public int DirFormat;        // 0 shortform, 1 XDB3, 2 leaf1, 3 node
            public List<List<DirEntryInfo>> DataBlocks;
            public List<DirEntryInfo> AllEntries;
            public List<List<DirEntryInfo>> LeafGroups;
            public int DataBlockCount;
            public int LeafCount;
            public int FreeBlockCount;
            public int LeafAreaBlocks;

            // data areas
            public readonly List<Extent> Extents = new List<Extent>();
            public readonly List<ulong> BmbtFsbs = new List<ulong>();
            public int BmbtLeafCount;

            public int DataFormat;       // 0 dev, 1 local, 2 extents, 3 btree
            public long DiSize;
            public int DiNextents;
            public int DiNblocks;
        }

        private sealed class DirEntryInfo
        {
            public string Name;
            public byte[] NameBytes;
            public uint Ino;
            public int Ftype;
            public uint Hash;
            public int SfEntrySize;
            public int SfVirtualOffset;
            public int BlockEntrySize;
            public int BlockIndex;
            public int BlockOffset;
        }

        private sealed class Chunk
        {
            public int Agno;
            public int AgBno;
            public uint StartIno;
            public int FreeCount;
        }

        private sealed class FreeRun
        {
            public int Start;
            public int Length;
        }

        private readonly long VolumeBytes;
        private readonly int MaxRunBlocks;
        private readonly bool SparseInodes;
        private readonly string Label;

        private long ImageBytes;
        private uint AgBlocks;
        private int AgBlkLog;
        private uint DBlocks;
        private uint LogStartFsb;

        private byte[] Image;
        private Node Root;
        private readonly List<Node> Nodes = new List<Node>();
        private readonly Dictionary<uint, Node> NodeByIno = new Dictionary<uint, Node>();
        private readonly List<Chunk> Chunks = new List<Chunk>();
        private readonly HashSet<uint> AllocatedInos = new HashSet<uint>();
        private bool[][] Used;
        private List<FreeRun>[] FreeRuns;

        private uint[] AgfFreeBlocks;
        private uint[] AgfLongest;
        private uint[] AgiCount;
        private uint[] AgiFreeCount;
        private uint[] AgiNewIno;
        private uint FdBlocks;
        private uint TotalInodes;
        private uint TotalFreeInodes;

        public XfsWriter(long VolumeBytes) : this(VolumeBytes, 0)
        {
        }

        /// <summary>
        /// Test hook: cap the number of blocks in one allocation run so that the
        /// multi-extent / bmbt code paths can be exercised deterministically.
        /// 0 means "no cap" (normal behaviour).
        /// </summary>
        internal XfsWriter(long VolumeBytes, int MaxRunBlocks) : this(VolumeBytes, MaxRunBlocks, false, null)
        {
        }

        /// <summary>
        /// Full constructor used by the filesystem plugin. <paramref name="SparseInodes"/>
        /// enables the v5 sparse-inode feature (XFS_SB_FEAT_INCOMPAT_SPINODES) while
        /// still writing dense 64-inode chunks; <paramref name="Label"/> is the
        /// 12-byte volume label.
        /// </summary>
        public XfsWriter(long VolumeBytes, int MaxRunBlocks, bool SparseInodes, string Label)
        {
            this.VolumeBytes = VolumeBytes;
            this.MaxRunBlocks = MaxRunBlocks;
            this.SparseInodes = SparseInodes;
            this.Label = Label ?? "";
        }

        public override bool HasRawStreamData => Image != null;

        public override byte[] RawStream => Image;

        /// <summary>
        /// Pick a target size. XFS needs at least two 16 MiB AGs, so the floor is
        /// 32 MiB; the size is rounded up to a whole number of blocks per AG.
        /// </summary>
        public static long ImageSize(LinuxFilesystem Fs)
        {
            long Size = (Fs != null) ? Fs.FsSize : 0;
            if (Size <= 0)
            {
                long Content = 0;
                if (Fs != null)
                    Content = ContentSize(Fs.Fs.Root);

                Size = Content + (8L << 20);
            }

            const long Step = 2L * BlockSize;
            Size = ((Size + Step - 1) / Step) * Step;

            if (Size < MinimumImageSize)
                Size = MinimumImageSize;

            return Size;
        }

        private static long ContentSize(Dir Dir)
        {
            long Result = BlockSize;
            foreach (var Item in Dir.Items)
            {
                if (Item is Dir Child)
                    Result += ContentSize(Child);
                else if (Item is FsFile File)
                    Result += ((File.Content?.LongLength ?? 0) + BlockSize - 1) & ~(long)(BlockSize - 1);
            }
            return Result;
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            if (!TryPlan(Fs, out string Error))
            {
                Log.Error(0, Error);
                return false;
            }
            return true;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (Fs == null)
                throw new ArgumentNullException(nameof(Fs));

            long Total = VolumeBytes;
            for (int Attempt = 0; Attempt < 6; Attempt++)
            {
                if (Total > MaximumImageSize)
                    throw new InvalidOperationException("XFS images larger than 2 GiB are not supported");

                try
                {
                    Plan(Fs, Total);
                    Materialize();
                    return;
                }
                catch (PlanException E) when (E.NoSpace && (Fs.FsSize <= 0) && (Attempt < 5))
                {
                    Total *= 2;
                }
                catch (PlanException E)
                {
                    throw new InvalidOperationException(E.Message);
                }
            }

            throw new InvalidOperationException("XFS image is too small for the requested files");
        }

        private bool TryPlan(LinuxFilesystem Fs, out string Error) =>
            TryPlan(Fs, VolumeBytes, out Error);

        private bool TryPlan(LinuxFilesystem Fs, long Size, out string Error)
        {
            try
            {
                Plan(Fs, Size);
                Error = null;
                return true;
            }
            catch (PlanException E)
            {
                Error = E.Message;
                return false;
            }
        }

        private void Plan(LinuxFilesystem Fs, long Size)
        {
            Image = null;
            Nodes.Clear();
            NodeByIno.Clear();
            Chunks.Clear();
            AllocatedInos.Clear();

            SetupGeometry(Size);
            Collect(Fs);
            InitBitmaps();
            AllocateChunks();
            AssignInodes();
            PrepareForks();
            AllocateData();
            BuildFreeSpace();
        }

        // ---------------------------------------------------------------- geometry

        private void SetupGeometry(long Size)
        {
            if (Size <= 0)
                throw new PlanException("XFS image size must be positive");

            if (Size > MaximumImageSize)
                throw new PlanException("XFS images larger than 2 GiB are not supported");

            long Blocks = Size / BlockSize;
            if ((Blocks % AgCount) != 0)
                Blocks -= (Blocks % AgCount);
            if (Blocks <= 0)
                throw new PlanException("XFS image is too small");

            uint PerAg = (uint)(Blocks / AgCount);
            if (PerAg < MinAgBlocks)
                throw new PlanException("XFS image is too small: each of the 2 allocation groups must be at least 16 MiB (32 MiB total)");

            int Log = 0;
            while ((1u << Log) < PerAg)
                Log++;
            if ((Log + InopBlog) >= 31)
                throw new PlanException("XFS allocation group is too large for the inode number space");

            if ((uint)(LogStartAgBno + LogBlocks + AgflBlocks) > PerAg)
                throw new PlanException("XFS allocation group is too small for the internal log");

            AgBlocks = PerAg;
            AgBlkLog = Log;
            DBlocks = PerAg * AgCount;
            ImageBytes = (long)DBlocks * BlockSize;
            LogStartFsb = ((uint)1 << AgBlkLog) + LogStartAgBno;
        }

        // ------------------------------------------------------------------ model

        private void Collect(LinuxFilesystem Fs)
        {
            var Hardlinks = new Dictionary<ulong, Node>();

            Root = new Node
            {
                Name = "",
                Path = "",
                Kind = NodeKind.Directory,
                Mode = Fs.Fs.Root.FullMode,
                Uid = Fs.Fs.Root.User,
                Gid = Fs.Fs.Root.Group,
                Created = Fs.Fs.Root.Created,
                Modified = Fs.Fs.Root.Modified
            };

            CopyAttrs(Fs.Fs.Root, Root);
            Nodes.Add(Root);
            CollectDir(Fs.Fs.Root, Root, Hardlinks);

            foreach (var Node in Nodes)
            {
                if (Node.LinkTo != null)
                    Node.LinkTo.LinkNames++;

                if (Node.Kind != NodeKind.Directory)
                    continue;

                int Subdirs = 0;
                foreach (var Child in Node.Children)
                    if (Child.Kind == NodeKind.Directory)
                        Subdirs++;
                Node.Nlink = 2 + Subdirs;
            }

            foreach (var Node in Nodes)
            {
                if ((Node.Kind != NodeKind.Directory) && (Node.LinkTo == null))
                    Node.Nlink = 1 + Node.LinkNames;
            }
        }

        private static void CopyAttrs(FilesystemItem Item, Node Target)
        {
            if ((Item?.Xattrs == null) || (Item.Xattrs.Count == 0))
                return;

            var Keys = new List<string>(Item.Xattrs.Keys);
            Keys.Sort(StringComparer.Ordinal);

            foreach (var Key in Keys)
                Target.Attrs.Add(new AttrInfo { Name = Key, Value = Item.Xattrs[Key] ?? Array.Empty<byte>() });
        }

        private void CollectDir(Dir Dir, Node Parent, Dictionary<ulong, Node> Hardlinks)
        {
            var Names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var Item in Dir.Items)
            {
                string Name = Item.ShortFilename;
                if ((Name.Length == 0) || (Name == ".") || (Name == ".."))
                    continue;

                if (Name.IndexOf('/') >= 0)
                    throw new PlanException("XFS name contains '/': " + Name);
                if (Encoding.UTF8.GetByteCount(Name) > 255)
                    throw new PlanException("XFS name is longer than 255 bytes: " + Name);
                if (!Names.Add(Name))
                    throw new PlanException("XFS duplicate name: " + Name);

                // Directories cannot be hard linked; refuse instead of silently duplicating it.
                if ((Item.ItemType == FilesystemItemType.Directory) && Item.HardlinkId.HasValue)
                    throw new PlanException("XFS hard links of directories are not supported: " + Name);

                // A hard link is a second directory entry for an already written inode: it gets a
                // node for the name only, no inode number, content or extents of its own.
                ulong? LinkId = null;
                if ((Item.ItemType != FilesystemItemType.Directory) && Item.HardlinkId.HasValue)
                {
                    if (Hardlinks.TryGetValue(Item.HardlinkId.Value, out Node First))
                    {
                        var Link = new Node
                        {
                            Name = Name,
                            Path = String.IsNullOrEmpty(Parent.Path) ? Name : Parent.Path + "/" + Name,
                            Parent = Parent,
                            Kind = First.Kind,
                            Mode = First.Mode,
                            Uid = First.Uid,
                            Gid = First.Gid,
                            Created = Item.Created,
                            Modified = Item.Modified,
                            LinkTo = First
                        };

                        Parent.Children.Add(Link);
                        Nodes.Add(Link);
                        continue;
                    }

                    // First name of this inode: build it normally and remember it for the links.
                    LinkId = Item.HardlinkId;
                }

                var Node = new Node
                {
                    Name = Name,
                    Path = String.IsNullOrEmpty(Parent.Path) ? Name : Parent.Path + "/" + Name,
                    Parent = Parent,
                    Mode = Item.FullMode,
                    Uid = Item.User,
                    Gid = Item.Group,
                    Created = Item.Created,
                    Modified = Item.Modified
                };

                CopyAttrs(Item, Node);

                switch (Item.ItemType)
                {
                    case FilesystemItemType.Directory:
                        Node.Kind = NodeKind.Directory;
                        Parent.Children.Add(Node);
                        Nodes.Add(Node);
                        CollectDir((Dir)Item, Node, Hardlinks);
                        break;

                    case FilesystemItemType.File:
                        Node.Kind = NodeKind.File;
                        Node.Content = (Item as FsFile)?.Content ?? Array.Empty<byte>();
                        Parent.Children.Add(Node);
                        Nodes.Add(Node);
                        break;

                    case FilesystemItemType.SymLink:
                        Node.Kind = NodeKind.SymLink;
                        Node.LinkTarget = Encoding.UTF8.GetBytes((Item as SymLink)?.Target ?? "");
                        Parent.Children.Add(Node);
                        Nodes.Add(Node);
                        break;

                    case FilesystemItemType.Character:
                        {
                            var Dev = (NyaFs.Filesystem.Universal.Items.Char)Item;
                            Node.Kind = NodeKind.Character;
                            Node.Rdev = EncodeRdev(Dev.Major, Dev.Minor);
                            Parent.Children.Add(Node);
                            Nodes.Add(Node);
                        }
                        break;

                    case FilesystemItemType.Block:
                        {
                            var Dev = (Block)Item;
                            Node.Kind = NodeKind.Block;
                            Node.Rdev = EncodeRdev(Dev.Major, Dev.Minor);
                            Parent.Children.Add(Node);
                            Nodes.Add(Node);
                        }
                        break;

                    case FilesystemItemType.Fifo:
                        Node.Kind = NodeKind.Fifo;
                        Parent.Children.Add(Node);
                        Nodes.Add(Node);
                        break;

                    case FilesystemItemType.Socket:
                        Node.Kind = NodeKind.Socket;
                        Parent.Children.Add(Node);
                        Nodes.Add(Node);
                        break;

                    default:
                        throw new PlanException($"XFS writer has no entry for {Item.ItemType} ({Name})");
                }

                if (LinkId.HasValue)
                    Hardlinks[LinkId.Value] = Node;
            }
        }

        private static uint EncodeRdev(uint Major, uint Minor)
        {
            if (Major > 0x3FFF)
                throw new PlanException("XFS device major number is larger than 14 bits");
            if (Minor > 0x3FFFF)
                throw new PlanException("XFS device minor number is larger than 18 bits");

            return (Major << 18) | Minor;
        }

        // ------------------------------------------------------------ block layout

        private void InitBitmaps()
        {
            Used = new bool[AgCount][];
            for (int Ag = 0; Ag < AgCount; Ag++)
                Used[Ag] = new bool[AgBlocks];

            // AG0: superblock/AGF/AGI/AGFL (blocks 0..7), first inode chunk 8..15.
            for (int I = 0; I < 16; I++)
                Used[0][I] = true;

            // AG1: superblock/AGF/AGI/AGFL (0..3), internal log, AGFL.
            for (int I = 0; I < 4; I++)
                Used[1][I] = true;
            for (int I = 0; I < LogBlocks; I++)
                Used[1][LogStartAgBno + I] = true;
            for (int I = 0; I < AgflBlocks; I++)
                Used[1][LogStartAgBno + LogBlocks + I] = true;
        }

        private void AllocateChunks()
        {
            int Needed = 2 + Nodes.Count;
            int Count = (Needed + InodesPerChunk - 1) / InodesPerChunk;

            var First = new Chunk { Agno = 0, AgBno = 8 };
            Chunks.Add(First);

            for (int I = 1; I < Count; I++)
            {
                if (!TryAllocateChunk(out int Ag, out int AgBno))
                    throw new PlanException("XFS image has no space for the inode chunks", true);

                Chunks.Add(new Chunk { Agno = Ag, AgBno = AgBno });
            }

            foreach (var Chunk in Chunks)
                Chunk.StartIno = (uint)(((uint)Chunk.Agno << (AgBlkLog + InopBlog)) + ((uint)Chunk.AgBno << InopBlog));
        }

        private bool TryAllocateChunk(out int Ag, out int AgBno)
        {
            for (int A = 0; A < AgCount; A++)
            {
                for (int B = 0; (B + ChunkBlocks) <= AgBlocks; B += ChunkBlocks)
                {
                    bool Free = true;
                    for (int I = 0; I < ChunkBlocks; I++)
                        if (Used[A][B + I]) { Free = false; break; }

                    if (!Free)
                        continue;

                    for (int I = 0; I < ChunkBlocks; I++)
                        Used[A][B + I] = true;

                    Ag = A;
                    AgBno = B;
                    return true;
                }
            }

            Ag = -1;
            AgBno = -1;
            return false;
        }

        private void AssignInodes()
        {
            var Free = new List<uint>();
            foreach (var Chunk in Chunks)
            {
                for (int Slot = 0; Slot < InodesPerChunk; Slot++)
                {
                    uint Ino = Chunk.StartIno + (uint)Slot;
                    if ((Ino == 64) || (Ino == 65) || (Ino == 66))
                        continue;

                    Free.Add(Ino);
                }
            }

            Root.Ino = 64;
            NodeByIno[Root.Ino] = Root;
            AllocatedInos.Add(Root.Ino);

            int Next = 0;
            foreach (var Node in Nodes)
            {
                if (Node == Root)
                    continue;

                // A hard link shares the inode of its first name; no new inode number is used.
                if (Node.LinkTo != null)
                {
                    Node.Ino = Node.LinkTo.Ino;
                    continue;
                }

                if (Next >= Free.Count)
                    throw new PlanException("XFS image has no free inodes for the requested files");

                Node.Ino = Free[Next++];
                NodeByIno[Node.Ino] = Node;
                AllocatedInos.Add(Node.Ino);
            }

            AllocatedInos.Add(65);
            AllocatedInos.Add(66);
        }

        // ------------------------------------------------------------------ forks

        private void PrepareForks()
        {
            foreach (var Node in Nodes)
            {
                // The inode belongs to the first name of a hard link group.
                if (Node.LinkTo != null)
                    continue;

                PrepareAttributes(Node);

                switch (Node.Kind)
                {
                    case NodeKind.File:
                        break;

                    case NodeKind.SymLink:
                        if (Node.LinkTarget.Length <= Node.DataForkBytes)
                            Node.DataFormat = 1;
                        else
                        {
                            if (Node.LinkTarget.Length > BlockSize - 56)
                                throw new PlanException($"XFS remote symlink '{Node.Path}' is longer than 4040 bytes");

                            Node.Content = Node.LinkTarget;
                        }
                        break;

                    case NodeKind.Directory:
                        PrepareDirectory(Node);
                        break;

                    case NodeKind.Character:
                    case NodeKind.Block:
                    case NodeKind.Fifo:
                    case NodeKind.Socket:
                        Node.DataFormat = 0;
                        if (!Node.HasAttrs)
                        {
                            Node.DataForkBytes = 8;
                            Node.ForkOff = 1;
                            Node.AttrBytes = LitinoSize - 8;
                        }
                        if (Node.HasAttrs && (Node.AttrServiceBytes > Node.AttrBytes))
                            throw new PlanException($"XFS attributes of '{Node.Path}' do not fit the device inode");
                        break;
                }
            }
        }

        private void PrepareAttributes(Node Node)
        {
            if (Node.Attrs.Count == 0)
            {
                Node.HasAttrs = false;
                Node.AttrServiceBytes = 0;
                Node.AttrBytes = 0;
                Node.ForkOff = 0;
                Node.AttrFormat = 0;
                Node.DataForkBytes = LitinoSize - (IsDeviceNode(Node) ? 8 : 0);
                return;
            }

            Node.HasAttrs = true;

            long Total = 4;
            bool ShortFormPossible = true;
            foreach (var Attr in Node.Attrs)
            {
                SplitAttrName(Node.Path, Attr);

                if (Attr.NameBytes.Length > 255)
                    throw new PlanException($"XFS attribute name '{Attr.Name}' is longer than 255 bytes");
                if (Attr.Value.Length > MaxAttrValue)
                    throw new PlanException($"XFS attribute value of '{Attr.Name}' is larger than 64 KiB");

                if (Attr.Value.Length > 255)
                    ShortFormPossible = false;

                Total += 3 + Attr.NameBytes.Length + Attr.Value.Length;
            }

            bool FixedData = IsDeviceNode(Node);

            if (ShortFormPossible && (Total <= LitinoSize))
            {
                int AttrBytes = FixedData
                    ? LitinoSize - 8
                    : ((Total <= AttrShortFormMinForkBytes) ? AttrShortFormMinForkBytes : Align8((int)Total));

                if (Total <= AttrBytes)
                {
                    int DataBytes = LitinoSize - AttrBytes;
                    if (DataBytes < 8)
                        ShortFormPossible = false;
                    else
                    {
                        Node.AttrFormat = 1;
                        Node.AttrServiceBytes = (int)Total;
                        Node.AttrBytes = AttrBytes;
                        Node.DataForkBytes = DataBytes;
                        Node.ForkOff = DataBytes / 8;
                        return;
                    }
                }
            }

            PrepareAttributeFork(Node, FixedData);
        }

        private static bool IsDeviceNode(Node Node) =>
            (Node.Kind == NodeKind.Character) || (Node.Kind == NodeKind.Block) ||
            (Node.Kind == NodeKind.Fifo) || (Node.Kind == NodeKind.Socket);

        /// <summary>
        /// Lay out a non-shortform attribute fork: hash-sorted entries packed into
        /// one or more v3 attribute leaves (with a node block when more than one
        /// leaf is needed) and remote value blocks for values that do not fit the
        /// leaf inline area.
        /// </summary>
        private void PrepareAttributeFork(Node Node, bool FixedData)
        {
            var Sorted = new List<AttrInfo>(Node.Attrs);
            foreach (var Attr in Sorted)
            {
                int LocalSize = Align4(3 + Attr.NameBytes.Length + Attr.Value.Length);
                Attr.Hash = HashName(Attr.NameBytes);
                Attr.Remote = (LocalSize >= AttrLocalMaxEntrySize) || (Attr.Value.Length > MaxAttrValue);
                Attr.NameSize = Attr.Remote
                    ? Align4(11 + Attr.NameBytes.Length)
                    : LocalSize;
                Attr.RemoteBlocks = Attr.Remote
                    ? (Attr.Value.Length + AttrRmtPayload - 1) / AttrRmtPayload
                    : 0;
            }

            Sorted.Sort((A, B) =>
            {
                int C = A.Hash.CompareTo(B.Hash);
                if (C != 0) return C;
                return String.CompareOrdinal(A.Name, B.Name);
            });

            Node.Attrs.Clear();
            Node.Attrs.AddRange(Sorted);

            var Leaves = new List<AttrLeaf>();
            AttrLeaf Current = null;

            int BlockCount = 0;
            foreach (var Attr in Sorted)
            {
                int Count = (Current?.Entries.Count ?? 0) + 1;
                int Names = (Current?.NameBytes ?? 0) + Attr.NameSize;
                int EntriesEnd = AttrLeafHdrSize + Count * AttrLeafEntrySize;
                int FirstUsed = BlockSize - Names;

                if ((Current == null) || (EntriesEnd > FirstUsed))
                {
                    Current = new AttrLeaf();
                    Leaves.Add(Current);

                    Count = 1;
                    Names = Attr.NameSize;
                    EntriesEnd = AttrLeafHdrSize + AttrLeafEntrySize;
                    FirstUsed = BlockSize - Names;
                }

                if (EntriesEnd > FirstUsed)
                    throw new PlanException($"XFS attribute set of '{Node.Path}' is too large for an attribute leaf block");

                Current.Entries.Add(Attr);
                Current.NameBytes = Names;
                Current.EntriesEnd = EntriesEnd;
                Current.FirstUsed = FirstUsed;
                BlockCount += Attr.RemoteBlocks;
            }

            if (Leaves.Count == 0)
                throw new PlanException($"XFS attribute set of '{Node.Path}' is empty");

            bool HasNode = Leaves.Count > 1;
            int TotalBlocks = BlockCount + Leaves.Count + (HasNode ? 1 : 0);

            Node.AttrLeafCount = Leaves.Count;
            Node.AttrHasNode = HasNode;
            Node.AttrLeaves.Clear();
            Node.AttrLeaves.AddRange(Leaves);
            Node.AttrBlocks.Clear();
            Node.AttrExtents.Clear();
            Node.AttrDiskBlocks = TotalBlocks;

            AllocateAttrSpace(Node, TotalBlocks);

            int Logical = 0;
            if (HasNode)
            {
                Node.AttrBlocks.Add(new AttrBlock
                {
                    Logical = Logical,
                    Fsb = AttrFsb(Node, Logical),
                    Kind = 1
                });
                Logical++;
            }

            for (int Index = 0; Index < Leaves.Count; Index++)
            {
                var Leaf = Leaves[Index];
                Leaf.Index = Index;
                Leaf.Logical = Logical;
                Node.AttrBlocks.Add(new AttrBlock
                {
                    Logical = Logical,
                    Fsb = AttrFsb(Node, Logical),
                    Kind = 0,
                    Leaf = Leaf
                });
                Logical++;
            }

            foreach (var Attr in Sorted)
            {
                if (!Attr.Remote)
                    continue;

                Attr.ValueBlock = Logical;
                for (int I = 0; I < Attr.RemoteBlocks; I++)
                {
                    int Offset = I * AttrRmtPayload;
                    int Bytes = Math.Min(AttrRmtPayload, Attr.Value.Length - Offset);
                    Node.AttrBlocks.Add(new AttrBlock
                    {
                        Logical = Logical,
                        Fsb = AttrFsb(Node, Logical),
                        Kind = 2,
                        Remote = Attr,
                        RemoteOffset = Offset,
                        RemoteBytes = Bytes
                    });
                    Logical++;
                }
            }

            int ANextents = Node.AttrExtents.Count;
            int ForkOff;

            if (FixedData)
            {
                if (ANextents * 16 > LitinoSize - 8)
                    throw new PlanException($"XFS attributes of '{Node.Path}' need too many extents for the device inode");

                ForkOff = 1;
            }
            else
            {
                if (ANextents * 16 <= LitinoSize - AttrShortFormMinForkBytes)
                    ForkOff = AttrShortFormMinForkBytes / 8;
                else
                    ForkOff = (ANextents * 16 + 7) / 8;

                // Keep at least 24 bytes for the data fork.
                if (ForkOff > (LitinoSize - 24) / 8)
                    throw new PlanException($"XFS attributes of '{Node.Path}' need too many extents for the inode");
            }

            Node.AttrFormat = 2;
            Node.AttrANextents = ANextents;
            Node.AttrBytes = LitinoSize - ForkOff * 8;
            Node.ForkOff = ForkOff;
            Node.DataForkBytes = ForkOff * 8;
        }

        private void AllocateAttrSpace(Node Node, int Blocks)
        {
            int Done = 0;
            while (Done < Blocks)
            {
                int Want = Blocks - Done;
                if (MaxRunBlocks > 0)
                    Want = Math.Min(Want, MaxRunBlocks);

                if (!FindLargestRun(out int Ag, out int Start, out int Length))
                    throw new PlanException($"XFS image has no free space for the attributes of '{Node.Path}'", true);

                int Take = Math.Min(Want, Length);
                for (int I = 0; I < Take; I++)
                    Used[Ag][Start + I] = true;

                AddAttrExtent(Node, (ulong)Done,
                    ((ulong)Ag << AgBlkLog) | (ulong)Start, (uint)Take);

                Done += Take;
            }
        }

        private static void AddAttrExtent(Node Node, ulong Logical, ulong Fsb, uint Blocks)
        {
            if (Node.AttrExtents.Count > 0)
            {
                var Last = Node.AttrExtents[Node.AttrExtents.Count - 1];
                if ((Last.StartOff + Last.Blocks == Logical) && (Last.StartBlock + Last.Blocks == Fsb))
                {
                    Last.Blocks += Blocks;
                    return;
                }
            }

            Node.AttrExtents.Add(new Extent { StartOff = Logical, StartBlock = Fsb, Blocks = Blocks });
        }

        private static ulong AttrFsb(Node Node, int Logical)
        {
            foreach (var Extent in Node.AttrExtents)
            {
                if ((Logical >= (int)Extent.StartOff) && (Logical < (int)(Extent.StartOff + Extent.Blocks)))
                    return Extent.StartBlock + (ulong)(Logical - (int)Extent.StartOff);
            }

            throw new PlanException($"XFS internal error: missing attribute block {Logical} for '{Node.Path}'");
        }

        private static int Align4(int Value) => (Value + 3) & ~3;

        private static void SplitAttrName(string Path, AttrInfo Attr)
        {
            string Name = Attr.Name;
            string Suffix;
            byte Flags;

            if (Name.StartsWith("user.", StringComparison.Ordinal))
            {
                Suffix = Name.Substring(5);
                Flags = 0;
            }
            else if (Name.StartsWith("trusted.", StringComparison.Ordinal))
            {
                Suffix = Name.Substring(8);
                Flags = AttrFlagRoot;
            }
            else if (Name.StartsWith("security.", StringComparison.Ordinal))
            {
                Suffix = Name.Substring(9);
                Flags = AttrFlagSecure;
            }
            else
            {
                throw new PlanException($"XFS attribute namespace of '{Name}' on '{Path}' is not supported (user./trusted./security.)");
            }

            if (Suffix.Length == 0)
                throw new PlanException($"XFS attribute name '{Name}' on '{Path}' has an empty suffix");

            Attr.Name = Suffix;
            Attr.NameBytes = Encoding.UTF8.GetBytes(Suffix);
            Attr.Flags = Flags;
        }

        // ------------------------------------------------------------ directories

        private void PrepareDirectory(Node Dir)
        {
            // Children sorted by hash so that data blocks, leaf entries and the
            // shortform layout are deterministic.
            var Children = new List<DirEntryInfo>();
            foreach (var Child in Dir.Children)
            {
                var Data = Encoding.UTF8.GetBytes(Child.Name);
                Children.Add(new DirEntryInfo
                {
                    Name = Child.Name,
                    NameBytes = Data,
                    Ino = Child.Ino,
                    Ftype = FtypeOf(Child.Kind),
                    Hash = HashName(Data)
                });
            }

            Children.Sort((A, B) =>
            {
                int C = A.Hash.CompareTo(B.Hash);
                if (C != 0) return C;
                return String.CompareOrdinal(A.Name, B.Name);
            });

            int SfSize = ShortFormHeaderSize;
            int VirtualOffset = 0x60;
            foreach (var Entry in Children)
            {
                Entry.SfEntrySize = 8 + Entry.NameBytes.Length;
                Entry.SfVirtualOffset = VirtualOffset;
                VirtualOffset += BlockEntrySize(Entry.NameBytes.Length);
                SfSize += Entry.SfEntrySize;
            }

            Dir.SfSize = SfSize;
            Dir.ShortForm = SfSize <= Dir.DataForkBytes;

            if (Dir.ShortForm)
            {
                Dir.DirFormat = 0;
                Dir.AllEntries = Children;
                return;
            }

            // Data blocks: "." and ".." first, then children in hash order.
            var All = new List<DirEntryInfo>();
            All.Add(new DirEntryInfo
            {
                Name = ".",
                NameBytes = new byte[] { (byte)'.' },
                Ino = Dir.Ino,
                Ftype = DirFtypeDir,
                Hash = HashName(new byte[] { (byte)'.' })
            });
            All.Add(new DirEntryInfo
            {
                Name = "..",
                NameBytes = new byte[] { (byte)'.', (byte)'.' },
                Ino = (Dir.Parent != null) ? Dir.Parent.Ino : Dir.Ino,
                Ftype = DirFtypeDir,
                Hash = HashName(new byte[] { (byte)'.', (byte)'.' })
            });
            All.AddRange(Children);

            var Blocks = new List<List<DirEntryInfo>>();
            var Current = new List<DirEntryInfo>();
            int Used = 0;

            foreach (var Entry in All)
            {
                Entry.BlockEntrySize = BlockEntrySize(Entry.NameBytes.Length);
                if ((Current.Count > 0) && ((Used + Entry.BlockEntrySize) > DirDataCapacity))
                {
                    Blocks.Add(Current);
                    Current = new List<DirEntryInfo>();
                    Used = 0;
                }

                Entry.BlockIndex = Blocks.Count;
                Entry.BlockOffset = DirDataHeaderSize + Used;
                Used += Entry.BlockEntrySize;
                Current.Add(Entry);
            }
            Blocks.Add(Current);

            Dir.AllEntries = All;
            Dir.DataBlocks = Blocks;
            Dir.DataBlockCount = Blocks.Count;

            int Count = All.Count;
            int D = Blocks.Count;

            // Single XDB3 block (data entries + inline leaf + tail)?
            if ((D == 1) && (DirDataHeaderSize + (long)Used + Count * DirBlockLeafEntrySize + DirBlockTailSize <= BlockSize))
            {
                Dir.DirFormat = 1;
                Dir.LeafAreaBlocks = 0;
                Dir.LeafCount = 0;
                Dir.FreeBlockCount = 0;
                return;
            }

            // One leaf1 block holding all leaf entries and the bests array?
            if (DirDataHeaderSize + (long)Count * DirBlockLeafEntrySize + 2L * D + 4 <= BlockSize)
            {
                Dir.DirFormat = 2;
                Dir.LeafAreaBlocks = 1;
                Dir.LeafCount = 0;
                Dir.FreeBlockCount = 0;
                return;
            }

            int Leaves = (Count + DirLeafEntryCapacity - 4 - 1) / (DirLeafEntryCapacity - 4);
            if (Leaves > DirNodeEntryCapacity)
                throw new PlanException($"XFS directory '{Dir.Path}' is too large: the directory leaf index would need more than two levels");

            // Build the exact leaf split now so allocation and serialisation use
            // the same number of leaf blocks (hash collision groups are kept in
            // one leaf, which can only add leaves, never remove them).
            var SortedEntries = new List<DirEntryInfo>(All);
            SortedEntries.Sort((A, B) =>
            {
                int C = A.Hash.CompareTo(B.Hash);
                if (C != 0) return C;
                C = String.CompareOrdinal(A.Name, B.Name);
                if (C != 0) return C;
                return A.BlockIndex.CompareTo(B.BlockIndex);
            });

            var Groups = new List<List<DirEntryInfo>>();
            int Pos = 0;
            while (Pos < SortedEntries.Count)
            {
                int Take = Math.Min(DirLeafEntryCapacity - 4, SortedEntries.Count - Pos);
                while ((Pos + Take < SortedEntries.Count) &&
                       (SortedEntries[Pos + Take - 1].Hash == SortedEntries[Pos + Take].Hash))
                    Take++;

                if (Take > DirLeafEntryCapacity)
                    throw new PlanException($"XFS directory '{Dir.Path}' has a hash collision group too large for a leaf block");

                Groups.Add(SortedEntries.GetRange(Pos, Take));
                Pos += Take;
            }

            if (Groups.Count > DirNodeEntryCapacity)
                throw new PlanException($"XFS directory '{Dir.Path}' is too large: the directory leaf index would need more than two levels");

            Dir.LeafGroups = Groups;
            Dir.LeafCount = Groups.Count;

            int FreeBlocks = (D + DirFreeBestCapacity - 1) / DirFreeBestCapacity;

            Dir.DirFormat = 3;
            Dir.LeafAreaBlocks = 1 + Dir.LeafCount;
            Dir.FreeBlockCount = FreeBlocks;
        }

        private static int FtypeOf(NodeKind Kind)
        {
            switch (Kind)
            {
                case NodeKind.File: return DirFtypeFile;
                case NodeKind.Directory: return DirFtypeDir;
                case NodeKind.Character: return DirFtypeChar;
                case NodeKind.Block: return DirFtypeBlock;
                case NodeKind.Fifo: return DirFtypeFifo;
                case NodeKind.Socket: return DirFtypeSocket;
                case NodeKind.SymLink: return DirFtypeSymLink;
                default: return DirFtypeFile;
            }
        }

        private static int BlockEntrySize(int NameLength) => Align8(12 + NameLength);

        // ------------------------------------------------------------- allocation

        private void AllocateData()
        {
            foreach (var Node in Nodes)
            {
                // Hard links own no data: content and extents stay in the first name's inode.
                if (Node.LinkTo != null)
                    continue;

                switch (Node.Kind)
                {
                    case NodeKind.Directory:
                        if (Node.ShortForm)
                            break;

                        AllocateArea(Node, Node.DataBlockCount, 0);
                        if (Node.DirFormat == 2)
                            AllocateArea(Node, 1, DirLeafAreaOffset);
                        else if (Node.DirFormat == 3)
                        {
                            AllocateArea(Node, Node.LeafAreaBlocks, DirLeafAreaOffset);
                            if (Node.FreeBlockCount > 0)
                                AllocateArea(Node, Node.FreeBlockCount, DirFreeAreaOffset);
                        }
                        break;

                    case NodeKind.File:
                    case NodeKind.SymLink:
                        {
                            long Length = Node.Content?.LongLength ?? 0;
                            if (Length <= 0)
                                break;

                            long Blocks = (Length + BlockSize - 1) / BlockSize;
                            if (Blocks > int.MaxValue)
                                throw new PlanException($"XFS entry '{Node.Path}' is too large");

                            AllocateArea(Node, (int)Blocks, 0);
                        }
                        break;
                }

                FinishDataFork(Node);
            }
        }

        private void AllocateArea(Node Node, int Blocks, ulong LogicalBase)
        {
            int Done = 0;
            while (Done < Blocks)
            {
                int Want = Blocks - Done;
                if (MaxRunBlocks > 0)
                    Want = Math.Min(Want, MaxRunBlocks);

                if (!FindLargestRun(out int Ag, out int Start, out int Length))
                    throw new PlanException(
                        $"XFS image has no free space for '{Node.Path}'", true);

                int Take = Math.Min(Want, Length);
                for (int I = 0; I < Take; I++)
                    Used[Ag][Start + I] = true;

                Node.Extents.Add(new Extent
                {
                    StartOff = LogicalBase + (ulong)Done,
                    StartBlock = ((ulong)Ag << AgBlkLog) | (ulong)Start,
                    Blocks = (uint)Take
                });

                Done += Take;
            }
        }

        private bool FindLargestRun(out int Ag, out int Start, out int Length)
        {
            Ag = -1;
            Start = -1;
            Length = 0;

            for (int A = 0; A < AgCount; A++)
            {
                int Run = 0;
                for (int B = 0; B < AgBlocks; B++)
                {
                    if (Used[A][B])
                    {
                        Run = 0;
                        continue;
                    }

                    Run++;
                    if (Run > Length)
                    {
                        Length = Run;
                        Ag = A;
                        Start = B - Run + 1;
                    }
                }
            }

            return Length > 0;
        }

        private void FinishDataFork(Node Node)
        {
            Node.Extents.Sort((A, B) => A.StartOff.CompareTo(B.StartOff));
            Node.DiNextents = Node.Extents.Count;

            bool LocalSymlink = (Node.Kind == NodeKind.SymLink) && (Node.Content == null) &&
                                (Node.LinkTarget != null) && (Node.LinkTarget.Length <= Node.DataForkBytes);

            if (LocalSymlink)
            {
                Node.DataFormat = 1;
            }
            else if ((Node.Kind == NodeKind.Character) || (Node.Kind == NodeKind.Block) ||
                     (Node.Kind == NodeKind.Fifo) || (Node.Kind == NodeKind.Socket))
            {
                Node.DataFormat = 0;
            }
            else if ((Node.Kind == NodeKind.Directory) && Node.ShortForm)
            {
                Node.DataFormat = 1;
            }
            else
            {
                Node.DataFormat = 2;

                int InlineCapacity = Node.DataForkBytes / 16;
                if ((Node.Extents.Count > 0) && (Node.Extents.Count > InlineCapacity))
                {
                    if (Node.DataForkBytes < 20)
                        throw new PlanException($"XFS entry '{Node.Path}' needs a btree data fork but the inode has no room for it");

                    int MaxRecords = (Node.DataForkBytes - 4) / 16;
                    int Leaves = (Node.Extents.Count + BmbtLeafRecordCapacity - 1) / BmbtLeafRecordCapacity;
                    if (Leaves > MaxRecords)
                        throw new PlanException(
                            $"XFS entry '{Node.Path}' has too many extents for the inode btree root ({Node.Extents.Count} extents)");

                    Node.BmbtLeafCount = Leaves;

                    for (int I = 0; I < Leaves; I++)
                        Node.BmbtFsbs.Add(AllocateSingleBlock());

                    Node.DataFormat = 3;
                }
            }

            // Size / block counters.
            switch (Node.Kind)
            {
                case NodeKind.Directory:
                    Node.DiSize = Node.ShortForm ? Node.SfSize
                        : (Node.DirFormat == 1) ? BlockSize
                        : (long)Node.DataBlockCount * BlockSize;
                    break;

                case NodeKind.File:
                    Node.DiSize = Node.Content?.LongLength ?? 0;
                    break;

                case NodeKind.SymLink:
                    Node.DiSize = Node.LinkTarget?.LongLength ?? 0;
                    break;

                default:
                    Node.DiSize = 0;
                    break;
            }

            int Blocks = 0;
            foreach (var Extent in Node.Extents)
                Blocks += (int)Extent.Blocks;

            Node.DiNblocks = Blocks + Node.BmbtLeafCount + Node.AttrDiskBlocks;
        }

        private ulong AllocateSingleBlock()
        {
            if (!FindLargestRun(out int Ag, out int Start, out int Length))
                throw new PlanException("XFS image has no free space", true);

            Used[Ag][Start] = true;
            return ((ulong)Ag << AgBlkLog) | (ulong)Start;
        }

        // -------------------------------------------------------------- counters

        private void BuildFreeSpace()
        {
            FreeRuns = new List<FreeRun>[AgCount];
            AgfFreeBlocks = new uint[AgCount];
            AgfLongest = new uint[AgCount];
            AgiCount = new uint[AgCount];
            AgiFreeCount = new uint[AgCount];
            AgiNewIno = new uint[AgCount];

            FdBlocks = 0;
            TotalInodes = 0;
            TotalFreeInodes = 0;

            for (int Ag = 0; Ag < AgCount; Ag++)
            {
                var Runs = new List<FreeRun>();
                int Start = -1;

                for (int B = 0; B <= AgBlocks; B++)
                {
                    bool Free = (B < AgBlocks) && !Used[Ag][B];
                    if (Free && (Start < 0))
                        Start = B;
                    else if (!Free && (Start >= 0))
                    {
                        Runs.Add(new FreeRun { Start = Start, Length = B - Start });
                        Start = -1;
                    }
                }

                if (Runs.Count > MaxFreeExtents)
                    throw new PlanException("XFS free space is too fragmented for a single-leaf bnobt/cntbt");

                FreeRuns[Ag] = Runs;

                uint Sum = 0;
                uint Longest = 0;
                foreach (var Run in Runs)
                {
                    Sum += (uint)Run.Length;
                    if ((uint)Run.Length > Longest)
                        Longest = (uint)Run.Length;
                }

                AgfFreeBlocks[Ag] = Sum;
                AgfLongest[Ag] = Longest;
                FdBlocks += Sum + AgflBlocks;

                uint Count = 0;
                uint FreeCount = 0;
                uint NewIno = 0xFFFFFFFF;
                int Records = 0;

                foreach (var Chunk in Chunks)
                {
                    if (Chunk.Agno != Ag)
                        continue;

                    Records++;
                    Count += InodesPerChunk;
                    uint UsedInChunk = 0;
                    for (uint I = 0; I < InodesPerChunk; I++)
                        if (AllocatedInos.Contains(Chunk.StartIno + I))
                            UsedInChunk++;

                    Chunk.FreeCount = InodesPerChunk - (int)UsedInChunk;
                    FreeCount += (uint)Chunk.FreeCount;
                    NewIno = Chunk.StartIno;
                }

                if (Records > MaxInobtRecords)
                    throw new PlanException("XFS inode btree has too many records for a single leaf");

                AgiCount[Ag] = Count;
                AgiFreeCount[Ag] = FreeCount;
                AgiNewIno[Ag] = NewIno;

                TotalInodes += Count;
                TotalFreeInodes += FreeCount;
            }
        }

        // ------------------------------------------------------------ materialize

        private void Materialize()
        {
            var Buffer = new byte[ImageBytes];

            foreach (var Node in Nodes)
            {
                // Hard links never own an inode or data blocks.
                if (Node.LinkTo != null)
                    continue;

                switch (Node.Kind)
                {
                    case NodeKind.Directory:
                        WriteDirectory(Buffer, Node);
                        break;

                    case NodeKind.File:
                        if ((Node.DataFormat != 1) && (Node.Content != null) && (Node.Content.Length > 0))
                            WriteNodeContent(Buffer, Node);
                        break;

                    case NodeKind.SymLink:
                        if (Node.DataFormat != 1)
                            WriteRemoteSymlink(Buffer, Node);
                        break;
                }

                if (Node.BmbtLeafCount > 0)
                    WriteBmbtLeaves(Buffer, Node);

                if (Node.AttrFormat == 2)
                    WriteAttrBlocks(Buffer, Node);
            }

            foreach (var Chunk in Chunks)
                WriteInodeChunk(Buffer, Chunk);

            WriteLogInit(Buffer);

            for (int Ag = 0; Ag < AgCount; Ag++)
            {
                WriteAgBtrees(Buffer, Ag);
                WriteAgf(Buffer, Ag);
                WriteAgi(Buffer, Ag);
                WriteAgfl(Buffer, Ag);
            }

            for (int Ag = 0; Ag < AgCount; Ag++)
                WriteSuperblock(Buffer, Ag);

            Image = Buffer;
        }

        private void WriteNodeContent(byte[] Buffer, Node Node)
        {
            int Done = 0;
            foreach (var Extent in Node.Extents)
            {
                long Bytes = (long)Extent.Blocks * BlockSize;
                int Length = (int)Math.Min(Bytes, Node.Content.Length - Done);
                if (Length <= 0)
                    break;

                long Offset = FsbToByte(Extent.StartBlock);
                System.Buffer.BlockCopy(Node.Content, Done, Buffer, (int)Offset, Length);
                Done += Length;
            }
        }

        /// <summary>
        /// Remote symlink content: each fs block starts with a 56-byte
        /// xfs_dsymlink_hdr (XSLM, offset, bytes, CRC, uuid, ino, blkno, lsn)
        /// followed by the target bytes. Only single-block targets are written.
        /// </summary>
        private void WriteRemoteSymlink(byte[] Buffer, Node Node)
        {
            const int HeaderSize = 56;

            ulong Fsb = PhysicalFsb(Node, 0);
            var Block = new byte[BlockSize];

            PutBe32(Block, 0x00, 0x58534C4D);              // XSLM
            PutBe32(Block, 0x04, 0);                       // sl_offset
            PutBe32(Block, 0x08, (uint)Node.LinkTarget.Length); // sl_bytes
            System.Buffer.BlockCopy(VolumeUuid, 0, Block, 0x10, VolumeUuid.Length);
            PutBe64(Block, 0x20, Node.Ino);                // sl_ino
            PutBe64(Block, 0x28, Daddr(Fsb));              // sl_blkno
            PutBe64(Block, 0x30, 0);                       // sl_lsn

            System.Buffer.BlockCopy(Node.LinkTarget, 0, Block, HeaderSize, Node.LinkTarget.Length);

            SetCrc(Block, 0x0C, BlockSize);
            System.Buffer.BlockCopy(Block, 0, Buffer, (int)FsbToByte(Fsb), BlockSize);
        }

        private ulong PhysicalFsb(Node Node, ulong LogicalBlock)
        {
            foreach (var Extent in Node.Extents)
            {
                if ((LogicalBlock >= Extent.StartOff) && (LogicalBlock < Extent.StartOff + Extent.Blocks))
                    return Extent.StartBlock + (LogicalBlock - Extent.StartOff);
            }

            throw new PlanException($"XFS internal error: missing data block {LogicalBlock} for '{Node.Path}'");
        }

        private int DataBlockFreeLength(Node Dir, int BlockIndex)
        {
            int Used = 0;
            foreach (var Entry in Dir.DataBlocks[BlockIndex])
                Used += Entry.BlockEntrySize;

            int Free = BlockSize - DirDataHeaderSize - Used;
            return (Free >= 8) ? Free : 0;
        }

        private void WriteDirectory(byte[] Buffer, Node Dir)
        {
            if (Dir.ShortForm)
                return;

            if (Dir.DirFormat == 1)
            {
                WriteBlockDirectory(Buffer, Dir);
                return;
            }

            for (int I = 0; I < Dir.DataBlockCount; I++)
                WriteDirDataBlock(Buffer, Dir, I);

            if (Dir.DirFormat == 2)
            {
                WriteLeaf1(Buffer, Dir);
                return;
            }

            WriteNodeDirectory(Buffer, Dir);
        }

        private void WriteDirDataBlock(byte[] Buffer, Node Dir, int Index)
        {
            var Block = new byte[BlockSize];
            ulong Fsb = PhysicalFsb(Dir, (ulong)Index);

            PutBe32(Block, 0x00, DirDataMagic);
            PutBe64(Block, 0x08, Daddr(Fsb));
            PutBe64(Block, 0x10, 0);
            System.Buffer.BlockCopy(VolumeUuid, 0, Block, 0x18, VolumeUuid.Length);
            PutBe64(Block, 0x28, Dir.Ino);

            foreach (var Entry in Dir.DataBlocks[Index])
                WriteDirDataEntry(Block, Entry);

            int FreeOffset = DirDataHeaderSize;
            foreach (var Entry in Dir.DataBlocks[Index])
                FreeOffset += Entry.BlockEntrySize;

            int FreeLength = BlockSize - FreeOffset;
            if (FreeLength >= 8)
            {
                PutBe16(Block, FreeOffset, 0xFFFF);
                PutBe16(Block, FreeOffset + 2, FreeLength);
                PutBe16(Block, FreeOffset + FreeLength - 2, FreeOffset);

                PutBe16(Block, 0x30, FreeOffset);
                PutBe16(Block, 0x32, FreeLength);
            }

            SetCrc(Block, 0x04, BlockSize);
            System.Buffer.BlockCopy(Block, 0, Buffer, (int)FsbToByte(Fsb), BlockSize);
        }

        private void WriteBlockDirectory(byte[] Buffer, Node Dir)
        {
            var Block = new byte[BlockSize];
            ulong Fsb = PhysicalFsb(Dir, 0);
            var Entries = Dir.AllEntries;

            foreach (var Entry in Entries)
                WriteDirDataEntry(Block, Entry);

            int DataEnd = DirDataHeaderSize;
            foreach (var Entry in Entries)
                DataEnd += Entry.BlockEntrySize;

            int LeafStart = BlockSize - DirBlockTailSize - Entries.Count * DirBlockLeafEntrySize;
            int FreeLength = LeafStart - DataEnd;

            if (FreeLength > 0)
            {
                PutBe16(Block, DataEnd, 0xFFFF);
                PutBe16(Block, DataEnd + 2, FreeLength);
                PutBe16(Block, DataEnd + FreeLength - 2, DataEnd);
            }

            WriteLeafEntries(Block, LeafStart, Entries);

            PutBe32(Block, BlockSize - DirBlockTailSize, (uint)Entries.Count);
            PutBe32(Block, BlockSize - DirBlockTailSize + 4, 0);

            PutBe32(Block, 0x00, DirBlockMagic);
            PutBe64(Block, 0x08, Daddr(Fsb));
            PutBe64(Block, 0x10, 0);
            System.Buffer.BlockCopy(VolumeUuid, 0, Block, 0x18, VolumeUuid.Length);
            PutBe64(Block, 0x28, Dir.Ino);

            if (FreeLength > 0)
            {
                PutBe16(Block, 0x30, DataEnd);
                PutBe16(Block, 0x32, FreeLength);
            }

            SetCrc(Block, 0x04, BlockSize);
            System.Buffer.BlockCopy(Block, 0, Buffer, (int)FsbToByte(Fsb), BlockSize);
        }

        private static void WriteDirDataEntry(byte[] Block, DirEntryInfo Entry)
        {
            int Offset = Entry.BlockOffset;
            PutBe64(Block, Offset, Entry.Ino);
            Block[Offset + 8] = (byte)Entry.NameBytes.Length;
            System.Buffer.BlockCopy(Entry.NameBytes, 0, Block, Offset + 9, Entry.NameBytes.Length);
            Block[Offset + 9 + Entry.NameBytes.Length] = (byte)Entry.Ftype;
            PutBe16(Block, Offset + Entry.BlockEntrySize - 2, Offset);
        }

        private static void WriteLeafEntries(byte[] Block, int Start, List<DirEntryInfo> Entries)
        {
            var Leaf = new List<DirEntryInfo>(Entries);
            Leaf.Sort((A, B) =>
            {
                int C = A.Hash.CompareTo(B.Hash);
                if (C != 0) return C;
                C = String.CompareOrdinal(A.Name, B.Name);
                if (C != 0) return C;
                return A.BlockOffset.CompareTo(B.BlockOffset);
            });

            int Pos = Start;
            foreach (var Entry in Leaf)
            {
                PutBe32(Block, Pos, Entry.Hash);
                PutBe32(Block, Pos + 4, (uint)((Entry.BlockIndex << 9) | (Entry.BlockOffset >> 3)));
                Pos += DirBlockLeafEntrySize;
            }
        }

        private void WriteLeaf1(byte[] Buffer, Node Dir)
        {
            var Block = new byte[BlockSize];
            ulong Fsb = PhysicalFsb(Dir, (ulong)DirLeafAreaOffset);

            WriteDa3Header(Block, DirLeaf1Magic, Fsb, Dir.Ino);
            PutBe16(Block, 0x38, (ushort)Dir.AllEntries.Count);
            PutBe16(Block, 0x3A, 0);

            WriteLeafEntries(Block, 0x40, Dir.AllEntries);

            int BestCount = Dir.DataBlockCount;
            int BestStart = BlockSize - 4 - BestCount * 2;
            for (int I = 0; I < BestCount; I++)
                PutBe16(Block, BestStart + I * 2, DataBlockFreeLength(Dir, I));

            PutBe32(Block, BlockSize - 4, (uint)BestCount);

            SetCrc(Block, 0x0C, BlockSize);
            System.Buffer.BlockCopy(Block, 0, Buffer, (int)FsbToByte(Fsb), BlockSize);
        }

        private void WriteNodeDirectory(byte[] Buffer, Node Dir)
        {
            var Leaves = Dir.LeafGroups;
            int Nodes = Leaves.Count;

            // Leafn blocks.
            for (int I = 0; I < Nodes; I++)
            {
                var Block = new byte[BlockSize];
                ulong Logical = (ulong)DirLeafAreaOffset + 1 + (ulong)I;
                ulong Fsb = PhysicalFsb(Dir, Logical);

                uint Forw = (I + 1 < Nodes)
                    ? (uint)(DirLeafAreaOffset + 1 + I + 1)
                    : 0;
                uint Back = (I > 0)
                    ? (uint)(DirLeafAreaOffset + 1 + I - 1)
                    : 0;

                PutBe32(Block, 0x00, Forw);
                PutBe32(Block, 0x04, Back);
                WriteDa3Header(Block, DirLeafNMagic, Fsb, Dir.Ino);
                PutBe16(Block, 0x38, (ushort)Leaves[I].Count);
                PutBe16(Block, 0x3A, 0);

                int EntryPos = 0x40;
                foreach (var Entry in Leaves[I])
                {
                    PutBe32(Block, EntryPos, Entry.Hash);
                    PutBe32(Block, EntryPos + 4, (uint)((Entry.BlockIndex << 9) | (Entry.BlockOffset >> 3)));
                    EntryPos += DirBlockLeafEntrySize;
                }

                SetCrc(Block, 0x0C, BlockSize);
                System.Buffer.BlockCopy(Block, 0, Buffer, (int)FsbToByte(Fsb), BlockSize);
            }

            // Node block.
            {
                var Block = new byte[BlockSize];
                ulong Fsb = PhysicalFsb(Dir, DirLeafAreaOffset);

                WriteDa3Header(Block, DirNodeMagic, Fsb, Dir.Ino);
                PutBe16(Block, 0x38, (ushort)Nodes);
                PutBe16(Block, 0x3A, 1);

                int EntryPos = 0x40;
                for (int I = 0; I < Nodes; I++)
                {
                    PutBe32(Block, EntryPos, Leaves[I][Leaves[I].Count - 1].Hash);
                    PutBe32(Block, EntryPos + 4, (uint)(DirLeafAreaOffset + 1 + I));
                    EntryPos += 8;
                }

                SetCrc(Block, 0x0C, BlockSize);
                System.Buffer.BlockCopy(Block, 0, Buffer, (int)FsbToByte(Fsb), BlockSize);
            }

            // Free blocks.
            for (int I = 0; I < Dir.FreeBlockCount; I++)
            {
                var Block = new byte[BlockSize];
                ulong Fsb = PhysicalFsb(Dir, (ulong)DirFreeAreaOffset + (ulong)I);
                int First = I * DirFreeBestCapacity;
                int Count = Math.Min(DirFreeBestCapacity, Dir.DataBlockCount - First);

                PutBe32(Block, 0x00, DirFreeMagic);
                PutBe64(Block, 0x08, Daddr(Fsb));
                PutBe64(Block, 0x10, 0);
                System.Buffer.BlockCopy(VolumeUuid, 0, Block, 0x18, VolumeUuid.Length);
                PutBe64(Block, 0x28, Dir.Ino);
                PutBe32(Block, 0x30, (uint)First);
                PutBe32(Block, 0x34, (uint)Count);
                PutBe32(Block, 0x38, (uint)Count);

                for (int J = 0; J < Count; J++)
                    PutBe16(Block, 0x40 + J * 2, DataBlockFreeLength(Dir, First + J));

                SetCrc(Block, 0x04, BlockSize);
                System.Buffer.BlockCopy(Block, 0, Buffer, (int)FsbToByte(Fsb), BlockSize);
            }
        }

        private void WriteDa3Header(byte[] Block, ushort Magic, ulong Fsb, uint Owner)
        {
            PutBe16(Block, 0x08, Magic);
            PutBe64(Block, 0x10, Daddr(Fsb));
            PutBe64(Block, 0x18, 0);
            System.Buffer.BlockCopy(VolumeUuid, 0, Block, 0x20, VolumeUuid.Length);
            PutBe64(Block, 0x30, Owner);
        }

        // ----------------------------------------------------------------- bmbt

        private void WriteBmbtLeaves(byte[] Buffer, Node Node)
        {
            int Records = Node.Extents.Count;
            for (int I = 0; I < Node.BmbtLeafCount; I++)
            {
                var Block = new byte[BlockSize];
                int First = I * BmbtLeafRecordCapacity;
                int Count = Math.Min(BmbtLeafRecordCapacity, Records - First);
                ulong Fsb = Node.BmbtFsbs[I];

                PutBe32(Block, 0x00, BmbtMagic);
                PutBe16(Block, 0x04, 0);
                PutBe16(Block, 0x06, (ushort)Count);
                PutBe64(Block, 0x08, (I > 0) ? Node.BmbtFsbs[I - 1] : 0xFFFFFFFFFFFFFFFFUL);
                PutBe64(Block, 0x10, (I + 1 < Node.BmbtLeafCount) ? Node.BmbtFsbs[I + 1] : 0xFFFFFFFFFFFFFFFFUL);
                PutBe64(Block, 0x18, Daddr(Fsb));
                PutBe64(Block, 0x20, 0);
                System.Buffer.BlockCopy(VolumeUuid, 0, Block, 0x28, VolumeUuid.Length);
                PutBe64(Block, 0x38, Node.Ino);

                for (int J = 0; J < Count; J++)
                    WriteExtentRecord(Block, 0x48 + J * 16, Node.Extents[First + J]);

                SetCrc(Block, 0x40, BlockSize);
                System.Buffer.BlockCopy(Block, 0, Buffer, (int)FsbToByte(Fsb), BlockSize);
            }
        }

        private static void WriteExtentRecord(byte[] Data, int Offset, Extent Extent)
        {
            ulong L0 = ((Extent.StartOff & 0x3FFFFFFFFFFFFFUL) << 9) |
                       ((Extent.StartBlock >> 43) & 0x1FF);
            ulong L1 = ((Extent.StartBlock & 0x7FFFFFFFFFFUL) << 21) |
                       (Extent.Blocks & 0x1FFFFFUL);

            PutBe64(Data, Offset, L0);
            PutBe64(Data, Offset + 8, L1);
        }

        private void WriteBmbtRoot(byte[] Data, Node Node)
        {
            int MaxRecords = (Node.DataForkBytes - 4) / 16;
            int Leaves = Node.BmbtLeafCount;

            PutBe16(Data, 0xB0, 1);
            PutBe16(Data, 0xB2, (ushort)Leaves);

            for (int I = 0; I < Leaves; I++)
                PutBe64(Data, 0xB0 + 4 + I * 8, Node.Extents[I * BmbtLeafRecordCapacity].StartOff);

            for (int I = 0; I < Leaves; I++)
                PutBe64(Data, 0xB0 + 4 + MaxRecords * 8 + I * 8, Node.BmbtFsbs[I]);
        }

        // --------------------------------------------------------- attributes

        private void WriteAttrBlocks(byte[] Buffer, Node Node)
        {
            foreach (var Descriptor in Node.AttrBlocks)
            {
                switch (Descriptor.Kind)
                {
                    case 0:
                        WriteAttrLeafBlock(Buffer, Node, Descriptor);
                        break;

                    case 1:
                        WriteAttrNodeBlock(Buffer, Node);
                        break;

                    case 2:
                        WriteAttrRemoteBlock(Buffer, Node, Descriptor);
                        break;
                }
            }
        }

        private void WriteAttrLeafBlock(byte[] Buffer, Node Node, AttrBlock Descriptor)
        {
            var Leaf = Descriptor.Leaf;
            var Block = new byte[BlockSize];

            int Pos = BlockSize;
            for (int I = 0; I < Leaf.Entries.Count; I++)
            {
                var Attr = Leaf.Entries[I];
                Pos -= Attr.NameSize;

                int Entry = AttrLeafHdrSize + I * AttrLeafEntrySize;
                PutBe32(Block, Entry, Attr.Hash);
                PutBe16(Block, Entry + 4, Pos);
                Block[Entry + 6] = (byte)(Attr.Flags | (Attr.Remote ? 0 : (byte)0x01));
                Block[Entry + 7] = 0;

                if (Attr.Remote)
                {
                    PutBe32(Block, Pos, (uint)Attr.ValueBlock);
                    PutBe32(Block, Pos + 4, (uint)Attr.Value.Length);
                    Block[Pos + 8] = (byte)Attr.NameBytes.Length;
                    System.Buffer.BlockCopy(Attr.NameBytes, 0, Block, Pos + 9, Attr.NameBytes.Length);
                }
                else
                {
                    PutBe16(Block, Pos, (ushort)Attr.Value.Length);
                    Block[Pos + 2] = (byte)Attr.NameBytes.Length;
                    System.Buffer.BlockCopy(Attr.NameBytes, 0, Block, Pos + 3, Attr.NameBytes.Length);
                    System.Buffer.BlockCopy(Attr.Value, 0, Block, Pos + 3 + Attr.NameBytes.Length, Attr.Value.Length);
                }
            }

            PutBe32(Block, 0x00, ForwLeaf(Node, Leaf));
            PutBe32(Block, 0x04, BackLeaf(Node, Leaf));

            WriteDa3Header(Block, (ushort)AttrLeafMagic, Descriptor.Fsb, Node.Ino);

            PutBe16(Block, 0x38, (ushort)Leaf.Entries.Count);
            PutBe16(Block, 0x3A, (ushort)Leaf.NameBytes);
            PutBe16(Block, 0x3C, (ushort)Leaf.FirstUsed);
            Block[0x3E] = 0;
            Block[0x3F] = 0;

            int Free = Leaf.FirstUsed - Leaf.EntriesEnd;
            if (Free > 0)
            {
                PutBe16(Block, 0x40, (ushort)Leaf.EntriesEnd);
                PutBe16(Block, 0x42, (ushort)Free);
            }

            PutBe32(Block, 0x4C, 0);

            SetCrc(Block, 0x0C, BlockSize);
            System.Buffer.BlockCopy(Block, 0, Buffer, (int)FsbToByte(Descriptor.Fsb), BlockSize);
        }

        private static uint ForwLeaf(Node Node, AttrLeaf Leaf)
        {
            int Next = Leaf.Index + 1;
            return (Next < Node.AttrLeaves.Count) ? (uint)Node.AttrLeaves[Next].Logical : 0;
        }

        private static uint BackLeaf(Node Node, AttrLeaf Leaf)
        {
            int Previous = Leaf.Index - 1;
            return (Previous >= 0) ? (uint)Node.AttrLeaves[Previous].Logical : 0;
        }

        private void WriteAttrNodeBlock(byte[] Buffer, Node Node)
        {
            var Block = new byte[BlockSize];
            var Descriptor = Node.AttrBlocks[0];

            WriteDa3Header(Block, DirNodeMagic, Descriptor.Fsb, Node.Ino);
            PutBe16(Block, 0x38, (ushort)Node.AttrLeaves.Count);
            PutBe16(Block, 0x3A, 1);

            int Pos = AttrNodeHdrSize;
            foreach (var Leaf in Node.AttrLeaves)
            {
                PutBe32(Block, Pos, Leaf.Entries[Leaf.Entries.Count - 1].Hash);
                PutBe32(Block, Pos + 4, (uint)Leaf.Logical);
                Pos += 8;
            }

            SetCrc(Block, 0x0C, BlockSize);
            System.Buffer.BlockCopy(Block, 0, Buffer, (int)FsbToByte(Descriptor.Fsb), BlockSize);
        }

        private void WriteAttrRemoteBlock(byte[] Buffer, Node Node, AttrBlock Descriptor)
        {
            var Block = new byte[BlockSize];
            var Attr = Descriptor.Remote;

            PutBe32(Block, 0x00, AttrRmtMagic);
            PutBe32(Block, 0x04, (uint)Descriptor.RemoteOffset);
            PutBe32(Block, 0x08, (uint)Descriptor.RemoteBytes);
            System.Buffer.BlockCopy(VolumeUuid, 0, Block, 0x10, VolumeUuid.Length);
            PutBe64(Block, 0x20, Node.Ino);
            PutBe64(Block, 0x28, Daddr(Descriptor.Fsb));
            PutBe64(Block, 0x30, 0);

            System.Buffer.BlockCopy(Attr.Value, Descriptor.RemoteOffset, Block,
                AttrRmtHdrSize, Descriptor.RemoteBytes);

            SetCrc(Block, 0x0C, BlockSize);
            System.Buffer.BlockCopy(Block, 0, Buffer, (int)FsbToByte(Descriptor.Fsb), BlockSize);
        }

        // ----------------------------------------------------------------- inodes

        private void WriteInodeChunk(byte[] Buffer, Chunk Chunk)
        {
            long Base = ByteOffset(Chunk.Agno, Chunk.AgBno);

            for (int Slot = 0; Slot < InodesPerChunk; Slot++)
            {
                uint Ino = Chunk.StartIno + (uint)Slot;
                byte[] Inode;

                if (NodeByIno.TryGetValue(Ino, out Node Node))
                    Inode = BuildInode(Node);
                else if ((Ino == 65) || (Ino == 66))
                    Inode = BuildRealtimeInode(Ino, Ino == 65);
                else
                    Inode = BuildBlankInode(Ino);

                System.Buffer.BlockCopy(Inode, 0, Buffer, (int)(Base + (long)Slot * InodeSize), InodeSize);
            }
        }

        private byte[] BuildInode(Node Node)
        {
            var Data = new byte[InodeSize];

            PutBe16(Data, 0x00, InodeMagic);
            PutBe16(Data, 0x02, (int)Node.Mode);
            Data[0x04] = 3;                              // di_version
            Data[0x05] = (byte)Node.DataFormat;
            PutBe32(Data, 0x08, Node.Uid);
            PutBe32(Data, 0x0C, Node.Gid);
            PutBe32(Data, 0x10, (uint)Node.Nlink);

            uint Seconds = ToUnixSeconds(Node.Modified);
            PutBe32(Data, 0x20, Seconds);                // atime
            PutBe32(Data, 0x28, Seconds);                // mtime
            PutBe32(Data, 0x30, Seconds);                // ctime
            if (Universal.Helper.FsHelper.HasTimestamp(Node.Created))
                PutBe32(Data, 0x90, ToUnixSeconds(Node.Created)); // crtime

            PutBe64(Data, 0x38, (ulong)Node.DiSize);
            PutBe64(Data, 0x40, (ulong)Node.DiNblocks);
            PutBe32(Data, 0x4C, (uint)Node.DiNextents);
            PutBe16(Data, 0x50, (ushort)Node.AttrANextents);
            Data[0x52] = (byte)Node.ForkOff;
            Data[0x53] = (byte)((Node.AttrFormat == 1) ? 1 : 2);  // di_aformat
            PutBe32(Data, 0x5C, Node.Ino);               // di_gen
            PutBe32(Data, 0x60, 0xFFFFFFFF);             // di_next_unlinked
            PutBe64(Data, 0x68, 2);                      // di_changecount
            PutBe64(Data, 0x98, Node.Ino);               // di_ino
            System.Buffer.BlockCopy(VolumeUuid, 0, Data, 0xA0, VolumeUuid.Length);

            WriteDataFork(Data, Node);

            if (Node.HasAttrs)
                WriteAttrFork(Data, Node);

            SetCrc(Data, 0x64, InodeSize);
            return Data;
        }

        private void WriteDataFork(byte[] Data, Node Node)
        {
            switch (Node.DataFormat)
            {
                case 0:
                    PutBe32(Data, 0xB0, Node.Rdev);
                    break;

                case 1:
                    if (Node.Kind == NodeKind.Directory)
                        WriteShortForm(Data, Node);
                    else if (Node.Kind == NodeKind.SymLink)
                        System.Buffer.BlockCopy(Node.LinkTarget, 0, Data, 0xB0, Node.LinkTarget.Length);
                    break;

                case 2:
                    for (int I = 0; I < Node.Extents.Count; I++)
                        WriteExtentRecord(Data, 0xB0 + I * 16, Node.Extents[I]);
                    break;

                case 3:
                    WriteBmbtRoot(Data, Node);
                    break;
            }
        }

        private static void WriteShortForm(byte[] Data, Node Dir)
        {
            int Pos = 0xB0;

            Data[Pos + 0] = (byte)Dir.AllEntries.Count;   // count
            Data[Pos + 1] = 0;                            // i8count
            uint Parent = (Dir.Parent != null) ? Dir.Parent.Ino : Dir.Ino;
            PutBe32(Data, Pos + 2, Parent);
            Pos += ShortFormHeaderSize;

            foreach (var Entry in Dir.AllEntries)
            {
                Data[Pos] = (byte)Entry.NameBytes.Length;
                PutBe16(Data, Pos + 1, Entry.SfVirtualOffset);
                System.Buffer.BlockCopy(Entry.NameBytes, 0, Data, Pos + 3, Entry.NameBytes.Length);
                Data[Pos + 3 + Entry.NameBytes.Length] = (byte)Entry.Ftype;
                PutBe32(Data, Pos + 3 + Entry.NameBytes.Length + 1, Entry.Ino);
                Pos += Entry.SfEntrySize;
            }
        }

        private void WriteAttrFork(byte[] Data, Node Node)
        {
            int Pos = 0xB0 + Node.DataForkBytes;

            if (Node.AttrFormat == 2)
            {
                for (int I = 0; I < Node.AttrExtents.Count; I++)
                    WriteExtentRecord(Data, Pos + I * 16, Node.AttrExtents[I]);
                return;
            }

            int Total = 4;
            foreach (var Attr in Node.Attrs)
                Total += 3 + Attr.NameBytes.Length + Attr.Value.Length;

            PutBe16(Data, Pos, Total);
            Data[Pos + 2] = (byte)Node.Attrs.Count;
            Data[Pos + 3] = 0;
            Pos += 4;

            foreach (var Attr in Node.Attrs)
            {
                Data[Pos + 0] = (byte)Attr.NameBytes.Length;
                Data[Pos + 1] = (byte)Attr.Value.Length;
                Data[Pos + 2] = Attr.Flags;
                System.Buffer.BlockCopy(Attr.NameBytes, 0, Data, Pos + 3, Attr.NameBytes.Length);
                System.Buffer.BlockCopy(Attr.Value, 0, Data, Pos + 3 + Attr.NameBytes.Length, Attr.Value.Length);
                Pos += 3 + Attr.NameBytes.Length + Attr.Value.Length;
            }
        }

        private byte[] BuildRealtimeInode(uint Ino, bool Bitmap)
        {
            var Data = new byte[InodeSize];
            uint Seconds = ToUnixSeconds(DateTime.Now);

            PutBe16(Data, 0x00, InodeMagic);
            PutBe16(Data, 0x02, 0x8000);
            Data[0x04] = 3;
            Data[0x05] = 2;
            PutBe32(Data, 0x10, 1);                      // nlink
            PutBe32(Data, 0x20, Seconds);
            PutBe32(Data, 0x28, Seconds);
            PutBe32(Data, 0x30, Seconds);
            Data[0x53] = 2;                              // aformat
            PutBe16(Data, 0x5A, Bitmap ? 0x0004 : 0x0000);
            PutBe32(Data, 0x5C, Ino);                    // gen
            PutBe32(Data, 0x60, 0xFFFFFFFF);
            PutBe64(Data, 0x68, 2);
            PutBe32(Data, 0x90, Seconds);                // crtime
            PutBe64(Data, 0x98, Ino);
            System.Buffer.BlockCopy(VolumeUuid, 0, Data, 0xA0, VolumeUuid.Length);

            SetCrc(Data, 0x64, InodeSize);
            return Data;
        }

        private byte[] BuildBlankInode(uint Ino)
        {
            var Data = new byte[InodeSize];

            PutBe16(Data, 0x00, InodeMagic);
            Data[0x04] = 3;
            PutBe32(Data, 0x60, 0xFFFFFFFF);
            PutBe64(Data, 0x98, Ino);
            System.Buffer.BlockCopy(VolumeUuid, 0, Data, 0xA0, VolumeUuid.Length);

            SetCrc(Data, 0x64, InodeSize);
            return Data;
        }

        // ------------------------------------------------------------- internal log

        /// <summary>
        /// Write the initial clean-log record exactly like mkfs.xfs does: a
        /// version-2 log record at log block 0 holding a single unmount
        /// operation. Recovery then finds a clean log and starts writing at
        /// basic block 2 (cycle 1) instead of taking the "totally zeroed log"
        /// path, which the kernel handles poorly for larger first checkpoints.
        /// </summary>
        private void WriteLogInit(byte[] Buffer)
        {
            long Offset = ByteOffset(1, LogStartAgBno);

            var Header = new byte[SectorSize];
            PutBe32(Header, 0x000, 0xFEEDBABE);              // h_magicno
            PutBe32(Header, 0x004, 1);                       // h_cycle
            PutBe32(Header, 0x008, 2);                       // h_version (v2)
            PutBe32(Header, 0x00C, SectorSize);              // h_len
            PutBe64(Header, 0x010, 0x0000000100000000UL);    // h_lsn = (cycle 1, block 0)
            PutBe64(Header, 0x018, 0x0000000100000000UL);    // h_tail_lsn = (cycle 1, block 0)
            PutBe32(Header, 0x020, 0);                       // h_crc (none for the clean record)
            PutBe32(Header, 0x024, 0xFFFFFFFF);              // h_prev_block
            PutBe32(Header, 0x028, 1);                       // h_num_logops
            PutBe32(Header, 0x02C, 0xB0C0D0D0);              // h_cycle_data[0]
            PutBe32(Header, 0x12C, 1);                       // h_fmt
            System.Buffer.BlockCopy(VolumeUuid, 0, Header, 0x130, VolumeUuid.Length);
            PutBe32(Header, 0x140, 0x8000);                  // h_size (32 KiB log buffer)

            var Data = new byte[SectorSize];
            PutBe32(Data, 0x00, 1);                          // cycle stamp of h_lsn
            PutBe32(Data, 0x04, 8);                          // oh_len
            Data[0x08] = 0xAA;                               // oh_clientid (XFS_LOG)
            Data[0x09] = 0x20;                               // oh_flags (XLOG_UNMOUNT_TRANS)
            PutBe32(Data, 0x0C, 0x6E550000);                 // unmount payload

            System.Buffer.BlockCopy(Header, 0, Buffer, (int)Offset, SectorSize);
            System.Buffer.BlockCopy(Data, 0, Buffer, (int)Offset + SectorSize, SectorSize);
        }

        // ----------------------------------------------------------------- btrees

        private void WriteAgBtrees(byte[] Buffer, int Ag)
        {
            // bnobt
            var Bno = new byte[MaxShortBtreeRecords * 8];
            int BnoCount = 0;
            foreach (var Run in FreeRuns[Ag])
            {
                PutBe32(Bno, BnoCount * 8, (uint)Run.Start);
                PutBe32(Bno, BnoCount * 8 + 4, (uint)Run.Length);
                BnoCount++;
            }
            WriteShortBtree(Buffer, Ag, 1, BnoMagic, Bno, BnoCount);

            // cntbt (sorted by blockcount, then startblock)
            var Sorted = new List<FreeRun>(FreeRuns[Ag]);
            Sorted.Sort((A, B) =>
            {
                int C = A.Length.CompareTo(B.Length);
                if (C != 0) return C;
                return A.Start.CompareTo(B.Start);
            });

            var Cnt = new byte[MaxShortBtreeRecords * 8];
            int CntCount = 0;
            foreach (var Run in Sorted)
            {
                PutBe32(Cnt, CntCount * 8, (uint)Run.Start);
                PutBe32(Cnt, CntCount * 8 + 4, (uint)Run.Length);
                CntCount++;
            }
            WriteShortBtree(Buffer, Ag, 2, CntMagic, Cnt, CntCount);

            // inobt
            var ChunkList = new List<Chunk>();
            foreach (var Chunk in Chunks)
                if (Chunk.Agno == Ag)
                    ChunkList.Add(Chunk);
            ChunkList.Sort((A, B) => A.StartIno.CompareTo(B.StartIno));

            var Ino = new byte[MaxInobtRecords * 16];
            int InoCount = 0;
            foreach (var Chunk in ChunkList)
            {
                ulong Free = 0;
                for (int I = 0; I < InodesPerChunk; I++)
                    if (!AllocatedInos.Contains(Chunk.StartIno + (uint)I))
                        Free |= (1UL << I);

                PutBe32(Ino, InoCount * 16, Chunk.StartIno);
                if (SparseInodes)
                {
                    PutBe16(Ino, InoCount * 16 + 4, 0);              // no holes: dense chunk
                    Ino[InoCount * 16 + 6] = (byte)InodesPerChunk;   // ir_count
                    Ino[InoCount * 16 + 7] = (byte)Chunk.FreeCount;  // ir_freecount
                }
                else
                {
                    PutBe32(Ino, InoCount * 16 + 4, (uint)Chunk.FreeCount);
                }
                PutBe64(Ino, InoCount * 16 + 8, Free);
                InoCount++;
            }
            WriteShortBtree(Buffer, Ag, 3, InobtMagic, Ino, InoCount);
        }

        private void WriteShortBtree(byte[] Buffer, int Ag, int AgBno, uint Magic, byte[] Records, int Count)
        {
            var Block = new byte[BlockSize];

            PutBe32(Block, 0x00, Magic);
            PutBe16(Block, 0x04, 0);                            // level
            PutBe16(Block, 0x06, Count);
            PutBe32(Block, 0x08, 0xFFFFFFFF);                   // leftsib
            PutBe32(Block, 0x0C, 0xFFFFFFFF);                   // rightsib
            PutBe64(Block, 0x10, Daddr(Fsb(Ag, AgBno)));
            PutBe64(Block, 0x18, 0);                            // lsn
            System.Buffer.BlockCopy(VolumeUuid, 0, Block, 0x20, VolumeUuid.Length);
            PutBe32(Block, 0x30, (uint)Ag);                     // owner

            int Bytes = Count * ((Magic == InobtMagic) ? 16 : 8);
            if (Bytes > 0)
                System.Buffer.BlockCopy(Records, 0, Block, 0x38, Bytes);

            SetCrc(Block, 0x34, BlockSize);
            System.Buffer.BlockCopy(Block, 0, Buffer, (int)ByteOffset(Ag, AgBno), BlockSize);
        }

        // ---------------------------------------------------------- AG structures

        private void WriteAgf(byte[] Buffer, int Ag)
        {
            var Data = new byte[SectorSize];

            PutBe32(Data, 0x00, AgfMagic);
            PutBe32(Data, 0x04, 1);
            PutBe32(Data, 0x08, (uint)Ag);                      // seqno
            PutBe32(Data, 0x0C, AgBlocks);                      // length
            PutBe32(Data, 0x10, 1);                             // bnobt root
            PutBe32(Data, 0x14, 2);                             // cntbt root
            PutBe32(Data, 0x18, 0);                             // rmapbt root
            PutBe32(Data, 0x1C, 1);                             // bnobt level
            PutBe32(Data, 0x20, 1);                             // cntbt level
            PutBe32(Data, 0x24, 0);
            PutBe32(Data, 0x28, 1);                             // flfirst
            PutBe32(Data, 0x2C, AgflBlocks);                    // fllast
            PutBe32(Data, 0x30, AgflBlocks);                    // flcount
            PutBe32(Data, 0x34, AgfFreeBlocks[Ag]);
            PutBe32(Data, 0x38, AgfLongest[Ag]);
            PutBe32(Data, 0x3C, 0);                             // btreeblks
            System.Buffer.BlockCopy(VolumeUuid, 0, Data, 0x40, VolumeUuid.Length);
            PutBe64(Data, 0xD0, 0);                             // lsn

            SetCrc(Data, 0xD8, SectorSize);
            System.Buffer.BlockCopy(Data, 0, Buffer, (int)(ByteOffset(Ag, 0) + SectorSize), SectorSize);
        }

        private void WriteAgi(byte[] Buffer, int Ag)
        {
            var Data = new byte[SectorSize];

            PutBe32(Data, 0x00, AgiMagic);
            PutBe32(Data, 0x04, 1);
            PutBe32(Data, 0x08, (uint)Ag);
            PutBe32(Data, 0x0C, AgBlocks);
            PutBe32(Data, 0x10, AgiCount[Ag]);
            PutBe32(Data, 0x14, 3);                             // inobt root
            PutBe32(Data, 0x18, 1);                             // inobt level
            PutBe32(Data, 0x1C, AgiFreeCount[Ag]);
            PutBe32(Data, 0x20, AgiNewIno[Ag]);
            PutBe32(Data, 0x24, 0xFFFFFFFF);                    // dirino

            for (int I = 0; I < InodesPerChunk; I++)
                PutBe32(Data, 0x28 + I * 4, 0xFFFFFFFF);        // unlinked[]

            System.Buffer.BlockCopy(VolumeUuid, 0, Data, 0x128, VolumeUuid.Length);
            PutBe64(Data, 0x140, 0);                            // lsn
            PutBe32(Data, 0x148, 0);                            // free_root
            PutBe32(Data, 0x14C, 0);                            // free_level
            PutBe32(Data, 0x150, 0);                            // iblocks
            PutBe32(Data, 0x154, 0);                            // fblocks

            SetCrc(Data, 0x138, SectorSize);
            System.Buffer.BlockCopy(Data, 0, Buffer, (int)(ByteOffset(Ag, 0) + 2 * SectorSize), SectorSize);
        }

        private void WriteAgfl(byte[] Buffer, int Ag)
        {
            var Data = new byte[SectorSize];

            PutBe32(Data, 0x00, AgflMagic);
            PutBe32(Data, 0x04, (uint)Ag);
            System.Buffer.BlockCopy(VolumeUuid, 0, Data, 0x08, VolumeUuid.Length);
            PutBe64(Data, 0x18, 0);

            for (int I = 0; I < 119; I++)
                PutBe32(Data, 0x24 + I * 4, 0xFFFFFFFF);

            int First = (Ag == 0) ? 4 : (LogStartAgBno + LogBlocks);
            for (int I = 0; I < AgflBlocks; I++)
                PutBe32(Data, 0x24 + (1 + I) * 4, (uint)(First + I));

            SetCrc(Data, 0x20, SectorSize);
            System.Buffer.BlockCopy(Data, 0, Buffer, (int)(ByteOffset(Ag, 0) + 3 * SectorSize), SectorSize);
        }

        private void WriteSuperblock(byte[] Buffer, int Ag)
        {
            var Data = new byte[SectorSize];

            PutBe32(Data, 0x00, SbMagic);
            PutBe32(Data, 0x04, BlockSize);
            PutBe64(Data, 0x08, DBlocks);
            PutBe64(Data, 0x10, 0);                             // rblocks
            PutBe64(Data, 0x18, 0);                             // rextents
            System.Buffer.BlockCopy(VolumeUuid, 0, Data, 0x20, VolumeUuid.Length);
            PutBe64(Data, 0x30, LogStartFsb);
            PutBe64(Data, 0x38, 64);                            // rootino
            PutBe64(Data, 0x40, 65);                            // rbmino
            PutBe64(Data, 0x48, 66);                            // rsumino
            PutBe32(Data, 0x50, 1);                             // rextsize
            PutBe32(Data, 0x54, AgBlocks);
            PutBe32(Data, 0x58, AgCount);
            PutBe32(Data, 0x5C, 0);                             // rbmblocks
            PutBe32(Data, 0x60, LogBlocks);
            PutBe16(Data, 0x64, SparseInodes ? 0xB4B5 : 0xB4A5); // versionnum
            PutBe16(Data, 0x66, SectorSize);
            PutBe16(Data, 0x68, InodeSize);
            PutBe16(Data, 0x6A, InodesPerBlock);

            if (!String.IsNullOrEmpty(Label))
            {
                byte[] Name = Encoding.UTF8.GetBytes(Label);
                int Count = Math.Min(12, Name.Length);
                System.Buffer.BlockCopy(Name, 0, Data, 0x6C, Count);
            }

            Data[0x78] = BlockLog;
            Data[0x79] = SectLog;
            Data[0x7A] = 9;                                     // inodelog
            Data[0x7B] = InopBlog;
            Data[0x7C] = (byte)AgBlkLog;
            Data[0x7D] = 0;                                     // rextslog
            Data[0x7E] = 0;                                     // inprogress
            Data[0x7F] = 25;                                    // imax_pct

            PutBe64(Data, 0x80, TotalInodes);
            PutBe64(Data, 0x88, TotalFreeInodes);
            PutBe64(Data, 0x90, FdBlocks);
            PutBe64(Data, 0x98, 0);                             // frextents
            PutBe64(Data, 0xA0, 0);                             // uquotino
            PutBe64(Data, 0xA8, 0);                             // gquotino
            PutBe32(Data, 0xB4, SparseInodes ? 8u : 4u);        // inoalignmt
            PutBe32(Data, 0xC4, 1);                             // logsunit
            PutBe32(Data, 0xC8, 0x18A);                         // features2
            PutBe32(Data, 0xCC, 0x18A);                         // bad_features2
            PutBe32(Data, 0xD0, 0);                             // features_compat
            PutBe32(Data, 0xD4, 0);                             // features_ro_compat
            PutBe32(Data, 0xD8, SparseInodes ? 3u : 1u);        // features_incompat (FTYPE[, SPINODES])
            PutBe32(Data, 0xDC, 0);                             // features_log_incompat
            PutBe32(Data, 0xE4, SparseInodes ? 4u : 0u);        // spino_align
            PutBe64(Data, 0xF0, 0);                             // lsn

            SetCrc(Data, 0xE0, SectorSize);
            System.Buffer.BlockCopy(Data, 0, Buffer, (int)ByteOffset(Ag, 0), SectorSize);
        }

        // -------------------------------------------------------------- utilities

        private ulong Fsb(int Ag, int AgBno) => ((ulong)Ag << AgBlkLog) | (ulong)AgBno;

        private long ByteOffset(int Ag, int AgBno) => ((long)Ag * AgBlocks + AgBno) * BlockSize;

        private long FsbToByte(ulong Fsb)
        {
            int Ag = (int)(Fsb >> AgBlkLog);
            int AgBno = (int)(Fsb & ((1UL << AgBlkLog) - 1));
            return ByteOffset(Ag, AgBno);
        }

        private ulong Daddr(ulong Fsb)
        {
            int Ag = (int)(Fsb >> AgBlkLog);
            int AgBno = (int)(Fsb & ((1UL << AgBlkLog) - 1));
            return ((ulong)((long)Ag * AgBlocks + AgBno)) * (BlockSize / SectorSize);
        }

        private static uint ToUnixSeconds(DateTime Value)
        {
            long Seconds = Universal.Helper.FsHelper.ToUnixSeconds(Value);
            if (Seconds <= 0)
                return 0;
            if (Seconds > 0x7FFFFFFF)
                return 0x7FFFFFFF;
            return (uint)Seconds;
        }

        private static int Align8(int Value) => (Value + 7) & ~7;

        /// <summary>XFS directory name hash (xfs_da_hashname).</summary>
        internal static uint HashName(byte[] Name)
        {
            uint Hash = 0;
            int Pos = 0;
            int Length = Name.Length;

            while (Length >= 4)
            {
                Hash = ((uint)Name[Pos] << 21) ^ ((uint)Name[Pos + 1] << 14) ^
                       ((uint)Name[Pos + 2] << 7) ^ Name[Pos + 3] ^ Rol32(Hash, 28);
                Pos += 4;
                Length -= 4;
            }

            switch (Length)
            {
                case 3:
                    return ((uint)Name[Pos] << 14) ^ ((uint)Name[Pos + 1] << 7) ^
                           Name[Pos + 2] ^ Rol32(Hash, 21);
                case 2:
                    return ((uint)Name[Pos] << 7) ^ Name[Pos + 1] ^ Rol32(Hash, 14);
                case 1:
                    return Name[Pos] ^ Rol32(Hash, 7);
                default:
                    return Hash;
            }
        }

        private static uint Rol32(uint Value, int Bits) => (Value << Bits) | (Value >> (32 - Bits));

        // ---- CRC32C (Castagnoli, reflected)

        private static readonly uint[] Crc32cTable = BuildCrc32cTable();

        private static uint[] BuildCrc32cTable()
        {
            var Table = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                uint Crc = I;
                for (int Bit = 0; Bit < 8; Bit++)
                    Crc = ((Crc & 1) != 0) ? (Crc >> 1) ^ 0x82F63B78 : Crc >> 1;

                Table[I] = Crc;
            }
            return Table;
        }

        private static uint Crc32c(byte[] Data, int Offset, int Length)
        {
            uint Crc = 0xFFFFFFFF;
            for (int I = 0; I < Length; I++)
                Crc = (Crc >> 8) ^ Crc32cTable[(Crc ^ Data[Offset + I]) & 0xFF];

            return Crc ^ 0xFFFFFFFF;
        }

        private static void SetCrc(byte[] Data, int CrcOffset, int Length)
        {
            PutLe32(Data, CrcOffset, 0);
            PutLe32(Data, CrcOffset, Crc32c(Data, 0, Length));
        }

        private static void PutBe16(byte[] Data, int Offset, int Value)
        {
            Data[Offset] = (byte)(Value >> 8);
            Data[Offset + 1] = (byte)Value;
        }

        private static void PutBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }

        private static void PutBe64(byte[] Data, int Offset, ulong Value)
        {
            PutBe32(Data, Offset, (uint)(Value >> 32));
            PutBe32(Data, Offset + 4, (uint)Value);
        }

        private static void PutLe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }
    }
}
