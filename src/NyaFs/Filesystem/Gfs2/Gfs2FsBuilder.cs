using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFs.Filesystem.Gfs2
{
    /// <summary>
    /// GFS2 image builder for fresh, single-node volumes.
    ///
    /// The layout follows mkfs.gfs2: block 16 holds the superblock, the first
    /// resource group (at block 17) carries the 8 MiB journal and the master /
    /// jindex dinodes, the remaining space is split into 8 MiB resource groups.
    /// The volume uses 4 KiB blocks, lock_nolock, one journal, the standard system
    /// inodes (1..12) and an empty root directory.
    ///
    /// Supported: regular files (stuffed and multi-level indirect trees),
    /// directories (stuffed and exhash with leaf blocks), fast/stuffed and
    /// extent-backed symlinks, character/block devices, fifos and sockets,
    /// hard links (one dinode, several directory entries, <c>di_nlink</c> bumped).
    ///
    /// Not supported: extended attributes, journal replay, sparse files, quota
    /// enforcement.
    /// </summary>
    public sealed class Gfs2FsBuilder : IFilesystemBuilder, IFilesystemTimeBuilder, IFilesystemHardlinkBuilder
    {
        public const int BlockSize = 4096;

        /// <summary>Minimum volume size accepted by mkfs.gfs2 for this geometry.</summary>
        public const long MinimumBytes = 32L * 1024 * 1024;

        /// <summary>Largest image this builder produces.</summary>
        public const long MaximumBytes = 2L * 1024 * 1024 * 1024;

        public const int JournalSizeMb = 8;

        private const int SuperblockAddr = Gfs2Constants.SuperblockOffset / BlockSize; // 16
        private const int FirstRgrpAddr = 17;
        private const int JournalBlocks = JournalSizeMb * 1024 * 1024 / BlockSize;      // 2048
        private const int MaxNameLength = 255;
        private const int StuffedMax = BlockSize - Gfs2Constants.DinodeSize;            // 3864
        private const int LeafCapacity = BlockSize - Gfs2Constants.LeafHeaderSize;      // 3992
        private const int DinodePtrs = (BlockSize - Gfs2Constants.DinodeSize) / 8;      // 483
        private const int IndPtrs = (BlockSize - Gfs2Constants.MetaHeaderSize) / 8;     // 509
        private const int MaxHeight = 4;
        private const int DirMaxDepth = 17;
        private const int RgrpDataTarget = 2044;                                        // 8 MiB group

        private const int StateFree = 0;
        private const int StateUsed = 1;
        private const int StateUnlinked = 2;
        private const int StateDinode = 3;

        // Fixed system inode numbers (verified against mkfs.gfs2 3.6.1).
        private const ulong JournalIno = 1;
        private const ulong MasterIno = 2;
        private const ulong JindexIno = 3;
        private const ulong PerNodeIno = 4;
        private const ulong InumRangeIno = 5;
        private const ulong StatfsChangeIno = 6;
        private const ulong QuotaChangeIno = 7;
        private const ulong InumIno = 8;
        private const ulong StatfsIno = 9;
        private const ulong RindexIno = 10;
        private const ulong QuotaIno = 11;
        private const ulong RootIno = 12;

        private const long QuotaChangeBytes = 1L * 1024 * 1024;

        private sealed class PlanException : Exception
        {
            public readonly bool NoSpace;

            public PlanException(string Message, bool NoSpace = false) : base(Message)
            {
                this.NoSpace = NoSpace;
            }
        }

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

        private sealed class Node
        {
            public string Name;
            public string Path;
            public NodeKind Kind;
            public ushort PermMode;
            public uint Uid;
            public uint Gid;
            public byte[] Content;
            public byte[] LinkTarget;
            public uint Major;
            public uint Minor;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();

            /// <summary>Additional names (hard links) in this directory pointing at existing dinodes.</summary>
            public readonly List<ExtraDirEntry> ExtraEntries = new List<ExtraDirEntry>();

            // layout
            public ulong FormalIno;
            public ulong Addr;
            public long Size;
            public ulong Blocks;
            public int Height;
            public int Depth;
            public uint PayloadFormat;
            public uint Flags;
            public ushort Links;
            public int ExtraLinkCount;
            public uint DirEntries;

            public byte[] Stuffed;                 // height 0 payload (files, symlinks, stuffed dirs)
            public List<ulong> DataBlocks = new List<ulong>();
            public List<ulong> PointerBlocks = new List<ulong>(); // dinode pointer area
            public int IndirCount;
            public int TableBlocks;                // exhash hash-table data blocks (height 1)
            public byte[] HashTable;               // exhash hash table bytes
            public ulong[] HashPointers;           // one entry per hash bucket
            public DateTime Created;
            public DateTime Modified;
        }

        private sealed class Rgrp
        {
            public ulong Addr;
            public int Length;
            public ulong Data0;
            public int Data;
            public int BitBytes;
            public byte[] Bitmap;
            public int Cursor;
            public uint Free;
            public uint Dinodes;

            public int Get(int Index) => (Bitmap[Index >> 2] >> ((Index & 3) * 2)) & 3;

            public void Set(int Index, int State)
            {
                int Shift = (Index & 3) * 2;
                int Mask = 3 << Shift;
                Bitmap[Index >> 2] = (byte)((Bitmap[Index >> 2] & ~Mask) | ((State & 3) << Shift));
            }
        }

        private sealed class DirEntrySpec
        {
            public string Name;
            public ulong FormalIno;
            public ulong Addr;
            public int Type;
            public uint Hash;
        }

        /// <summary>An extra name in a directory that resolves to an already written dinode.</summary>
        private sealed class ExtraDirEntry
        {
            public string Name;
            public Node Target;
        }

        private sealed class LeafGroup
        {
            public int Depth;
            public uint Prefix;
            public readonly List<DirEntrySpec> Entries = new List<DirEntrySpec>();
            public int Bytes;
            public ulong Block;
        }

        private readonly long RequestedBytes;
        private readonly string Label;
        private readonly Random Rng = new Random();

        private readonly List<Node> Nodes = new List<Node>();
        private readonly Dictionary<string, Node> NodeByPath = new Dictionary<string, Node>(StringComparer.Ordinal);
        private Node Root;

        private Node Master;
        private Node Jindex;
        private Node PerNode;
        private Node InumRange;
        private Node StatfsChange;
        private Node QuotaChange;
        private Node Inum;
        private Node Statfs;
        private Node Rindex;
        private Node Quota;
        private Node Journal;

        private byte[] Image;
        private long TotalBlocks;
        private readonly List<Rgrp> Rgs = new List<Rgrp>();
        private int CurrentRg;
        private long TimeSeconds;
        private byte[] VolumeUuid = new byte[16];
        private ulong NextFormal = 13;
        private uint StatfsTotal;
        private uint StatfsFree;
        private uint StatfsDinodes;

        public Gfs2FsBuilder(long RequestedBytes, string Label = null)
        {
            this.RequestedBytes = RequestedBytes;
            this.Label = string.IsNullOrEmpty(Label) ? "NYAGFS2" : Label;
        }

        // ------------------------------------------------------------------ model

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

        public void SetItemTimes(string Path, DateTime Created, DateTime Modified)
        {
            string Normalized = (string.IsNullOrEmpty(Path) || (Path == "/"))
                ? "/"
                : Path.Replace('\\', '/').TrimEnd('/');

            if (!NodeByPath.TryGetValue(Normalized, out Node N))
            {
                if ((Normalized.Length > 1) && (Normalized[0] != '/'))
                    NodeByPath.TryGetValue("/" + Normalized, out N);
            }

            if (N != null)
            {
                N.Created = Created;
                N.Modified = Modified;
            }
        }

        /// <summary>Look a node up by a path written either with or without the leading slash.</summary>
        private Node FindNode(string Path)
        {
            string Normalized = (string.IsNullOrEmpty(Path) || (Path == "/"))
                ? "/"
                : Path.Replace('\\', '/').TrimEnd('/');

            if (NodeByPath.TryGetValue(Normalized, out Node Res))
                return Res;

            if (Normalized.Length > 1)
            {
                string Alt = (Normalized[0] == '/') ? Normalized.Substring(1) : ("/" + Normalized);
                if (NodeByPath.TryGetValue(Alt, out Res))
                    return Res;
            }

            return null;
        }

        private Node EnsureRoot()
        {            if (Root == null)
            {
                Root = new Node
                {
                    Name = "",
                    Path = "/",
                    Kind = NodeKind.Directory,
                    PermMode = 0x1ED
                };
                NodeByPath["/"] = Root;
            }

            return Root;
        }

        private Node EnsureNode(string Path, NodeKind Kind, byte[] Content, byte[] Target,
            uint Major, uint Minor, uint User, uint Group, ushort Mode)
        {
            EnsureRoot();

            string Normalized = (string.IsNullOrEmpty(Path) || (Path == "/")) ? "/" : Path.TrimEnd('/');
            if (Normalized == "/")
            {
                Root.PermMode = Mode;
                Root.Uid = User;
                Root.Gid = Group;
                return Root;
            }

            if (NodeByPath.TryGetValue(Normalized, out Node Existing))
                return Existing;

            Node Parent = EnsureNode(GetParent(Normalized), NodeKind.Directory, null, null, 0, 0, 0, 0, 0x1ED);

            var N = new Node
            {
                Name = GetName(Normalized),
                Path = Normalized,
                Kind = Kind,
                PermMode = Mode,
                Uid = User,
                Gid = Group,
                Content = Content,
                LinkTarget = Target,
                Major = Major,
                Minor = Minor,
                Parent = Parent
            };

            Parent.Children.Add(N);
            Nodes.Add(N);
            NodeByPath[Normalized] = N;
            return N;
        }

        public void Directory(string Path, uint User, uint Group, uint Mode) =>
            EnsureNode(Path, NodeKind.Directory, null, null, 0, 0, User, Group, (ushort)(Mode & 0xFFF));

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode) =>
            EnsureNode(Path, NodeKind.File, Content ?? Array.Empty<byte>(), null, 0, 0,
                User, Group, (ushort)(Mode & 0xFFF));

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            EnsureNode(Path, NodeKind.SymLink, null, Encoding.UTF8.GetBytes(Target ?? ""), 0, 0,
                User, Group, (ushort)(Mode & 0xFFF));

        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            EnsureNode(Path, NodeKind.Character, null, null, Major, Minor,
                User, Group, (ushort)(Mode & 0xFFF));

        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            EnsureNode(Path, NodeKind.Block, null, null, Major, Minor,
                User, Group, (ushort)(Mode & 0xFFF));

        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            EnsureNode(Path, NodeKind.Fifo, null, null, 0, 0, User, Group, (ushort)(Mode & 0xFFF));

        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            EnsureNode(Path, NodeKind.Socket, null, null, 0, 0, User, Group, (ushort)(Mode & 0xFFF));

        /// <summary>
        /// Add another directory entry for a dinode that was already written (hard link).
        ///
        /// GFS2 directory entries store the dinode address, so the extra entry reuses
        /// <see cref="Node.Addr"/> and only <c>di_nlink</c> of the target changes; no data
        /// blocks, dinodes or extended attributes are allocated.
        /// </summary>
        public void HardLink(string Path, string TargetPath, uint User, uint Group, uint Mode)
        {
            var Target = FindNode(TargetPath);
            if (Target == null)
                throw new ArgumentException($"GFS2: hard link target '{TargetPath}' does not exist");

            if (Target.Kind == NodeKind.Directory)
                throw new ArgumentException($"GFS2: directory '{TargetPath}' cannot be hard linked");

            string NewPath = (string.IsNullOrEmpty(Path) || (Path == "/"))
                ? "/"
                : Path.Replace('\\', '/').TrimEnd('/');

            var Existing = FindNode(NewPath);
            if (Existing != null)
            {
                if (ReferenceEquals(Existing, Target))
                    return;

                throw new ArgumentException($"GFS2: hard link name '{Path}' already exists");
            }

            string ParentPath = GetParent(NewPath);
            var Parent = FindNode(ParentPath);
            if ((Parent == null) || (Parent.Kind != NodeKind.Directory))
                throw new InvalidOperationException($"GFS2: no parent directory for hard link '{Path}'");

            string Name = GetName(NewPath);
            if ((Name.Length == 0) || (Name == ".") || (Name == ".."))
                throw new ArgumentException($"GFS2: invalid hard link name '{Path}'");
            if (Encoding.UTF8.GetByteCount(Name) > MaxNameLength)
                throw new ArgumentException($"GFS2: hard link name '{Name}' is longer than {MaxNameLength} bytes");
            if (Parent.Children.Exists(C => C.Name == Name) ||
                Parent.ExtraEntries.Exists(E => E.Name == Name))
                throw new ArgumentException($"GFS2: hard link name '{Path}' already exists");

            Parent.ExtraEntries.Add(new ExtraDirEntry { Name = Name, Target = Target });
            NodeByPath[NewPath] = Target;
            Target.ExtraLinkCount++;
        }

        // ------------------------------------------------------------- validation

        /// <summary>Suggested image size for a filesystem tree (when FsSize is not set).</summary>
        public static long ImageSize(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            long Content = 0;
            long Entries = 0;
            if ((Fs != null) && (Fs.Fs != null) && (Fs.Fs.Root != null))
                Measure(Fs.Fs.Root, ref Content, ref Entries);

            long Size = (long)(FirstRgrpAddr + 1) * BlockSize + (long)JournalBlocks * BlockSize +
                        Content + Entries * 80 + (1024L * 1024);
            if (Size < MinimumBytes)
                Size = MinimumBytes;
            if (Size > MaximumBytes)
                Size = MaximumBytes;

            return (Size + BlockSize - 1) & ~(long)(BlockSize - 1);
        }

        private static void Measure(Universal.Items.Dir Dir, ref long Content, ref long Entries)
        {
            foreach (var I in Dir.Items)
            {
                if (I is Universal.Items.Dir Sub)
                {
                    Entries += 64;
                    Measure(Sub, ref Content, ref Entries);
                }
                else
                {
                    Entries += 64 + Encoding.UTF8.GetByteCount(I.ShortFilename);
                    if (I is Universal.Items.File F)
                        Content += (F.Content?.LongLength ?? 0);
                    else if (I is Universal.Items.SymLink L)
                        Content += Encoding.UTF8.GetByteCount(L.Target ?? "");
                }
            }
        }

        /// <summary>Validate a filesystem tree; logs the first problem.</summary>
        public bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
            {
                Log.Error(0, "GFS2 writer has no filesystem tree");
                return false;
            }

            try
            {
                CollectAndCheck(Fs);
                return true;
            }
            catch (PlanException E)
            {
                Log.Error(0, E.Message);
                return false;
            }
        }

        private void CollectAndCheck(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            Nodes.Clear();
            NodeByPath.Clear();
            Root = null;

            Collect(Fs.Fs.Root);

            if (Encoding.UTF8.GetByteCount(Label) > 63)
                throw new PlanException("GFS2 volume name is longer than 63 bytes");

            if ((Fs.Fs.Root.Xattrs != null) && (Fs.Fs.Root.Xattrs.Count > 0))
                throw new PlanException(
                    $"GFS2 writer does not support extended attributes " +
                    $"('{Fs.Fs.Root.Xattrs.Keys.First()}' on '/')");

            foreach (var N in Nodes)
            {
                if ((N.Name != null) && (N.Name.Length > 0))
                {
                    if (N.Name.IndexOf('/') >= 0)
                        throw new PlanException($"GFS2 name contains '/': {N.Name}");
                    if (Encoding.UTF8.GetByteCount(N.Name) > MaxNameLength)
                        throw new PlanException($"name '{N.Name}' is longer than {MaxNameLength} bytes");
                }

                if (N.Kind == NodeKind.SymLink)
                {
                    if (N.LinkTarget == null)
                        throw new PlanException($"symlink '{N.Path}' has no target");
                    if (N.LinkTarget.LongLength > MaximumBytes / 2)
                        throw new PlanException($"symlink '{N.Path}' target is larger than 1 GiB");
                }

                if (N.Kind == NodeKind.File)
                {
                    if ((N.Content?.LongLength ?? 0) > MaximumBytes / 2)
                        throw new PlanException($"file '{N.Path}' is larger than 1 GiB");
                }

                if (N.Kind == NodeKind.Character || N.Kind == NodeKind.Block)
                {
                    if ((N.Major > 0xFFFFu) || (N.Minor > 0xFFFFFFu))
                        throw new PlanException(
                            $"device '{N.Path}' has a major/minor number that does not fit GFS2");
                }
            }

            foreach (var Dir in AllDirectories())
            {
                var Names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var C in Dir.Children)
                    if (!Names.Add(C.Name))
                        throw new PlanException($"GFS2 duplicate name '{C.Name}' in one directory");
                foreach (var L in Dir.ExtraEntries)
                    if (!Names.Add(L.Name))
                        throw new PlanException($"GFS2 duplicate name '{L.Name}' in one directory");
            }
        }

        private void Collect(Universal.Items.Dir Dir)
        {
            EnsureNode(Dir.Filename, NodeKind.Directory, null, null, 0, 0,
                Dir.User, Dir.Group, (ushort)(Dir.Mode & 0xFFF));

            var Seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var I in Dir.Items)
            {
                if (!Seen.Add(I.ShortFilename))
                    throw new PlanException($"GFS2 duplicate name '{I.ShortFilename}' in one directory");

                if ((I.Xattrs != null) && (I.Xattrs.Count > 0))
                    throw new PlanException(
                        $"GFS2 writer does not support extended attributes " +
                        $"('{I.Xattrs.Keys.First()}' on '{I.Filename}')");

                switch (I.ItemType)
                {
                    case FilesystemItemType.Directory:
                        Collect(I as Universal.Items.Dir);
                        break;
                    case FilesystemItemType.File:
                        File(I.Filename, (I as Universal.Items.File).Content, I.User, I.Group, I.Mode);
                        break;
                    case FilesystemItemType.SymLink:
                        SymLink(I.Filename, (I as Universal.Items.SymLink).Target, I.User, I.Group, I.Mode);
                        break;
                    case FilesystemItemType.Character:
                        {
                            var C = I as Universal.Items.Char;
                            Char(I.Filename, C.Major, C.Minor, I.User, I.Group, I.Mode);
                        }
                        break;
                    case FilesystemItemType.Block:
                        {
                            var B = I as Universal.Items.Block;
                            Block(I.Filename, B.Major, B.Minor, I.User, I.Group, I.Mode);
                        }
                        break;
                    case FilesystemItemType.Fifo:
                        Fifo(I.Filename, I.User, I.Group, I.Mode);
                        break;
                    case FilesystemItemType.Socket:
                        Socket(I.Filename, I.User, I.Group, I.Mode);
                        break;
                    default:
                        throw new PlanException(
                            $"GFS2 has no entry for '{I.Filename}' ({I.ItemType})");
                }
            }
        }

        private IEnumerable<Node> AllDirectories()
        {
            var Res = new List<Node>();
            CollectDirs(Root, Res);
            return Res;
        }

        private static void CollectDirs(Node Dir, List<Node> Out)
        {
            Out.Add(Dir);
            foreach (var C in Dir.Children)
                if (C.Kind == NodeKind.Directory)
                    CollectDirs(C, Out);
        }

        // ------------------------------------------------------------------- build

        public byte[] GetFilesystemImage()
        {
            long Size = RequestedBytes;
            if (Size > 0)
            {
                Size = (Size + BlockSize - 1) & ~(long)(BlockSize - 1);
                if (Size < MinimumBytes)
                    Size = MinimumBytes;
                if (Size > MaximumBytes)
                    throw new InvalidOperationException($"GFS2 images are limited to {MaximumBytes} bytes");

                try
                {
                    Plan(Size);
                    return Image;
                }
                catch (PlanException E)
                {
                    throw new InvalidOperationException(E.Message);
                }
            }

            Size = SuggestedSize();
            for (int Attempt = 0; Attempt < 8; Attempt++)
            {
                if (Size > MaximumBytes)
                    break;

                try
                {
                    Plan(Size);
                    return Image;
                }
                catch (PlanException E) when (E.NoSpace)
                {
                    Size *= 2;
                }
                catch (PlanException E)
                {
                    throw new InvalidOperationException(E.Message);
                }
            }

            throw new InvalidOperationException("GFS2 image is too small for the requested files");
        }

        private long SuggestedSize()
        {
            long Content = 0;
            long Entries = 0;
            foreach (var N in Nodes)
            {
                if (N.Kind == NodeKind.File)
                    Content += N.Content?.LongLength ?? 0;
                else if (N.Kind == NodeKind.SymLink)
                    Content += N.LinkTarget?.LongLength ?? 0;

                Entries += 64 + Encoding.UTF8.GetByteCount(N.Name ?? "");
            }

            long Size = (long)(FirstRgrpAddr + 1) * BlockSize + (long)JournalBlocks * BlockSize +
                        Content + Entries * 80 + (1024L * 1024);
            if (Size < MinimumBytes)
                Size = MinimumBytes;

            return (Size + BlockSize - 1) & ~(long)(BlockSize - 1);
        }

        private void Plan(long Size)
        {
            EnsureRoot();
            TotalBlocks = Size / BlockSize;
            if (TotalBlocks < (FirstRgrpAddr + 2100))
                throw new PlanException("GFS2 image is too small for the journal", true);

            TimeSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Rng.NextBytes(VolumeUuid);

            BuildRgrps();

            Image = new byte[Size];
            CurrentRg = 0;

            CreateSystemNodes();
            AssignFormalInodes();

            AllocateInodesAndData();
            BuildAllDirectories();
            WriteAllInodes();
            WriteResourceGroups();
            WriteSuperblock();

            ComputeStatfs();
            WriteStatfsInode();
        }

        // ------------------------------------------------------------- geometry

        private static int BitmapBlocks(int Span, out int Data)
        {
            // Port of lgfs2_rgblocks2bitblocks(): the first bitmap chunk shares the
            // resource-group header block, so ri_data is computed from the number of
            // *extra* bitmap blocks and the returned length includes the header.
            int BlksRgrp = 4 * (BlockSize - 128);
            int BlksMeta = 4 * (BlockSize - Gfs2Constants.MetaHeaderSize);
            int Extra = 0;

            while (BlksRgrp + (BlksMeta * Extra) < ((Span - Extra) & ~3))
                Extra++;

            int Mappable = Extra > 0 ? BlksRgrp + (BlksMeta * (Extra - 1)) : 0;
            Data = (Span - (Extra + 1)) & ~3;

            int Length = Extra;
            if (Mappable < Data)
                Length++;

            return Length;
        }

        private static int DataForSpan(int Span)
        {
            BitmapBlocks(Span, out int Data);
            return Data;
        }

        private static int SpanForData(int DesiredData)
        {
            int Span = DesiredData + 1;
            for (int Attempt = 0; Attempt < 16; Attempt++)
            {
                int Data = DataForSpan(Span);
                if (Data >= DesiredData)
                    return Span;
                Span += (DesiredData - Data);
            }

            throw new PlanException("GFS2 resource group geometry did not converge");
        }

        private void AddRgrp(long Addr, int DesiredData)
        {
            int Span = SpanForData(DesiredData);
            int Length = BitmapBlocks(Span, out int Data);

            var Rg = new Rgrp
            {
                Addr = (ulong)Addr,
                Length = Length,
                Data0 = (ulong)(Addr + Length),
                Data = Data,
                BitBytes = Data / 4,
                Bitmap = new byte[Data / 4]
            };

            Rgs.Add(Rg);
        }

        private void BuildRgrps()
        {
            Rgs.Clear();

            // RG0 holds exactly the journal plus the master/jindex dinodes.
            // 1 journal dinode + 5 indirect blocks + 2048 data + master + jindex.
            const int JournalInd = (JournalBlocks + IndPtrs - 1) / IndPtrs; // 5
            int Rg0Data = 1 + JournalInd + JournalBlocks + 2;
            AddRgrp(FirstRgrpAddr, Rg0Data);

            long Cursor = FirstRgrpAddr + Rgs[0].Length + Rgs[0].Data;
            long Remaining = TotalBlocks - Cursor;

            while (Remaining > 4)
            {
                int Desired = (int)Math.Min(RgrpDataTarget, Remaining - 4);
                if (Desired < 8)
                    break;

                int Span = SpanForData(Desired);
                while (Span > Remaining)
                {
                    Desired -= (int)(Span - Remaining);
                    if (Desired < 8)
                        break;
                    Span = SpanForData(Desired);
                }

                if (Desired < 8 || Span > Remaining)
                    break;

                AddRgrp(Cursor, Desired);
                var Rg = Rgs[Rgs.Count - 1];
                Cursor += Rg.Length + Rg.Data;
                Remaining = TotalBlocks - Cursor;
            }

            if (Rgs.Count < 2)
                throw new PlanException("GFS2 image is too small: needs at least two resource groups", true);
        }

        // ---------------------------------------------------------- allocation

        private int FindFree(Rgrp Rg, int From)
        {
            for (int I = Math.Max(From, 0); I < Rg.Data; I++)
                if (Rg.Get(I) == StateFree)
                    return I;

            return -1;
        }

        private int FindRun(Rgrp Rg, int From, int Max)
        {
            int Count = 0;
            for (int I = From; (I < Rg.Data) && (Count < Max) && (Rg.Get(I) == StateFree); I++)
                Count++;

            return Count;
        }

        /// <summary>Allocate consecutive blocks across resource groups (skipping group headers).</summary>
        private List<ulong> AllocateBlocks(long Count, int State)
        {
            var Res = new List<ulong>();
            while (Count > 0)
            {
                if (CurrentRg >= Rgs.Count)
                    throw new PlanException("GFS2 image has no space left", true);

                var Rg = Rgs[CurrentRg];
                int Index = FindFree(Rg, Rg.Cursor);
                if (Index < 0)
                {
                    CurrentRg++;
                    continue;
                }

                int Run = FindRun(Rg, Index, (int)Math.Min(Count, int.MaxValue));
                if (Run <= 0)
                {
                    CurrentRg++;
                    continue;
                }

                for (int I = 0; I < Run; I++)
                    Rg.Set(Index + I, State);
                Rg.Cursor = Index + Run;

                for (int I = 0; I < Run; I++)
                    Res.Add(Rg.Data0 + (ulong)(Index + I));

                Count -= Run;
            }

            return Res;
        }

        private ulong AllocateOne(int State) => AllocateBlocks(1, State)[0];

        // ------------------------------------------------------------ system tree

        private void CreateSystemNodes()
        {
            Root.FormalIno = RootIno;
            Root.Addr = 0;
            Root.Flags = Gfs2Constants.FlagJData;
            Root.PayloadFormat = Gfs2Constants.FormatDe;

            Master = NewSystemDir("(master)", MasterIno, 0x1ED);
            Jindex = NewSystemDir("(jindex)", JindexIno, 0x1C0);
            PerNode = NewSystemDir("(per_node)", PerNodeIno, 0x1C0);

            InumRange = NewSystemFile("(per_node)/inum_range0", InumRangeIno, new byte[16], Gfs2Constants.FormatNone);
            StatfsChange = NewSystemFile("(per_node)/statfs_change0", StatfsChangeIno, new byte[24], Gfs2Constants.FormatNone);
            QuotaChange = NewSystemFile("(per_node)/quota_change0", QuotaChangeIno, null, Gfs2Constants.FormatNone);
            QuotaChange.Flags = Gfs2Constants.FlagSystem;
            Inum = NewSystemFile("(master)/inum", InumIno, new byte[8], Gfs2Constants.FormatNone);
            Statfs = NewSystemFile("(master)/statfs", StatfsIno, new byte[24], Gfs2Constants.FormatNone);
            Rindex = NewSystemFile("(master)/rindex", RindexIno, BuildRindexContent(), Gfs2Constants.FormatRi);
            Quota = NewSystemFile("(master)/quota", QuotaIno, BuildQuotaContent(), Gfs2Constants.FormatQu);
            Journal = NewSystemFile("(jindex)/journal0", JournalIno, null, Gfs2Constants.FormatNone);
            Journal.Flags = Gfs2Constants.FlagSystem;
        }

        private static Node NewSystemDir(string Name, ulong Ino, ushort Perm) => new Node
        {
            Name = Name,
            Path = Name,
            Kind = NodeKind.Directory,
            PermMode = Perm,
            Flags = Gfs2Constants.FlagSystem | Gfs2Constants.FlagJData,
            PayloadFormat = Gfs2Constants.FormatDe,
            FormalIno = Ino
        };

        private static Node NewSystemFile(string Name, ulong Ino, byte[] Content, uint PayloadFormat) => new Node
        {
            Name = Name,
            Path = Name,
            Kind = NodeKind.File,
            PermMode = 0x180,
            Flags = Gfs2Constants.FlagSystem | Gfs2Constants.FlagJData,
            PayloadFormat = PayloadFormat,
            FormalIno = Ino,
            Content = Content
        };

        private byte[] BuildRindexContent()
        {
            byte[] Res = new byte[Rgs.Count * Gfs2Constants.RindexEntrySize];
            for (int I = 0; I < Rgs.Count; I++)
            {
                int Off = I * Gfs2Constants.RindexEntrySize;
                var Rg = Rgs[I];
                Gfs2Util.WriteU64(Res, Off, Rg.Addr);
                Gfs2Util.WriteU32(Res, Off + 8, (uint)Rg.Length);
                Gfs2Util.WriteU32(Res, Off + 12, 0);
                Gfs2Util.WriteU64(Res, Off + 16, Rg.Data0);
                Gfs2Util.WriteU32(Res, Off + 24, (uint)Rg.Data);
                Gfs2Util.WriteU32(Res, Off + 28, (uint)Rg.BitBytes);
            }

            return Res;
        }

        private static byte[] BuildQuotaContent()
        {
            // Two gfs2_quota records (user 0 and group 0) with value 1, as mkfs writes.
            byte[] Res = new byte[2 * 88];
            Gfs2Util.WriteU64(Res, 16, 1);
            Gfs2Util.WriteU64(Res, 88 + 16, 1);
            return Res;
        }

        private void AssignFormalInodes()
        {
            NextFormal = 13;
            AssignFormalWalk(Root);
        }

        private void AssignFormalWalk(Node Dir)
        {
            foreach (var C in Dir.Children)
            {
                C.FormalIno = NextFormal++;
                if (C.Kind == NodeKind.Directory)
                    AssignFormalWalk(C);
            }
        }

        // ------------------------------------------------------------ allocation

        private void AllocateInodesAndData()
        {
            // Journal dinode first: the whole RG0 is laid out exactly like mkfs
            // (dinode, indirect blocks, data, master, jindex).
            Journal.Addr = AllocateOne(StateDinode);
            LayoutJournal(Journal);

            Master.Addr = AllocateOne(StateDinode);
            Jindex.Addr = AllocateOne(StateDinode);

            PerNode.Addr = AllocateOne(StateDinode);
            InumRange.Addr = AllocateOne(StateDinode);
            StatfsChange.Addr = AllocateOne(StateDinode);
            QuotaChange.Addr = AllocateOne(StateDinode);

            LayoutQuotaChange(QuotaChange);

            Inum.Addr = AllocateOne(StateDinode);
            Statfs.Addr = AllocateOne(StateDinode);
            Rindex.Addr = AllocateOne(StateDinode);
            Quota.Addr = AllocateOne(StateDinode);
            Root.Addr = AllocateOne(StateDinode);

            AssignUserAddresses(Root);

            // Stuffed system files (their content already fits in the dinode).
            LayoutFileContent(Inum, Inum.Content);
            LayoutFileContent(Statfs, Statfs.Content);
            LayoutFileContent(Rindex, Rindex.Content);
            LayoutFileContent(Quota, Quota.Content);
            LayoutFileContent(InumRange, InumRange.Content);
            LayoutFileContent(StatfsChange, StatfsChange.Content);

            LayoutUserTree(Root);
        }

        private void AssignUserAddresses(Node Dir)
        {
            foreach (var C in Dir.Children)
            {
                C.Addr = AllocateOne(StateDinode);
                if (C.Kind == NodeKind.Directory)
                    AssignUserAddresses(C);
            }
        }

        private void LayoutUserTree(Node Dir)
        {
            foreach (var C in Dir.Children)
            {
                if (C.Kind == NodeKind.Directory)
                {
                    LayoutUserTree(C);
                }
                else
                {
                    switch (C.Kind)
                    {
                        case NodeKind.File:
                            LayoutFileContent(C, C.Content ?? Array.Empty<byte>());
                            break;
                        case NodeKind.SymLink:
                            LayoutFileContent(C, C.LinkTarget ?? Array.Empty<byte>());
                            break;
                        default:
                            C.Size = 0;
                            C.Height = 0;
                            C.Blocks = 1;
                            break;
                    }
                }
            }

            // Directory contents are built after all child sizes/addresses exist.
            if (Dir != Root)
                BuildDirectory(Dir);
        }

        // ------------------------------------------------------------- file layout

        private static int CalcHeight(long Blocks)
        {
            long Capacity = DinodePtrs;
            for (int Height = 1; Height <= MaxHeight; Height++)
            {
                if (Blocks <= Capacity)
                    return Height;
                Capacity *= IndPtrs;
            }

            throw new PlanException("GFS2 file is too large for the supported metadata height");
        }

        private void LayoutFileContent(Node N, byte[] Content)
        {
            byte[] Data = Content ?? Array.Empty<byte>();
            N.Size = Data.LongLength;

            if (Data.LongLength <= StuffedMax)
            {
                N.Height = 0;
                N.Blocks = 1;
                N.Stuffed = Data;
                return;
            }

            long Blocks = (Data.LongLength + BlockSize - 1) / BlockSize;
            N.DataBlocks = AllocateBlocks(Blocks, StateUsed);

            for (long I = 0; I < Blocks; I++)
            {
                long Dst = (long)N.DataBlocks[(int)I] * BlockSize;
                int Len = (int)Math.Min(BlockSize, Data.LongLength - I * BlockSize);
                Array.Copy(Data, I * BlockSize, Image, Dst, Len);
            }

            int Height = CalcHeight(Blocks);
            N.PointerBlocks = BuildPointerTree(N.DataBlocks, Height, out int Indir);
            N.Height = Height;
            N.IndirCount = Indir;
            N.Blocks = (ulong)(1 + Indir + Blocks);
        }

        /// <summary>
        /// Build the indirect blocks for a file and return the pointers that go into
        /// the dinode.  Level 1 of the tree holds data block numbers.
        /// </summary>
        private List<ulong> BuildPointerTree(List<ulong> DataBlocks, int Height, out int IndirCount)
        {
            IndirCount = 0;
            List<ulong> Level = DataBlocks;

            for (int L = 1; L < Height; L++)
            {
                var Next = new List<ulong>();
                int PerBlock = IndPtrs;

                for (int I = 0; I < Level.Count; I += PerBlock)
                {
                    int Count = Math.Min(PerBlock, Level.Count - I);
                    ulong Blk = AllocateOne(StateUsed);
                    int Off = (int)Blk * BlockSize;

                    WriteMetaHeader(Image, Off, Gfs2Constants.MetaTypeIn, Gfs2Constants.FormatIn);
                    for (int K = 0; K < Count; K++)
                        Gfs2Util.WriteU64(Image, Off + Gfs2Constants.MetaHeaderSize + K * 8, Level[I + K]);

                    Next.Add(Blk);
                    IndirCount++;
                }

                Level = Next;
            }

            return Level;
        }

        private void LayoutJournal(Node N)
        {
            long Blocks = JournalBlocks;
            int Height = CalcHeight(Blocks);
            if (Height != 2)
                throw new PlanException("internal error: unexpected journal tree height");

            int Indir = 0;
            long Capacity = 1;
            for (int L = 1; L < Height; L++)
                Capacity *= IndPtrs;
            Indir = (int)((Blocks + Capacity - 1) / Capacity);
            if (Indir > DinodePtrs)
                throw new PlanException("GFS2 journal tree is too large");

            // mkfs allocates the journal's indirect blocks before its data.
            var IndBlocks = new List<ulong>();
            for (int I = 0; I < Indir; I++)
                IndBlocks.Add(AllocateOne(StateUsed));

            N.DataBlocks = AllocateBlocks(Blocks, StateUsed);

            // Journal log headers (one per data block, all marked clean/unmount).
            uint Seq = (uint)Rng.Next(0, JournalBlocks);
            for (int I = 0; I < N.DataBlocks.Count; I++)
                WriteLogHeader(N.DataBlocks[I], (uint)I, (Seq + (uint)I) % (uint)JournalBlocks, N.Addr);

            // Fill the indirect blocks (Height == 2 in practice).
            int PerBlock = IndPtrs;
            for (int I = 0; I < IndBlocks.Count; I++)
            {
                int Off = (int)IndBlocks[(int)I] * BlockSize;
                WriteMetaHeader(Image, Off, Gfs2Constants.MetaTypeIn, Gfs2Constants.FormatIn);
                for (int K = 0; K < PerBlock; K++)
                {
                    int Idx = I * PerBlock + K;
                    if (Idx >= N.DataBlocks.Count)
                        break;
                    Gfs2Util.WriteU64(Image, Off + Gfs2Constants.MetaHeaderSize + K * 8, N.DataBlocks[Idx]);
                }
            }

            N.PointerBlocks = IndBlocks;
            N.Height = Height;
            N.IndirCount = Indir;
            N.Size = Blocks * BlockSize;
            N.Blocks = (ulong)(1 + Indir + Blocks);
        }

        private void WriteLogHeader(ulong Block, uint Blkno, uint Sequence, ulong JournalInode)
        {
            int Off = (int)Block * BlockSize;
            var Buf = new byte[BlockSize];

            Gfs2Util.WriteU32(Buf, 0, Gfs2Constants.Magic);
            Gfs2Util.WriteU32(Buf, 4, Gfs2Constants.MetaTypeLh);
            Gfs2Util.WriteU64(Buf, 8, 0);
            Gfs2Util.WriteU32(Buf, 16, Gfs2Constants.FormatLh);
            Gfs2Util.WriteU32(Buf, 20, 0);

            Gfs2Util.WriteU64(Buf, 24, Sequence);
            Gfs2Util.WriteU32(Buf, 32, 0x80000001);  // UNMOUNT | USERSPACE
            Gfs2Util.WriteU32(Buf, 36, 0);           // lh_tail
            Gfs2Util.WriteU32(Buf, 40, Blkno);
            Gfs2Util.WriteU64(Buf, 64, Block);       // lh_addr
            Gfs2Util.WriteU64(Buf, 72, JournalInode);

            Gfs2Util.WriteU32(Buf, 44, Gfs2Util.Crc32(Buf, 0, 48));
            Gfs2Util.WriteU32(Buf, 48, Gfs2Util.Crc32c(Buf, 52, BlockSize - 52));

            Array.Copy(Buf, 0, Image, Off, BlockSize);
        }

        private void LayoutQuotaChange(Node N)
        {
            long Blocks = QuotaChangeBytes / BlockSize;
            byte[] Content = new byte[Blocks * BlockSize];
            for (int I = 0; I < Blocks; I++)
            {
                int Off = I * BlockSize;
                Gfs2Util.WriteU32(Content, Off, Gfs2Constants.Magic);
                Gfs2Util.WriteU32(Content, Off + 4, Gfs2Constants.MetaTypeQc);
                Gfs2Util.WriteU32(Content, Off + 16, Gfs2Constants.FormatQc);
            }

            LayoutFileContent(N, Content);
        }

        // ------------------------------------------------------------ directories

        private void BuildAllDirectories()
        {
            BuildDirectory(Master);
            BuildDirectory(Jindex);
            BuildDirectory(PerNode);
            BuildDirectory(Root);
        }

        private void BuildDirectory(Node Dir)
        {
            var Entries = new List<DirEntrySpec>();

            Entries.Add(MakeEntry(Dir, ".", Dir));
            Node Parent = (Dir == Root) ? Root :
                          (Dir == Master) ? Master :
                          (Dir == Jindex || Dir == PerNode) ? Master : Dir.Parent;
            Entries.Add(MakeEntry(Dir, "..", Parent));

            if (Dir == Master)
            {
                Entries.Add(MakeEntry(Dir, "jindex", Jindex));
                Entries.Add(MakeEntry(Dir, "per_node", PerNode));
                Entries.Add(MakeEntry(Dir, "inum", Inum));
                Entries.Add(MakeEntry(Dir, "statfs", Statfs));
                Entries.Add(MakeEntry(Dir, "rindex", Rindex));
                Entries.Add(MakeEntry(Dir, "quota", Quota));
            }
            else if (Dir == Jindex)
            {
                Entries.Add(MakeEntry(Dir, "journal0", Journal));
            }
            else if (Dir == PerNode)
            {
                Entries.Add(MakeEntry(Dir, "inum_range0", InumRange));
                Entries.Add(MakeEntry(Dir, "statfs_change0", StatfsChange));
                Entries.Add(MakeEntry(Dir, "quota_change0", QuotaChange));
            }
            else
            {
                foreach (var C in Dir.Children)
                    Entries.Add(MakeEntry(Dir, C.Name, C));
                foreach (var L in Dir.ExtraEntries)
                    Entries.Add(MakeEntry(Dir, L.Name, L.Target));
            }

            Dir.DirEntries = (uint)Entries.Count;
            if (Dir == Master)
                Dir.Links = 4;                 // its own "."/".." plus jindex/per_node ".."
            else if (Dir == Jindex || Dir == PerNode)
                Dir.Links = 2;
            else
                Dir.Links = (ushort)(2 + Dir.Children.Count(C => C.Kind == NodeKind.Directory));
            Dir.Flags |= Gfs2Constants.FlagJData;
            Dir.PayloadFormat = Gfs2Constants.FormatDe;

            int Total = 0;
            foreach (var E in Entries)
                Total += DirEntryLength(E.Name);

            if ((Gfs2Constants.DinodeSize + Total) <= BlockSize)
            {
                Dir.Height = 0;
                Dir.Depth = 0;
                Dir.Size = StuffedMax;
                Dir.Blocks = 1;
                Dir.Stuffed = BuildStuffedDir(Entries);
            }
            else
            {
                BuildExHashDirectory(Dir, Entries);
            }
        }

        private static DirEntrySpec MakeEntry(Node Dir, string Name, Node Target) => new DirEntrySpec
        {
            Name = Name,
            FormalIno = Target.FormalIno,
            Addr = Target.Addr,
            Type = Gfs2Constants.TypeOfMode(ModeOf(Target)),
            Hash = Gfs2Util.Crc32(Encoding.UTF8.GetBytes(Name), 0, Encoding.UTF8.GetByteCount(Name))
        };

        private static int DirEntryLength(string Name)
        {
            int Len = Encoding.UTF8.GetByteCount(Name);
            return (Gfs2Constants.DirEntrySize + Len + 7) & ~7;
        }

        private byte[] BuildStuffedDir(List<DirEntrySpec> Entries)
        {
            byte[] Res = new byte[StuffedMax];
            int Pos = 0;
            for (int I = 0; I < Entries.Count; I++)
            {
                int Len = DirEntryLength(Entries[I].Name);
                int RecLen = (I == Entries.Count - 1) ? (BlockSize - Gfs2Constants.DinodeSize - Pos) : Len;
                WriteDirent(Res, Pos, Entries[I], RecLen);
                Pos += RecLen;
            }

            return Res;
        }

        private void BuildExHashDirectory(Node Dir, List<DirEntrySpec> Entries)
        {
            var Groups = new List<LeafGroup>();
            var All = new LeafGroup { Depth = 0, Prefix = 0 };
            All.Entries.AddRange(Entries);
            All.Bytes = Entries.Sum(E => DirEntryLength(E.Name));
            Groups.Add(All);

            while (true)
            {
                LeafGroup Split = null;
                foreach (var G in Groups)
                    if ((G.Bytes > LeafCapacity) && (G.Depth < DirMaxDepth))
                    {
                        Split = G;
                        break;
                    }

                if (Split == null)
                    break;

                Groups.Remove(Split);

                var Left = new LeafGroup { Depth = Split.Depth + 1, Prefix = Split.Prefix << 1 };
                var Right = new LeafGroup { Depth = Split.Depth + 1, Prefix = (Split.Prefix << 1) | 1 };

                foreach (var E in Split.Entries)
                {
                    uint Bit = (E.Hash >> (31 - Split.Depth)) & 1;
                    ((Bit == 0) ? Left : Right).Entries.Add(E);
                }

                Left.Bytes = Left.Entries.Sum(E => DirEntryLength(E.Name));
                Right.Bytes = Right.Entries.Sum(E => DirEntryLength(E.Name));

                Groups.Add(Left);
                Groups.Add(Right);
            }

            if (Groups.Any(G => G.Bytes > LeafCapacity))
                throw new PlanException(
                    "GFS2 directory is too large: one hash bucket exceeds the leaf size");

            int Depth = 1;
            foreach (var G in Groups)
                if (G.Depth > Depth)
                    Depth = G.Depth;

            int Slots = 1 << Depth;
            var Pointers = new ulong[Slots];

            foreach (var G in Groups)
            {
                G.Entries.Sort((A, B) =>
                {
                    int C = A.Hash.CompareTo(B.Hash);
                    if (C != 0)
                        return C;
                    C = Encoding.UTF8.GetByteCount(A.Name).CompareTo(Encoding.UTF8.GetByteCount(B.Name));
                    if (C != 0)
                        return C;
                    return string.CompareOrdinal(A.Name, B.Name);
                });

                G.Block = AllocateOne(StateUsed);
                WriteLeaf(G.Block, G, Dir);

                int Span = 1 << (Depth - G.Depth);
                long First = (long)G.Prefix << (Depth - G.Depth);
                for (int I = 0; I < Span; I++)
                {
                    int Slot = (int)(First + I);
                    if ((Slot >= 0) && (Slot < Slots))
                        Pointers[Slot] = G.Block;
                }
            }

            byte[] Table = new byte[Slots * 8];
            for (int I = 0; I < Slots; I++)
                Gfs2Util.WriteU64(Table, I * 8, Pointers[I]);

            Dir.Depth = Depth;
            Dir.HashTable = Table;
            Dir.HashPointers = Pointers;
            Dir.Flags |= Gfs2Constants.FlagExHash | Gfs2Constants.FlagJData;

            int Leaves = Groups.Count;
            if (Table.Length <= StuffedMax)
            {
                Dir.Height = 0;
                Dir.Size = Table.Length;
                Dir.Blocks = (ulong)(1 + Leaves);
                Dir.Stuffed = Table;
            }
            else
            {
                int Chunk = BlockSize - Gfs2Constants.MetaHeaderSize;
                int TableBlocks = (Table.Length + Chunk - 1) / Chunk;
                Dir.DataBlocks = AllocateBlocks(TableBlocks, StateUsed);
                for (int I = 0; I < TableBlocks; I++)
                {
                    int Off = (int)Dir.DataBlocks[I] * BlockSize;
                    WriteMetaHeader(Image, Off, Gfs2Constants.MetaTypeJd, Gfs2Constants.FormatJd);
                    int Len = Math.Min(Chunk, Table.Length - I * Chunk);
                    Array.Copy(Table, I * Chunk, Image, Off + Gfs2Constants.MetaHeaderSize, Len);
                }

                Dir.Height = 1;
                Dir.Size = Table.Length;
                Dir.TableBlocks = TableBlocks;
                Dir.PointerBlocks = Dir.DataBlocks;
                Dir.Blocks = (ulong)(1 + TableBlocks + Leaves);
            }
        }

        private void WriteLeaf(ulong Block, LeafGroup Group, Node Dir)
        {
            int Off = (int)Block * BlockSize;
            WriteMetaHeader(Image, Off, Gfs2Constants.MetaTypeLf, Gfs2Constants.FormatLf);

            Gfs2Util.WriteU16(Image, Off + 24, (ushort)Group.Depth);
            Gfs2Util.WriteU16(Image, Off + 26, (ushort)Group.Entries.Count);
            Gfs2Util.WriteU32(Image, Off + 28, Gfs2Constants.FormatDe);
            Gfs2Util.WriteU64(Image, Off + 32, 0); // lf_next
            Gfs2Util.WriteU64(Image, Off + 40, Dir.Addr);
            Gfs2Util.WriteU32(Image, Off + 48, 1); // lf_dist
            Gfs2Util.WriteU32(Image, Off + 52, 0);
            Gfs2Util.WriteU64(Image, Off + 56, (ulong)TimeSeconds);

            int Pos = Gfs2Constants.LeafHeaderSize;
            for (int I = 0; I < Group.Entries.Count; I++)
            {
                int Len = DirEntryLength(Group.Entries[I].Name);
                int RecLen = (I == Group.Entries.Count - 1) ? (BlockSize - Pos) : Len;
                WriteDirent(Image, Off + Pos, Group.Entries[I], RecLen);
                Pos += RecLen;
            }
        }

        private static void WriteDirent(byte[] Buf, int Offset, DirEntrySpec Entry, int RecLen)
        {
            byte[] Name = Encoding.UTF8.GetBytes(Entry.Name);

            Gfs2Util.WriteU64(Buf, Offset, Entry.FormalIno);
            Gfs2Util.WriteU64(Buf, Offset + 8, Entry.Addr);
            Gfs2Util.WriteU32(Buf, Offset + 16, Entry.Hash);
            Gfs2Util.WriteU16(Buf, Offset + 20, (ushort)RecLen);
            Gfs2Util.WriteU16(Buf, Offset + 22, (ushort)Name.Length);
            Gfs2Util.WriteU16(Buf, Offset + 24, (ushort)Entry.Type);
            Gfs2Util.WriteU16(Buf, Offset + 26, 0);
            Array.Copy(Name, 0, Buf, Offset + Gfs2Constants.DirEntrySize, Name.Length);
        }

        // ---------------------------------------------------------------- inodes

        private void WriteAllInodes()
        {
            WriteDinode(Journal);
            WriteDinode(Master);
            WriteDinode(Jindex);
            WriteDinode(PerNode);
            WriteDinode(InumRange);
            WriteDinode(StatfsChange);
            WriteDinode(QuotaChange);
            WriteDinode(Inum);
            WriteDinode(Statfs);
            WriteDinode(Rindex);
            WriteDinode(Quota);
            WriteDinode(Root);

            foreach (var N in Nodes)
                WriteDinode(N);
        }

        private static ushort ModeOf(Node N)
        {
            switch (N.Kind)
            {
                case NodeKind.Directory: return (ushort)(0x4000 | N.PermMode);
                case NodeKind.SymLink: return (ushort)(0xA000 | N.PermMode);
                case NodeKind.Character: return (ushort)(0x2000 | N.PermMode);
                case NodeKind.Block: return (ushort)(0x6000 | N.PermMode);
                case NodeKind.Fifo: return (ushort)(0x1000 | N.PermMode);
                case NodeKind.Socket: return (ushort)(0xC000 | N.PermMode);
                default: return (ushort)(0x8000 | N.PermMode);
            }
        }

        private void WriteDinode(Node N)
        {
            int Off = (int)N.Addr * BlockSize;
            var Buf = new byte[BlockSize];

            long Modified = NyaFs.Filesystem.Universal.Helper.FsHelper.HasTimestamp(N.Modified)
                ? NyaFs.Filesystem.Universal.Helper.FsHelper.ToUnixSeconds(N.Modified)
                : TimeSeconds;
            long Created = NyaFs.Filesystem.Universal.Helper.FsHelper.HasTimestamp(N.Created)
                ? NyaFs.Filesystem.Universal.Helper.FsHelper.ToUnixSeconds(N.Created)
                : Modified;

            WriteMetaHeader(Buf, 0, Gfs2Constants.MetaTypeDi, Gfs2Constants.FormatDi);
            Gfs2Util.WriteU64(Buf, 24, N.FormalIno);
            Gfs2Util.WriteU64(Buf, 32, N.Addr);
            Gfs2Util.WriteU32(Buf, 40, ModeOf(N));
            Gfs2Util.WriteU32(Buf, 44, N.Uid);
            Gfs2Util.WriteU32(Buf, 48, N.Gid);
            Gfs2Util.WriteU32(Buf, 52, (uint)(((N.Links == 0) ? 1u : N.Links) + (uint)N.ExtraLinkCount));
            Gfs2Util.WriteU64(Buf, 56, (ulong)Math.Max(N.Size, 0));
            Gfs2Util.WriteU64(Buf, 64, N.Blocks);
            Gfs2Util.WriteU64(Buf, 72, (ulong)Modified);
            Gfs2Util.WriteU64(Buf, 80, (ulong)Modified);
            Gfs2Util.WriteU64(Buf, 88, (ulong)Created);
            Gfs2Util.WriteU32(Buf, 96, N.Major);
            Gfs2Util.WriteU32(Buf, 100, N.Minor);
            Gfs2Util.WriteU64(Buf, 104, N.Addr);       // di_goal_meta
            Gfs2Util.WriteU64(Buf, 112, N.Addr);       // di_goal_data
            Gfs2Util.WriteU64(Buf, 120, 0);            // di_generation
            Gfs2Util.WriteU32(Buf, 128, N.Flags);
            Gfs2Util.WriteU32(Buf, 132, N.PayloadFormat);
            Gfs2Util.WriteU16(Buf, 136, 0);
            Gfs2Util.WriteU16(Buf, 138, (ushort)N.Height);
            Gfs2Util.WriteU32(Buf, 140, 0);
            Gfs2Util.WriteU16(Buf, 144, 0);
            Gfs2Util.WriteU16(Buf, 146, (ushort)N.Depth);
            Gfs2Util.WriteU32(Buf, 148, N.DirEntries);
            Gfs2Util.WriteU64(Buf, 168, 0);            // di_eattr

            if (N.Height == 0 && N.Stuffed != null)
            {
                int Copy = Math.Min(N.Stuffed.Length, StuffedMax);
                Array.Copy(N.Stuffed, 0, Buf, Gfs2Constants.DinodeSize, Copy);
            }
            else if (N.Height > 0)
            {
                for (int I = 0; (I < N.PointerBlocks.Count) && (I < DinodePtrs); I++)
                    Gfs2Util.WriteU64(Buf, Gfs2Constants.DinodeSize + I * 8, N.PointerBlocks[I]);
            }

            Array.Copy(Buf, 0, Image, Off, BlockSize);
        }

        private static void WriteMetaHeader(byte[] Buf, int Offset, uint Type, uint Format)
        {
            Gfs2Util.WriteU32(Buf, Offset, Gfs2Constants.Magic);
            Gfs2Util.WriteU32(Buf, Offset + 4, Type);
            Gfs2Util.WriteU64(Buf, Offset + 8, 0);
            Gfs2Util.WriteU32(Buf, Offset + 16, Format);
            Gfs2Util.WriteU32(Buf, Offset + 20, 0);
        }

        // ------------------------------------------------------------ superblock

        private void WriteSuperblock()
        {
            int Off = SuperblockAddr * BlockSize;

            WriteMetaHeader(Image, Off, Gfs2Constants.MetaTypeSb, Gfs2Constants.FormatSb);

            Gfs2Util.WriteU32(Image, Off + 24, 1802);   // sb_fs_format
            Gfs2Util.WriteU32(Image, Off + 28, 1900);   // sb_multihost_format
            Gfs2Util.WriteU32(Image, Off + 32, 0);
            Gfs2Util.WriteU32(Image, Off + 36, BlockSize);
            Gfs2Util.WriteU32(Image, Off + 40, 12);     // sb_bsize_shift
            Gfs2Util.WriteU32(Image, Off + 44, 0);

            Gfs2Util.WriteU64(Image, Off + 48, Master.FormalIno);
            Gfs2Util.WriteU64(Image, Off + 56, Master.Addr);
            Gfs2Util.WriteU64(Image, Off + 80, Root.FormalIno);
            Gfs2Util.WriteU64(Image, Off + 88, Root.Addr);

            Gfs2Util.WriteCString(Image, Off + 96, 64, "lock_nolock");
            Gfs2Util.WriteCString(Image, Off + 160, 64, Label);

            Array.Copy(VolumeUuid, 0, Image, Off + 256, 16);
        }

        // --------------------------------------------------------- resource groups

        private void WriteResourceGroups()
        {
            for (int I = 0; I < Rgs.Count; I++)
            {
                var Rg = Rgs[I];
                int Off = (int)Rg.Addr * BlockSize;

                Rg.Free = 0;
                Rg.Dinodes = 0;
                for (int K = 0; K < Rg.Data; K++)
                {
                    int State = Rg.Get(K);
                    if (State == StateFree)
                        Rg.Free++;
                    else if (State == StateDinode)
                        Rg.Dinodes++;
                }

                WriteMetaHeader(Image, Off, Gfs2Constants.MetaTypeRg, Gfs2Constants.FormatRg);
                Gfs2Util.WriteU32(Image, Off + 24, 0);                 // rg_flags
                Gfs2Util.WriteU32(Image, Off + 28, Rg.Free);
                Gfs2Util.WriteU32(Image, Off + 32, Rg.Dinodes);
                Gfs2Util.WriteU32(Image, Off + 36,
                    (I + 1 < Rgs.Count) ? (uint)(Rgs[I + 1].Addr - Rg.Addr) : 0);
                Gfs2Util.WriteU64(Image, Off + 40, 0);                 // rg_igeneration
                Gfs2Util.WriteU64(Image, Off + 48, Rg.Data0);
                Gfs2Util.WriteU32(Image, Off + 56, (uint)Rg.Data);
                Gfs2Util.WriteU32(Image, Off + 60, (uint)Rg.BitBytes);
                Gfs2Util.WriteU32(Image, Off + 64, 0);                 // rg_crc

                // Bitmaps start after the rgrp structure (first block) and after the
                // metadata header in the additional bitmap blocks.
                int Pos = 0;
                for (int B = 0; B < Rg.Length; B++)
                {
                    int BlockOff = Off + B * BlockSize;
                    int Start = (B == 0) ? 128 : Gfs2Constants.MetaHeaderSize;
                    int Available = BlockSize - Start;
                    int Len = Math.Min(Available, Rg.BitBytes - Pos);
                    if (Len <= 0)
                        break;

                    if (B > 0)
                        WriteMetaHeader(Image, BlockOff, 3 /* RB */, 300);

                    Array.Copy(Rg.Bitmap, Pos, Image, BlockOff + Start, Len);
                    Pos += Len;
                }

                // rg_crc covers the 128-byte gfs2_rgrp structure with rg_crc = 0.
                Gfs2Util.WriteU32(Image, Off + 64, Gfs2Util.Crc32(Image, Off, 128));
            }
        }

        private void ComputeStatfs()
        {
            StatfsTotal = 0;
            StatfsFree = 0;
            StatfsDinodes = 0;

            foreach (var Rg in Rgs)
            {
                StatfsTotal += (uint)Rg.Data;
                StatfsFree += Rg.Free;
                StatfsDinodes += Rg.Dinodes;
            }
        }

        private void WriteStatfsInode()
        {
            int Off = (int)Statfs.Addr * BlockSize + Gfs2Constants.DinodeSize;
            Gfs2Util.WriteU64(Image, Off, StatfsTotal);
            Gfs2Util.WriteU64(Image, Off + 8, StatfsFree);
            Gfs2Util.WriteU64(Image, Off + 16, StatfsDinodes);

            int InumOff = (int)Inum.Addr * BlockSize + Gfs2Constants.DinodeSize;
            Gfs2Util.WriteU64(Image, InumOff, NextFormal);
            Gfs2Util.WriteU64(Image, InumOff + 8, 0);
        }
    }
}
