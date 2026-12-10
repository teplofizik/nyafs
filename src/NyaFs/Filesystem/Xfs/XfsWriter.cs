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
    /// Every file has a single contiguous extent (the inline extent list is
    /// used, so up to 21 extents would fit, but the planner allocates one run).
    /// Directories are written shortform when they fit, otherwise as one
    /// single-block (XDB3) directory. Larger directories and multi-extent files
    /// are rejected by <see cref="CheckFilesystem"/>.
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
        private const int DirDataHeaderSize = 64;
        private const int DirBlockLeafEntrySize = 8;
        private const int DirBlockTailSize = 8;
        private const int ShortFormHeaderSize = 6;
        private const int ShortFormMaxSize = InodeSize - 176;
        private const int InodeCoreSize = 176;
        private const long MinimumImageSize = 32L << 20;
        private const long MaximumImageSize = 0x7FF00000L;
        private const int MaxShortBtreeRecords = (BlockSize - 56) / 8;
        private const int MaxInobtRecords = (BlockSize - 56) / 16;
        private const int MaxFreeExtents = MaxShortBtreeRecords;

        private const uint SbMagic = 0x58465342;   // XFSB
        private const uint AgfMagic = 0x58414746;  // XAGF
        private const uint AgiMagic = 0x58414749;  // XAGI
        private const uint AgflMagic = 0x5841464C; // XAFL
        private const uint BnoMagic = 0x41423342;  // AB3B
        private const uint CntMagic = 0x41423343;  // AB3C
        private const uint InobtMagic = 0x49414233; // IAB3
        private const uint DirBlockMagic = 0x58444233; // XDB3
        private const ushort InodeMagic = 0x494E;  // IN

        private const int DirFtypeFile = 1;
        private const int DirFtypeDir = 2;

        private const int DiFlagRealtime = 0x0004;

        private static readonly byte[] VolumeUuid =
        {
            0x4E, 0x79, 0x61, 0x46, 0x73, 0x58, 0x66, 0x73,
            0x5F, 0x76, 0x35, 0x5F, 0x00, 0x00, 0x00, 0x01
        };

        private sealed class PlanException : Exception
        {
            public readonly bool NoSpace;

            public PlanException(string Message, bool NoSpace = false) : base(Message)
            {
                this.NoSpace = NoSpace;
            }
        }

        private sealed class Node
        {
            public string Name;
            public string Path;
            public bool IsDir;
            public uint Mode;
            public uint Uid;
            public uint Gid;
            public DateTime Modified;
            public DateTime Created;
            public byte[] Content;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();

            public uint Ino;
            public int Nlink;
            public bool ShortForm;
            public int SfSize;
            public List<DirEntryInfo> Entries;

            public ulong DataFsb;
            public int DataBlocks;
        }

        private sealed class DirEntryInfo
        {
            public string Name;
            public byte[] NameBytes;
            public uint Ino;
            public int Ftype;
            public int SfEntrySize;
            public int BlockEntrySize;
            public int VirtualOffset;
            public int Offset;
            public uint Hash;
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

        public XfsWriter(long VolumeBytes)
        {
            this.VolumeBytes = VolumeBytes;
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
            PrepareDirectories();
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
            Root = new Node
            {
                Name = "",
                Path = "",
                IsDir = true,
                Mode = Fs.Fs.Root.FullMode,
                Uid = Fs.Fs.Root.User,
                Gid = Fs.Fs.Root.Group,
                Created = Fs.Fs.Root.Created,
                Modified = Fs.Fs.Root.Modified
            };

            Nodes.Add(Root);
            CollectDir(Fs.Fs.Root, Root);

            foreach (var Node in Nodes)
            {
                if (!Node.IsDir)
                    continue;

                int Subdirs = 0;
                foreach (var Child in Node.Children)
                    if (Child.IsDir)
                        Subdirs++;
                Node.Nlink = 2 + Subdirs;
            }

            foreach (var Node in Nodes)
                if (!Node.IsDir)
                    Node.Nlink = 1;
        }

        private void CollectDir(Dir Dir, Node Parent)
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

                switch (Item.ItemType)
                {
                    case FilesystemItemType.Directory:
                        Node.IsDir = true;
                        Parent.Children.Add(Node);
                        Nodes.Add(Node);
                        CollectDir((Dir)Item, Node);
                        break;

                    case FilesystemItemType.File:
                        Node.Content = (Item as FsFile)?.Content ?? Array.Empty<byte>();
                        Parent.Children.Add(Node);
                        Nodes.Add(Node);
                        break;

                    default:
                        throw new PlanException($"XFS writer has no entry for {Item.ItemType} ({Name})");
                }
            }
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

                if (Next >= Free.Count)
                    throw new PlanException("XFS image has no free inodes for the requested files");

                Node.Ino = Free[Next++];
                NodeByIno[Node.Ino] = Node;
                AllocatedInos.Add(Node.Ino);
            }

            AllocatedInos.Add(65);
            AllocatedInos.Add(66);
        }

        // ------------------------------------------------------------ directories

        private void PrepareDirectories()
        {
            foreach (var Node in Nodes)
            {
                if (!Node.IsDir)
                    continue;

                Node.Entries = new List<DirEntryInfo>();
                int SfSize = ShortFormHeaderSize;
                int VirtualOffset = 0x60;
                int BlockDataEnd = DirDataHeaderSize;

                // Implicit "." and ".." entries consume the first two slots of the
                // virtual block layout (the shortform offsets assume them).
                BlockDataEnd += BlockEntrySize(1);   // "."
                BlockDataEnd += BlockEntrySize(2);   // ".."

                foreach (var Child in Node.Children)
                {
                    var Info = new DirEntryInfo
                    {
                        Name = Child.Name,
                        NameBytes = Encoding.UTF8.GetBytes(Child.Name),
                        Ino = Child.Ino,
                        Ftype = Child.IsDir ? DirFtypeDir : DirFtypeFile,
                        Hash = HashName(Encoding.UTF8.GetBytes(Child.Name))
                    };

                    Info.SfEntrySize = 8 + Info.NameBytes.Length;
                    Info.BlockEntrySize = BlockEntrySize(Info.NameBytes.Length);
                    Info.VirtualOffset = VirtualOffset;
                    Info.Offset = BlockDataEnd;

                    VirtualOffset += Info.BlockEntrySize;
                    BlockDataEnd += Info.BlockEntrySize;
                    SfSize += Info.SfEntrySize;

                    Node.Entries.Add(Info);
                }

                Node.SfSize = SfSize;
                Node.ShortForm = SfSize <= ShortFormMaxSize;

                if (Node.ShortForm)
                    continue;

                // Single-block directory: entries + leaf array + tail must fit.
                int Count = Node.Entries.Count + 2;
                long Total = (long)BlockDataEnd + (long)Count * DirBlockLeafEntrySize + DirBlockTailSize;
                if (Total > BlockSize)
                    throw new PlanException(
                        $"XFS directory '{Node.Path}' is too large: only shortform and single-block directories are supported");
            }
        }

        private static int BlockEntrySize(int NameLength) => Align8(12 + NameLength);

        // ------------------------------------------------------------- allocation

        private void AllocateData()
        {
            foreach (var Node in Nodes)
            {
                if (Node.IsDir)
                {
                    if (Node.ShortForm)
                        continue;

                    Node.DataFsb = AllocateRun(1);
                    Node.DataBlocks = 1;
                }
                else
                {
                    long Size = Node.Content?.LongLength ?? 0;
                    if (Size <= 0)
                        continue;

                    long Blocks = (Size + BlockSize - 1) / BlockSize;
                    if (Blocks > int.MaxValue)
                        throw new PlanException($"XFS file '{Node.Path}' is too large");

                    Node.DataFsb = AllocateRun((int)Blocks);
                    Node.DataBlocks = (int)Blocks;
                }
            }
        }

        private ulong AllocateRun(int Blocks)
        {
            if (Blocks <= 0)
                return 0;

            for (int Ag = 0; Ag < AgCount; Ag++)
            {
                int Start = FindFreeRun(Ag, Blocks);
                if (Start < 0)
                    continue;

                for (int I = 0; I < Blocks; I++)
                    Used[Ag][Start + I] = true;

                return ((ulong)Ag << AgBlkLog) | (ulong)Start;
            }

            throw new PlanException(
                $"XFS image has no contiguous {Blocks}-block free extent; a file would need more than one extent", true);
        }

        private int FindFreeRun(int Ag, int Blocks)
        {
            if (Blocks > AgBlocks)
                return -1;

            int Run = 0;
            for (int B = 0; B < AgBlocks; B++)
            {
                if (Used[Ag][B])
                {
                    Run = 0;
                    continue;
                }

                Run++;
                if (Run == Blocks)
                    return B - Blocks + 1;
            }

            return -1;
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
                if (Node.IsDir)
                {
                    if (!Node.ShortForm)
                        WriteDirBlock(Buffer, Node);
                }
                else if ((Node.Content != null) && (Node.Content.Length > 0))
                {
                    long Offset = FsbToByte(Node.DataFsb);
                    Array.Copy(Node.Content, 0, Buffer, Offset, Node.Content.Length);
                }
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

                Array.Copy(Inode, 0, Buffer, Base + (long)Slot * InodeSize, InodeSize);
            }
        }

        private byte[] BuildInode(Node Node)
        {
            var Data = new byte[InodeSize];

            PutBe16(Data, 0x00, InodeMagic);
            PutBe16(Data, 0x02, (int)Node.Mode);
            Data[0x04] = 3;                              // di_version
            Data[0x05] = (byte)(Node.IsDir ? (Node.ShortForm ? 1 : 2) : 2);
            PutBe32(Data, 0x08, Node.Uid);
            PutBe32(Data, 0x0C, Node.Gid);
            PutBe32(Data, 0x10, (uint)Node.Nlink);

            uint Seconds = ToUnixSeconds(Node.Modified);
            PutBe32(Data, 0x20, Seconds);                // atime
            PutBe32(Data, 0x28, Seconds);                // mtime
            PutBe32(Data, 0x30, Seconds);                // ctime

            ulong Size = Node.IsDir && !Node.ShortForm
                ? (ulong)BlockSize
                : (Node.IsDir ? (ulong)Node.SfSize : (ulong)(Node.Content?.LongLength ?? 0));

            PutBe64(Data, 0x38, Size);
            PutBe64(Data, 0x40, (ulong)Node.DataBlocks);
            PutBe32(Data, 0x4C, (uint)((Node.DataBlocks > 0) ? 1 : 0));
            Data[0x52] = 0;                              // di_forkoff
            Data[0x53] = 2;                              // di_aformat (extents)
            PutBe32(Data, 0x5C, Node.Ino);               // di_gen
            PutBe32(Data, 0x60, 0xFFFFFFFF);             // di_next_unlinked
            PutBe64(Data, 0x68, 2);                      // di_changecount
            PutBe64(Data, 0x98, Node.Ino);               // di_ino
            System.Buffer.BlockCopy(VolumeUuid, 0, Data, 0xA0, VolumeUuid.Length);

            if (Node.IsDir && Node.ShortForm)
                WriteShortForm(Data, Node);
            else if (Node.DataBlocks > 0)
                WriteExtent(Data, 0, Node.DataFsb, (uint)Node.DataBlocks);

            SetCrc(Data, 0x64, InodeSize);
            return Data;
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
            if (Bitmap)
                PutBe16(Data, 0x5A, DiFlagRealtime);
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

        private static void WriteShortForm(byte[] Data, Node Dir)
        {
            int Pos = 0xB0;

            Data[Pos + 0] = (byte)Dir.Entries.Count;     // count
            Data[Pos + 1] = 0;                           // i8count
            uint Parent = (Dir.Parent != null) ? Dir.Parent.Ino : Dir.Ino;
            PutBe32(Data, Pos + 2, Parent);
            Pos += ShortFormHeaderSize;

            foreach (var Entry in Dir.Entries)
            {
                Data[Pos] = (byte)Entry.NameBytes.Length;
                PutBe16(Data, Pos + 1, Entry.VirtualOffset);
                System.Buffer.BlockCopy(Entry.NameBytes, 0, Data, Pos + 3, Entry.NameBytes.Length);
                Data[Pos + 3 + Entry.NameBytes.Length] = (byte)Entry.Ftype;
                PutBe32(Data, Pos + 3 + Entry.NameBytes.Length + 1, Entry.Ino);
                Pos += Entry.SfEntrySize;
            }
        }

        private static void WriteExtent(byte[] Data, int Offset, ulong Fsb, uint Blocks)
        {
            // startoff 0, startblock 52 bits, blockcount 21 bits.
            ulong L0 = ((Fsb >> 43) & 0x1FF);
            ulong L1 = ((Fsb & 0x7FFFFFFFFFFUL) << 21) | (Blocks & 0x1FFFFFUL);

            PutBe64(Data, 0xB0 + Offset, L0);
            PutBe64(Data, 0xB0 + Offset + 8, L1);
        }

        private void WriteDirBlock(byte[] Buffer, Node Dir)
        {
            var Block = new byte[BlockSize];
            var Entries = new List<DirEntryInfo>(Dir.Entries);

            var Dot = new DirEntryInfo
            {
                Name = ".",
                NameBytes = new byte[] { (byte)'.' },
                Ino = Dir.Ino,
                Ftype = DirFtypeDir,
                Hash = HashName(new byte[] { (byte)'.' }),
                Offset = DirDataHeaderSize
            };
            var DotDot = new DirEntryInfo
            {
                Name = "..",
                NameBytes = new byte[] { (byte)'.', (byte)'.' },
                Ino = (Dir.Parent != null) ? Dir.Parent.Ino : Dir.Ino,
                Ftype = DirFtypeDir,
                Hash = HashName(new byte[] { (byte)'.', (byte)'.' }),
                Offset = DirDataHeaderSize + BlockEntrySize(1)
            };

            Entries.Insert(0, DotDot);
            Entries.Insert(0, Dot);

            int DataEnd = DirDataHeaderSize;
            foreach (var Entry in Entries)
            {
                Entry.Offset = DataEnd;

                PutBe64(Block, DataEnd, Entry.Ino);
                Block[DataEnd + 8] = (byte)Entry.NameBytes.Length;
                System.Buffer.BlockCopy(Entry.NameBytes, 0, Block, DataEnd + 9, Entry.NameBytes.Length);
                Block[DataEnd + 9 + Entry.NameBytes.Length] = (byte)Entry.Ftype;
                PutBe16(Block, DataEnd + BlockEntrySize(Entry.NameBytes.Length) - 2, DataEnd);

                DataEnd += BlockEntrySize(Entry.NameBytes.Length);
            }

            int LeafStart = BlockSize - DirBlockTailSize - Entries.Count * DirBlockLeafEntrySize;
            int FreeLength = LeafStart - DataEnd;
            if (FreeLength < 0)
                throw new PlanException($"XFS directory '{Dir.Path}' does not fit in one block");

            if (FreeLength > 0)
            {
                PutBe16(Block, DataEnd, 0xFFFF);
                PutBe16(Block, DataEnd + 2, FreeLength);
                PutBe16(Block, DataEnd + FreeLength - 2, DataEnd);
            }

            // Leaf array: sorted by hash, then name, then offset.
            var Leaf = new List<DirEntryInfo>(Entries);
            Leaf.Sort((A, B) =>
            {
                int C = A.Hash.CompareTo(B.Hash);
                if (C != 0) return C;
                C = String.CompareOrdinal(A.Name, B.Name);
                if (C != 0) return C;
                return A.Offset.CompareTo(B.Offset);
            });

            int Pos = LeafStart;
            foreach (var Entry in Leaf)
            {
                PutBe32(Block, Pos, Entry.Hash);
                PutBe32(Block, Pos + 4, (uint)(Entry.Offset >> 3));
                Pos += DirBlockLeafEntrySize;
            }

            PutBe32(Block, BlockSize - DirBlockTailSize, (uint)Entries.Count);
            PutBe32(Block, BlockSize - DirBlockTailSize + 4, 0);

            PutBe32(Block, 0x00, DirBlockMagic);
            PutBe64(Block, 0x08, Daddr(Dir.DataFsb));
            PutBe64(Block, 0x10, 0);
            System.Buffer.BlockCopy(VolumeUuid, 0, Block, 0x18, VolumeUuid.Length);
            PutBe64(Block, 0x28, Dir.Ino);

            if (FreeLength > 0)
            {
                PutBe16(Block, 0x30, DataEnd);
                PutBe16(Block, 0x32, FreeLength);
            }

            SetCrc(Block, 0x04, BlockSize);

            Array.Copy(Block, 0, Buffer, FsbToByte(Dir.DataFsb), BlockSize);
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
                PutBe32(Ino, InoCount * 16 + 4, (uint)Chunk.FreeCount);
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
            Array.Copy(Block, 0, Buffer, ByteOffset(Ag, AgBno), BlockSize);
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
            Array.Copy(Data, 0, Buffer, ByteOffset(Ag, 0) + SectorSize, SectorSize);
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
            Array.Copy(Data, 0, Buffer, ByteOffset(Ag, 0) + 2 * SectorSize, SectorSize);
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
            Array.Copy(Data, 0, Buffer, ByteOffset(Ag, 0) + 3 * SectorSize, SectorSize);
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
            PutBe16(Data, 0x64, 0xB4A5);                        // versionnum
            PutBe16(Data, 0x66, SectorSize);
            PutBe16(Data, 0x68, InodeSize);
            PutBe16(Data, 0x6A, InodesPerBlock);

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
            PutBe32(Data, 0xB4, 4);                             // inoalignmt
            PutBe32(Data, 0xC4, 1);                             // logsunit
            PutBe32(Data, 0xC8, 0x18A);                         // features2
            PutBe32(Data, 0xCC, 0x18A);                         // bad_features2
            PutBe32(Data, 0xD0, 0);                             // features_compat
            PutBe32(Data, 0xD4, 0);                             // features_ro_compat
            PutBe32(Data, 0xD8, 1);                             // features_incompat (FTYPE)
            PutBe32(Data, 0xDC, 0);                             // features_log_incompat
            PutBe64(Data, 0xF0, 0);                             // lsn

            SetCrc(Data, 0xE0, SectorSize);
            Array.Copy(Data, 0, Buffer, ByteOffset(Ag, 0), SectorSize);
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
            long Seconds = (long)((DateTimeOffset)Value).ToUnixTimeSeconds();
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
