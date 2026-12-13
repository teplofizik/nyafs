using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFs.Filesystem.Ocfs2
{
    /// <summary>
    /// OCFS2 image builder ("max-compat" layout).
    ///
    /// The produced volume has no incompatible feature flags: 4 KiB blocks and
    /// clusters, one node slot, a single cluster group (or more for volumes larger
    /// than 126 MiB), the standard 13 system inodes, a 4 MiB journal with a valid
    /// JBD2 superblock and an empty lost+found.  This is the layout
    /// <c>mkfs.ocfs2 --fs-features=nosparse,...</c> creates and exactly what
    /// <c>fsck.ocfs2 -fn</c> accepts.
    ///
    /// Supported: regular files, directories, fast/extent symlinks,
    /// character/block devices, fifos, sockets, uid/gid/mode, inline xattrs read
    /// back, and hard links (one dinode, several directory entries,
    /// <c>i_links_count</c> bumped).
    ///
    /// Not supported: extent trees (more than 243 extents per inode), indexed
    /// directories, inline data, sparse files, xattr writing.
    /// </summary>
    public sealed class Ocfs2FsBuilder : IFilesystemBuilder, IFilesystemTimeBuilder, IFilesystemHardlinkBuilder
    {
        public const int BlockSize = 4096;
        public const int ClusterSize = 4096;

        /// <summary>Smallest image mkfs.ocfs2 accepts for this geometry.</summary>
        public const long MinimumBytes = 12L * 1024 * 1024;

        /// <summary>Largest image this builder produces (ftruncate target / int index limits).</summary>
        public const long MaximumBytes = 2L * 1024 * 1024 * 1024;

        private const int MaxNameLength = 255;
        private const int MaxExtentRecs = (BlockSize - 0xC0 - 0x10) / 0x10;   // 243
        private const int FastSymlinkMax = BlockSize - 0xC0;                  // 3904
        private const int ChainRecsPerInode = (BlockSize - 0xD0) / 16;        // 243
        private const int ClusterGroupMaxBits = (BlockSize - 0x40) * 8;       // 32256
        private const int Ocfs2SuperblockBlock = 2;
        private const int JournalClusters = 1024;                             // 4 MiB
        private const int HeartbeatClusters = 256;                            // (O2NM_MAX_NODES + 1) blocks

        // Fixed system inode numbers.
        private const ulong RootInode = 5;
        private const ulong SystemDirInode = 6;
        private const ulong BadBlocksInode = 7;
        private const ulong GlobalInodeAllocInode = 8;
        private const ulong SlotMapInode = 9;
        private const ulong HeartbeatInode = 10;
        private const ulong GlobalBitmapInode = 11;
        private const ulong OrphanDirInode = 12;
        private const ulong ExtentAllocInode = 13;
        private const ulong InodeAllocInode = 14;
        private const ulong JournalInode = 15;
        private const ulong LocalAllocInode = 16;
        private const ulong TruncateLogInode = 17;

        private const int GlobalInodeGroupStart = 4;
        private const int GlobalInodeGroupBits = 14;                          // gd + inodes 5..17
        private const int SlotInodeGroupStart = GlobalInodeGroupStart + GlobalInodeGroupBits;

        // ocfs2_dinode i_flags
        private const uint ValidFlag = 0x00000001;
        private const uint SystemFlag = 0x00000010;
        private const uint SuperBlockFlag = 0x00000020;
        private const uint LocalAllocFlag = 0x00000040;
        private const uint BitmapFlag = 0x00000080;
        private const uint JournalFlag = 0x00000100;
        private const uint HeartbeatFlag = 0x00000200;
        private const uint ChainFlag = 0x00000400;
        private const uint DeallocFlag = 0x00000800;

        private const uint CompatJbd2Sb = 0x0002;
        private const uint IncompatLocalMount = 0x0008;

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

        private sealed class Extent
        {
            public uint Cpos;
            public uint Clusters;
            public ulong Blkno;
        }

        /// <summary>An extra name in a directory that resolves to an already written inode.</summary>
        private sealed class ExtraDirEntry
        {
            public string Name;
            public Node Target;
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
            public uint Rdev;
            public uint DevMajor;
            public uint DevMinor;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();

            /// <summary>Additional names (hard links) in this directory pointing at existing inodes.</summary>
            public readonly List<ExtraDirEntry> ExtraEntries = new List<ExtraDirEntry>();

            // layout
            public ulong Inode;
            public ushort Links;
            public int ExtraLinkCount;
            public long Size;
            public uint Clusters;
            public readonly List<Extent> Extents = new List<Extent>();
            public readonly List<byte[]> DirBlocks = new List<byte[]>();
            public int DirUsed;
            public int DirLastEntry = -1;
            public DateTime Created;
            public DateTime Modified;
        }

        private readonly long RequestedBytes;
        private readonly string Label;
        private readonly bool LocalMount;
        private readonly Random Rng = new Random();
        private readonly uint VolumeGeneration;

        private readonly List<Node> Nodes = new List<Node>();
        private readonly Dictionary<string, Node> NodeByPath = new Dictionary<string, Node>(StringComparer.Ordinal);
        private Node Root;
        private Node SystemDir;
        private Node OrphanDir;
        private Node LostFound;
        private bool InternalLostFound = true;

        private byte[] Image;
        private long TotalClusters;
        private int ClusterGroupBits;
        private int ClusterGroupCount;
        private readonly List<long> GroupDescs = new List<long>();
        private bool[] UsedClusters;
        private long NextCluster;
        private int SlotInodeCount;
        private byte[] VolumeUuid = new byte[16];
        private uint UsedClusterCount;
        private long TimeSeconds;

        /// <param name="RequestedBytes">Requested volume size in bytes (0 = minimum that fits).</param>
        /// <param name="Label">Volume label (up to 64 bytes).</param>
        /// <param name="LocalMount">Set the LOCAL_MOUNT incompat flag (single node, no cluster stack).</param>
        public Ocfs2FsBuilder(long RequestedBytes, string Label = null, bool LocalMount = false)
        {
            this.RequestedBytes = RequestedBytes;
            this.Label = Label ?? "NYAOCFS2";
            this.LocalMount = LocalMount;
            VolumeGeneration = (uint)Rng.Next(int.MinValue, int.MaxValue) ^ (uint)Environment.TickCount;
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

        private Node EnsureRoot()
        {            if (Root == null)
            {
                Root = new Node
                {
                    Name = "",
                    Path = "/",
                    Kind = NodeKind.Directory,
                    PermMode = 0x1ED,
                    Links = 0
                };
                NodeByPath["/"] = Root;
            }

            return Root;
        }

        private Node EnsureNode(string Path, NodeKind Kind, byte[] Content, byte[] Target, uint Rdev,
            uint User, uint Group, ushort Mode)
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

            Node Parent = EnsureNode(GetParent(Normalized), NodeKind.Directory, null, null, 0, 0, 0, 0x1ED);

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
                Rdev = Rdev,
                Parent = Parent,
                Links = (Kind == NodeKind.Directory) ? (ushort)0 : (ushort)1
            };

            Parent.Children.Add(N);
            Nodes.Add(N);
            NodeByPath[Normalized] = N;
            return N;
        }

        public void Directory(string Path, uint User, uint Group, uint Mode) =>
            EnsureNode(Path, NodeKind.Directory, null, null, 0, User, Group, (ushort)(Mode & 0xFFF));

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode) =>
            EnsureNode(Path, NodeKind.File, Content ?? Array.Empty<byte>(), null, 0, User, Group, (ushort)(Mode & 0xFFF));

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            EnsureNode(Path, NodeKind.SymLink, null, Encoding.UTF8.GetBytes(Target ?? ""), 0,
                User, Group, (ushort)(Mode & 0xFFF));

        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode)
        {
            var N = EnsureNode(Path, NodeKind.Character, null, null, EncodeRdev(Major, Minor),
                User, Group, (ushort)(Mode & 0xFFF));
            N.DevMajor = Major;
            N.DevMinor = Minor;
        }

        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode)
        {
            var N = EnsureNode(Path, NodeKind.Block, null, null, EncodeRdev(Major, Minor),
                User, Group, (ushort)(Mode & 0xFFF));
            N.DevMajor = Major;
            N.DevMinor = Minor;
        }

        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            EnsureNode(Path, NodeKind.Fifo, null, null, 0, User, Group, (ushort)(Mode & 0xFFF));

        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            EnsureNode(Path, NodeKind.Socket, null, null, 0, User, Group, (ushort)(Mode & 0xFFF));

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

        /// <summary>
        /// Add another directory entry for an inode that was already written (hard link).
        ///
        /// The entry stores the existing block number and only <c>i_links_count</c> of the
        /// target changes; no inode, clusters or extended attributes are allocated.
        /// </summary>
        public void HardLink(string Path, string TargetPath, uint User, uint Group, uint Mode)
        {
            var Target = FindNode(TargetPath);
            if (Target == null)
                throw new ArgumentException($"OCFS2: hard link target '{TargetPath}' does not exist");

            if (Target.Kind == NodeKind.Directory)
                throw new ArgumentException($"OCFS2: directory '{TargetPath}' cannot be hard linked");

            string NewPath = (string.IsNullOrEmpty(Path) || (Path == "/"))
                ? "/"
                : Path.Replace('\\', '/').TrimEnd('/');

            var Existing = FindNode(NewPath);
            if (Existing != null)
            {
                if (ReferenceEquals(Existing, Target))
                    return;

                throw new ArgumentException($"OCFS2: hard link name '{Path}' already exists");
            }

            string ParentPath = GetParent(NewPath);
            var Parent = FindNode(ParentPath);
            if ((Parent == null) || (Parent.Kind != NodeKind.Directory))
                throw new InvalidOperationException($"OCFS2: no parent directory for hard link '{Path}'");

            string Name = GetName(NewPath);
            if ((Name.Length == 0) || (Name == ".") || (Name == ".."))
                throw new ArgumentException($"OCFS2: invalid hard link name '{Path}'");
            if (Encoding.UTF8.GetByteCount(Name) > MaxNameLength)
                throw new ArgumentException(
                    $"OCFS2: hard link name '{Name}' is longer than {MaxNameLength} bytes");
            if (Parent.Children.Exists(C => C.Name == Name) ||
                Parent.ExtraEntries.Exists(E => E.Name == Name))
                throw new ArgumentException($"OCFS2: hard link name '{Path}' already exists");

            Parent.ExtraEntries.Add(new ExtraDirEntry { Name = Name, Target = Target });
            NodeByPath[NewPath] = Target;
            Target.ExtraLinkCount++;
        }

        // ------------------------------------------------------- device numbers

        /// <summary>Encode a device number the way ocfs2 stores i_rdev (new_encode_dev).</summary>
        internal static uint EncodeRdev(uint Major, uint Minor)
        {
            return (Minor & 0xFFu) | (Major << 8) | ((Minor & 0xFFFFFF00u) << 12);
        }

        // ------------------------------------------------------------- validation

        /// <summary>Bytes the fixed part of the volume needs before any file data.</summary>
        private static long FixedOverheadBytes(int SlotInodes) =>
            (long)(SlotInodeGroupStart + 1 + SlotInodes) * BlockSize +
            (long)(HeartbeatClusters + JournalClusters) * ClusterSize;

        /// <summary>Suggested image size for a filesystem tree (used when FsSize is not set).</summary>
        public static long ImageSize(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            long Content = 0;
            long Entries = 0;
            if ((Fs != null) && (Fs.Fs != null) && (Fs.Fs.Root != null))
                Measure(Fs.Fs.Root, ref Content, ref Entries);

            long Size = FixedOverheadBytes(256) + Content + Entries + (1024L * 1024);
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
                Log.Error(0, "OCFS2 writer has no filesystem tree");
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

        // ------------------------------------------------------------------ build

        public byte[] GetFilesystemImage()
        {
            long Size = RequestedBytes;
            if (Size > 0)
            {
                Size = (Size + BlockSize - 1) & ~(long)(BlockSize - 1);
                if (Size < MinimumBytes)
                    Size = MinimumBytes;
                if (Size > MaximumBytes)
                    throw new InvalidOperationException($"OCFS2 images are limited to {MaximumBytes} bytes");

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

            throw new InvalidOperationException("OCFS2 image is too small for the requested files");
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

            long Size = FixedOverheadBytes(Nodes.Count + 2) + Content + Entries + (1024L * 1024);
            if (Size < MinimumBytes)
                Size = MinimumBytes;

            return (Size + BlockSize - 1) & ~(long)(BlockSize - 1);
        }

        private void CollectAndCheck(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            Nodes.Clear();
            NodeByPath.Clear();
            Root = null;

            Collect(Fs.Fs.Root);

            if ((Fs.Fs.Root.Xattrs != null) && (Fs.Fs.Root.Xattrs.Count > 0))
                throw new PlanException(
                    $"OCFS2 writer does not support extended attributes " +
                    $"('{Fs.Fs.Root.Xattrs.Keys.First()}' on '/')");

            var Lost = Nodes.FirstOrDefault(N => (N.Parent == Root) && (N.Name == "lost+found"));
            if ((Lost != null) && (Lost.Kind != NodeKind.Directory))
                throw new PlanException(
                    "OCFS2 reserves the root name 'lost+found' for the lost+found directory");

            foreach (var N in Nodes)
            {
                if ((N.Name != null) && (N.Name.Length > 0))
                {
                    int NameBytes = Encoding.UTF8.GetByteCount(N.Name);
                    if (N.Name.Contains("/"))
                        throw new PlanException($"OCFS2 name contains '/': {N.Name}");
                    if (NameBytes > MaxNameLength)
                        throw new PlanException($"name '{N.Name}' is longer than {MaxNameLength} bytes");
                }

                if (N.Kind == NodeKind.Character || N.Kind == NodeKind.Block)
                {
                    if (N.DevMajor > 0xFFF)
                        throw new PlanException($"device '{N.Path}' major number is larger than 12 bits");
                    if (N.DevMinor > 0xFFFFF)
                        throw new PlanException($"device '{N.Path}' minor number is larger than 20 bits");
                }

                if (N.Kind == NodeKind.SymLink)
                {
                    if (N.LinkTarget == null)
                        throw new PlanException($"symlink '{N.Path}' has no target");
                    if (N.LinkTarget.LongLength > 64 * 1024)
                        throw new PlanException($"symlink '{N.Path}' target is larger than 64 KiB");
                }

                if (N.Kind == NodeKind.File)
                {
                    if ((N.Content?.LongLength ?? 0) > MaximumBytes / 2)
                        throw new PlanException($"file '{N.Path}' is larger than 1 GiB");
                }
            }

            // Duplicate name detection per directory.
            foreach (var Dir in AllDirectories())
            {
                var Names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var C in Dir.Children)
                    if (!Names.Add(C.Name))
                        throw new PlanException($"OCFS2 duplicate name '{C.Name}' in one directory");
                foreach (var L in Dir.ExtraEntries)
                    if (!Names.Add(L.Name))
                        throw new PlanException($"OCFS2 duplicate name '{L.Name}' in one directory");
            }
        }

        private void Collect(Universal.Items.Dir Dir)
        {
            EnsureNode(Dir.Filename, NodeKind.Directory, null, null, 0,
                Dir.User, Dir.Group, (ushort)(Dir.Mode & 0xFFF));

            var Seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var I in Dir.Items)
            {
                if (!Seen.Add(I.ShortFilename))
                    throw new PlanException(
                        $"OCFS2 duplicate name '{I.ShortFilename}' in one directory");

                if ((I.Xattrs != null) && (I.Xattrs.Count > 0))
                    throw new PlanException(
                        $"OCFS2 writer does not support extended attributes " +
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
                            $"OCFS2 has no entry for '{I.Filename}' ({I.ItemType})");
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

        // ------------------------------------------------------------------- plan

        private void Plan(long Size)
        {
            EnsureRoot();

            if (Nodes.Count > 32000)
                throw new PlanException("OCFS2 writer supports at most 32000 user inodes");

            CollectAndCheckInternal();
            PrepareLostFound();

            TotalClusters = Size / ClusterSize;
            if (TotalClusters < 4)
                throw new PlanException("OCFS2 image is too small");

            SetupGeometry();
            BuildVolume();
        }

        private void CollectAndCheckInternal()
        {
            // The tree was already collected by the IFilesystemBuilder calls; only the
            // structural checks happen here (they do not touch the tree).
            foreach (var N in Nodes)
                if ((N.Name != null) && (N.Name.Length > 0) && (N.Name.IndexOf('/') >= 0))
                    throw new PlanException($"OCFS2 name contains '/': {N.Name}");

            foreach (var Dir in AllDirectories())
            {
                var Names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var C in Dir.Children)
                    if (!Names.Add(C.Name))
                        throw new PlanException($"OCFS2 duplicate name '{C.Name}' in one directory");
            }
        }

        /// <summary>
        /// Decide whether the tree already carries the volume's lost+found directory
        /// (a loaded OCFS2 image does). Such a directory is re-used so that writing a
        /// loaded volume back does not fail or duplicate the entry.
        /// </summary>
        private void PrepareLostFound()
        {
            Node Existing = Root.Children.FirstOrDefault(C => C.Name == "lost+found");

            if (Existing == null)
            {
                InternalLostFound = true;
                LostFound = null;
                return;
            }

            if (Existing.Kind != NodeKind.Directory)
                throw new PlanException(
                    "OCFS2 reserves the root name 'lost+found' for the lost+found directory");

            InternalLostFound = false;
            LostFound = Existing;
        }

        private void SetupGeometry()
        {
            ClusterGroupBits = ClusterGroupMaxBits;
            if (ClusterGroupBits > TotalClusters)
                ClusterGroupBits = (int)TotalClusters;

            ClusterGroupCount = (int)((TotalClusters + ClusterGroupBits - 1) / ClusterGroupBits);
            if (ClusterGroupCount > ChainRecsPerInode)
                throw new PlanException($"OCFS2 volume is too large: {ClusterGroupCount} cluster groups");

            GroupDescs.Clear();
            GroupDescs.Add(3);
            for (int G = 1; G < ClusterGroupCount; G++)
                GroupDescs.Add((long)G * ClusterGroupBits);

            SlotInodeCount = Nodes.Count + (InternalLostFound ? 1 : 0);

            long DataStart = SlotInodeGroupStart + 1 + SlotInodeCount;
            long LastInodeCluster = SlotInodeGroupStart + SlotInodeCount;

            if (LastInodeCluster >= TotalClusters)
                throw new PlanException("OCFS2 image is too small for the inode tables", true);

            foreach (long Gd in GroupDescs)
                if ((Gd > SlotInodeGroupStart) && (Gd <= LastInodeCluster))
                    throw new PlanException("OCFS2 image is too small: a cluster group descriptor overlaps the inode table", true);

            if (DataStart >= TotalClusters)
                throw new PlanException("OCFS2 image is too small for the system files", true);

            UsedClusters = new bool[TotalClusters];
            MarkUsed(0, 4);
            foreach (long Gd in GroupDescs)
                MarkUsed(Gd, 1);
            MarkUsed(GlobalInodeGroupStart, GlobalInodeGroupBits);
            MarkUsed(SlotInodeGroupStart, SlotInodeCount + 1);

            NextCluster = DataStart;
        }

        private void MarkUsed(long Start, long Count)
        {
            for (long I = Start; (I < Start + Count) && (I < TotalClusters); I++)
                UsedClusters[I] = true;
        }

        // -------------------------------------------------------------- allocation

        /// <summary>
        /// Allocate up to <paramref name="Want"/> consecutive clusters in the data area.
        /// Stops at a reserved cluster (cluster group descriptor) so that callers produce
        /// one extent record per run.
        /// </summary>
        private long AllocateRun(long Want, out long Count)
        {
            while ((NextCluster < TotalClusters) && UsedClusters[NextCluster])
                NextCluster++;

            if (NextCluster >= TotalClusters)
                throw new PlanException("OCFS2 image has no space left", true);

            long Start = NextCluster;
            Count = 0;
            while ((Count < Want) && (NextCluster < TotalClusters) && !UsedClusters[NextCluster])
            {
                UsedClusters[NextCluster] = true;
                NextCluster++;
                Count++;
            }

            return Start;
        }

        private void AddExtent(Node N, uint Cpos, long Blkno, long Clusters)
        {
            if (Clusters <= 0)
                return;

            if (N.Extents.Count > 0)
            {
                var Last = N.Extents[N.Extents.Count - 1];
                if (((ulong)(Last.Blkno + Last.Clusters) == (ulong)Blkno) &&
                    ((uint)(Last.Cpos + Last.Clusters) == Cpos))
                {
                    Last.Clusters += (uint)Clusters;
                    return;
                }
            }

            N.Extents.Add(new Extent
            {
                Cpos = Cpos,
                Clusters = (uint)Clusters,
                Blkno = (ulong)Blkno
            });

            if (N.Extents.Count > MaxExtentRecs)
                throw new PlanException(
                    $"'{N.Path}' is too fragmented: more than {MaxExtentRecs} extents " +
                    "(OCFS2 writer limit)");
        }

        private void AllocateData(Node N, byte[] Data, int Length)
        {
            long Remaining = ((long)Length + ClusterSize - 1) / ClusterSize;
            long Written = 0;
            uint Cpos = 0;

            while (Remaining > 0)
            {
                long Blk = AllocateRun(Remaining, out long Got);
                AddExtent(N, Cpos, Blk, Got);

                for (long I = 0; I < Got * ClusterSize; I++)
                {
                    long Dst = Blk * ClusterSize + I;
                    long Src = Written + I;
                    if (Src < Length)
                        Image[Dst] = Data[Src];
                }

                Written += Got * ClusterSize;
                Remaining -= Got;
                Cpos += (uint)Got;
                N.Clusters += (uint)Got;
            }
        }

        // ------------------------------------------------------------------ build

        private void BuildVolume()
        {
            long Bytes = TotalClusters * ClusterSize;
            Image = new byte[Bytes];
            TimeSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Rng.NextBytes(VolumeUuid);
            UsedClusterCount = 0;

            foreach (var N in Nodes)
            {
                N.Clusters = 0;
                N.Extents.Clear();
                N.DirBlocks.Clear();
                N.DirUsed = 0;
                N.DirLastEntry = -1;
                N.Links = (ushort)((N.Kind == NodeKind.Directory) ? 0 : 1);
            }

            Root.Links = 0;

            AssignInodes();

            CreateSystemNodes();
            BuildSystemData();
            BuildChildren(Root);

            // Count used clusters once everything is placed.
            UsedClusterCount = 0;
            for (long I = 0; I < TotalClusters; I++)
                if (UsedClusters[I])
                    UsedClusterCount++;

            WriteLeadingSpace();
            WriteSuperblock();
            WriteSystemInodes();
            WriteUserInodes();
            WriteGroupDescs();
            WriteInodeGroupDescs();
            WriteJournalSuperblock();
        }

        /// <summary>Group descriptors of the two inode chain allocators.</summary>
        private void WriteInodeGroupDescs()
        {
            WriteChainGroupDesc(GlobalInodeGroupStart, GlobalInodeAllocInode, GlobalInodeGroupBits);
            WriteChainGroupDesc(SlotInodeGroupStart, InodeAllocInode, SlotInodeCount + 1);
        }

        private void WriteChainGroupDesc(long Blk, ulong Parent, int Bits)
        {
            int Used = (int)CountUsed(Blk, Bits);

            int Off = (int)(Blk * BlockSize);
            var Gd = new byte[BlockSize];

            WriteAscii(Gd, 0x00, "GROUP01");
            WriteU16(Gd, 0x08, (ushort)(BlockSize - 0x40));
            WriteU16(Gd, 0x0A, (ushort)Bits);
            WriteU16(Gd, 0x0C, (ushort)(Bits - Used));
            WriteU16(Gd, 0x0E, 0);
            WriteU32(Gd, 0x10, VolumeGeneration);
            WriteU64(Gd, 0x20, Parent);
            WriteU64(Gd, 0x28, (ulong)Blk);

            for (int I = 0; I < Bits; I++)
                if (UsedClusters[Blk + I])
                    Gd[0x40 + I / 8] |= (byte)(1 << (I % 8));

            Array.Copy(Gd, 0, Image, Off, BlockSize);
        }

        private void AssignInodes()
        {
            if (!InternalLostFound)
            {
                // Re-use the lost+found directory of a loaded volume; give it the
                // first slot inode so the layout stays stable.
                LostFound.Inode = (ulong)(SlotInodeGroupStart + 1);
                Root.Children.Remove(LostFound);
                Root.Children.Insert(0, LostFound);

                ulong First = (ulong)(SlotInodeGroupStart + 2);
                AssignInodeWalk(Root, ref First);
                return;
            }

            if (Root.Children.Any(C => (C != LostFound) && (C.Name == "lost+found")))
                throw new PlanException(
                    "OCFS2 reserves the name 'lost+found' in the root directory for a directory");

            if (LostFound != null)
                Root.Children.Remove(LostFound);

            LostFound = new Node
            {
                Name = "lost+found",
                Path = "/lost+found",
                Kind = NodeKind.Directory,
                PermMode = 0x1ED,
                Parent = Root,
                Links = 0,
                Inode = (ulong)(SlotInodeGroupStart + 1)
            };

            Root.Children.Insert(0, LostFound);

            ulong Next = (ulong)(SlotInodeGroupStart + 2);
            AssignInodeWalk(Root, ref Next);
        }

        private void AssignInodeWalk(Node Dir, ref ulong Next)
        {
            foreach (var C in Dir.Children)
            {
                if (C == LostFound)
                {
                    // The volume's lost+found keeps its pre-assigned inode; its
                    // children (if it was loaded from an image) still need some.
                    if (!InternalLostFound)
                        AssignInodeWalk(C, ref Next);
                    continue;
                }

                C.Inode = Next++;
                if (C.Kind == NodeKind.Directory)
                    AssignInodeWalk(C, ref Next);
            }
        }

        private void CreateSystemNodes()
        {
            Root.Inode = RootInode;
            Root.Links = 0; // subdirectories are counted while the directory is written

            SystemDir = new Node
            {
                Name = "system.dir",
                Path = "(system)",
                Kind = NodeKind.Directory,
                PermMode = 0x1ED,
                Inode = SystemDirInode,
                Links = 0
            };

            OrphanDir = new Node
            {
                Name = "orphan_dir:0000",
                Path = "(system)/orphan_dir:0000",
                Kind = NodeKind.Directory,
                PermMode = 0x1ED,
                Inode = OrphanDirInode,
                Links = 0
            };
        }

        private void BuildSystemData()
        {
            // root directory: ".", ".." and (for a fresh volume) lost+found
            BuildDirectoryContent(Root, Root);
            if (InternalLostFound)
                AddEntry(Root, "lost+found", LostFound.Inode, 2);

            // system directory: itself plus the eleven system files and orphan dir
            BuildDirectoryContent(SystemDir, SystemDir);
            AddEntry(SystemDir, "bad_blocks", BadBlocksInode, 1);
            AddEntry(SystemDir, "global_inode_alloc", GlobalInodeAllocInode, 1);
            AddEntry(SystemDir, "slot_map", SlotMapInode, 1);
            AddEntry(SystemDir, "heartbeat", HeartbeatInode, 1);
            AddEntry(SystemDir, "global_bitmap", GlobalBitmapInode, 1);
            AddEntry(SystemDir, "orphan_dir:0000", OrphanDirInode, 2);
            AddEntry(SystemDir, "extent_alloc:0000", ExtentAllocInode, 1);
            AddEntry(SystemDir, "inode_alloc:0000", InodeAllocInode, 1);
            AddEntry(SystemDir, "journal:0000", JournalInode, 1);
            AddEntry(SystemDir, "local_alloc:0000", LocalAllocInode, 1);
            AddEntry(SystemDir, "truncate_log:0000", TruncateLogInode, 1);

            // orphan directory
            BuildDirectoryContent(OrphanDir, SystemDir);

            // heartbeat file
            var Heartbeat = new Node
            {
                Name = "heartbeat",
                Path = "(system)/heartbeat",
                Kind = NodeKind.File,
                Inode = HeartbeatInode,
                PermMode = 0x1A4
            };
            NodeByPath[Heartbeat.Path] = Heartbeat;
            Heartbeat.Size = HeartbeatClusters * ClusterSize;
            AllocateData(Heartbeat, new byte[HeartbeatClusters * ClusterSize], HeartbeatClusters * ClusterSize);

            // journal
            var Journal = new Node
            {
                Name = "journal:0000",
                Path = "(system)/journal:0000",
                Kind = NodeKind.File,
                Inode = JournalInode,
                PermMode = 0x1A4
            };
            NodeByPath[Journal.Path] = Journal;
            Journal.Size = JournalClusters * ClusterSize;
            AllocateData(Journal, new byte[JournalClusters * ClusterSize], JournalClusters * ClusterSize);

            // slot map
            byte[] SlotMapData = new byte[ClusterSize];
            for (int I = 0; I < SlotMapData.Length; I++)
                SlotMapData[I] = 0xFF;

            var SlotMap = new Node
            {
                Name = "slot_map",
                Path = "(system)/slot_map",
                Kind = NodeKind.File,
                Inode = SlotMapInode,
                PermMode = 0x1A4
            };
            NodeByPath[SlotMap.Path] = SlotMap;
            SlotMap.Size = SlotMapData.Length;
            AllocateData(SlotMap, SlotMapData, SlotMapData.Length);

            // lost+found (a fresh one only; a loaded volume brings its own)
            if (InternalLostFound)
                BuildDirectoryContent(LostFound, Root);
        }

        /// <summary>Allocate and fill one directory (initial block plus "." and "..").</summary>
        private void BuildDirectoryContent(Node Dir, Node ParentForDotDot)
        {
            AddEntry(Dir, ".", Dir.Inode, 2);
            AddEntry(Dir, "..", ParentForDotDot.Inode, 2);

            if (Dir == Root)
            {
                // children (lost+found and the user tree) are added by the caller/DFS
                return;
            }
        }

        /// <summary>Append a directory entry, growing the directory by one cluster if needed.</summary>
        private void AddEntry(Node Dir, string Name, ulong Inode, byte FileType)
        {
            byte[] NameBytes = Encoding.UTF8.GetBytes(Name);
            int RecLen = (DirEntryHeaderSize + NameBytes.Length + 3) & ~3;

            int BlockIndex = Dir.DirBlocks.Count - 1;
            if ((BlockIndex < 0) || ((BlockSize - Dir.DirUsed) < RecLen))
            {
                long Blk = AllocateRun(1, out long Got);
                if (Got != 1)
                    throw new PlanException("OCFS2 image has no space left for a directory", true);

                AddExtent(Dir, (uint)Dir.DirBlocks.Count, Blk, 1);

                Dir.DirBlocks.Add(new byte[BlockSize]);
                Dir.DirUsed = 0;
                Dir.DirLastEntry = -1;
                BlockIndex = Dir.DirBlocks.Count - 1;

                Dir.Size = (long)Dir.DirBlocks.Count * BlockSize;
                Dir.Clusters = (uint)Dir.DirBlocks.Count;
            }

            byte[] Block = Dir.DirBlocks[BlockIndex];
            int Offset = Dir.DirUsed;

            if (Dir.DirLastEntry >= 0)
                WriteU16(Block, Dir.DirLastEntry + 8, (ushort)(Offset - Dir.DirLastEntry));

            WriteU64(Block, Offset, Inode);
            WriteU16(Block, Offset + 8, (ushort)(BlockSize - Offset));
            Block[Offset + 10] = (byte)NameBytes.Length;
            Block[Offset + 11] = FileType;
            Array.Copy(NameBytes, 0, Block, Offset + DirEntryHeaderSize, NameBytes.Length);

            Dir.DirLastEntry = Offset;
            Dir.DirUsed = Offset + RecLen;
            Dir.Size = (long)Dir.DirBlocks.Count * BlockSize;

            if (FileType == 2)
                Dir.Links++;
        }

        private const int DirEntryHeaderSize = 12;

        private void AllocateNodeData(Node N)
        {
            switch (N.Kind)
            {
                case NodeKind.File:
                    if ((N.Content != null) && (N.Content.Length > 0))
                    {
                        N.Size = N.Content.Length;
                        AllocateData(N, N.Content, N.Content.Length);
                    }
                    else
                    {
                        N.Size = 0;
                    }
                    break;

                case NodeKind.SymLink:
                    {
                        byte[] Target = N.LinkTarget ?? Array.Empty<byte>();
                        N.Size = Target.Length;
                        if (Target.Length > FastSymlinkMax)
                            AllocateData(N, Target, Target.Length);
                        break;
                    }

                case NodeKind.Character:
                case NodeKind.Block:
                case NodeKind.Fifo:
                case NodeKind.Socket:
                    N.Size = 0;
                    break;
            }
        }

        /// <summary>Depth-first walk: entry first, then the child's own data (dirs fragment naturally).</summary>
        private void BuildChildren(Node Dir)
        {
            // a freshly created lost+found is written before the user tree
            foreach (var C in Dir.Children)
            {
                if (InternalLostFound && (C == LostFound))
                    continue;

                AddEntry(Dir, C.Name, C.Inode, (byte)(C.Kind == NodeKind.Directory ? 2 : FileTypeOf(C)));

                if (C.Kind == NodeKind.Directory)
                {
                    BuildDirectoryContent(C, Dir);
                    BuildChildren(C);
                }
                else
                {
                    AllocateNodeData(C);
                }
            }

            // Hard link names reuse the already materialized child inode.
            foreach (var L in Dir.ExtraEntries)
                AddEntry(Dir, L.Name, L.Target.Inode, (byte)FileTypeOf(L.Target));
        }

        private static int FileTypeOf(Node N)
        {
            switch (N.Kind)
            {
                case NodeKind.File: return 1;
                case NodeKind.Directory: return 2;
                case NodeKind.Character: return 3;
                case NodeKind.Block: return 4;
                case NodeKind.Fifo: return 5;
                case NodeKind.Socket: return 6;
                case NodeKind.SymLink: return 7;
                default: return 0;
            }
        }

        // --------------------------------------------------------------- materialize

        private void WriteLeadingSpace()
        {
            // Two blocks of 0x02 with the ocfs1 volume signature so that an OCFS1
            // driver fails cleanly instead of mounting random data.
            for (int I = 0; I < 2 * BlockSize; I++)
                Image[I] = 0x02;

            WriteAscii(Image, 0x08, "this is an ocfs2 volume");
            WriteAscii(Image, 0x88, "this is an ocfs2 volume");
            WriteAscii(Image, BlockSize + 0x30, "this is an ocfs2 volume");
            WriteAscii(Image, BlockSize + 0x84, "this is an ocfs2 volume");
        }

        private void WriteSuperblock()
        {
            int Off = Ocfs2SuperblockBlock * BlockSize;
            var Inode = new byte[BlockSize];

            WriteAscii(Inode, 0x00, "OCFSV2");
            WriteU32(Inode, 0x08, VolumeGeneration);
            WriteU16(Inode, 0x0C, 0xFFFF);
            WriteU16(Inode, 0x0E, 0xFFFF);
            WriteU32(Inode, 0x14, (uint)TotalClusters);
            WriteU64(Inode, 0x20, 0);
            WriteU16(Inode, 0x28, 0);
            WriteU16(Inode, 0x2A, 0);
            WriteU32(Inode, 0x2C, ValidFlag | SystemFlag | SuperBlockFlag);
            WriteU64(Inode, 0x30, 0);
            WriteU64(Inode, 0x38, (ulong)TimeSeconds);
            WriteU64(Inode, 0x40, (ulong)TimeSeconds);
            WriteU64(Inode, 0x50, Ocfs2SuperblockBlock);
            WriteU32(Inode, 0x60, VolumeGeneration);

            int S = 0xC0;
            WriteU16(Inode, S + 0x00, 0);      // s_major_rev_level
            WriteU16(Inode, S + 0x02, 90);     // s_minor_rev_level
            WriteU16(Inode, S + 0x04, 0);      // s_mnt_count
            WriteU16(Inode, S + 0x06, 20);     // s_max_mnt_count
            WriteU16(Inode, S + 0x08, 0);      // s_state
            WriteU16(Inode, S + 0x0A, 0);      // s_errors
            WriteU32(Inode, S + 0x0C, 0);      // s_checkinterval
            WriteU64(Inode, S + 0x10, (ulong)TimeSeconds);
            WriteU32(Inode, S + 0x18, 0);      // s_creator_os (Linux)
            WriteU32(Inode, S + 0x1C, CompatJbd2Sb);
            WriteU32(Inode, S + 0x20, LocalMount ? IncompatLocalMount : 0);
            WriteU32(Inode, S + 0x24, 0);
            WriteU64(Inode, S + 0x28, RootInode);
            WriteU64(Inode, S + 0x30, SystemDirInode);
            WriteU32(Inode, S + 0x38, 12);     // blocksize bits
            WriteU32(Inode, S + 0x3C, 12);     // clustersize bits
            WriteU16(Inode, S + 0x40, 1);      // max slots
            WriteU16(Inode, S + 0x42, 0);      // tunefs flag
            WriteU32(Inode, S + 0x44, 0);      // uuid hash
            WriteU64(Inode, S + 0x48, 3);      // first cluster group

            byte[] LabelBytes = Encoding.UTF8.GetBytes(Label ?? "");
            int Copy = Math.Min(LabelBytes.Length, 63);
            Array.Copy(LabelBytes, 0, Inode, S + 0x50, Copy);
            Array.Copy(VolumeUuid, 0, Inode, S + 0x90, 16);

            Array.Copy(Inode, 0, Image, Off, BlockSize);
        }

        private void WriteSystemInodes()
        {
            // 5: root directory
            WriteInode(RootInode, Root, ValidFlag | SystemFlag, 0xFFFF, 1);
            // 6: system directory
            WriteInode(SystemDirInode, SystemDir, ValidFlag | SystemFlag, 0xFFFF, 2);

            // 7: bad_blocks (empty file)
            WriteEmptySystemFile(BadBlocksInode, ValidFlag | SystemFlag, 3);

            // 8: global inode allocator (chain)
            WriteInodeAllocator(GlobalInodeAllocInode, GlobalInodeGroupStart, GlobalInodeGroupBits, 4);

            // 9: slot map
            var SlotMap = NodeByPath["(system)/slot_map"];
            WriteInode(SlotMapInode, SlotMap, ValidFlag | SystemFlag, 0xFFFF, 5);

            // 10: heartbeat
            var Heartbeat = NodeByPath["(system)/heartbeat"];
            WriteInode(HeartbeatInode, Heartbeat, ValidFlag | SystemFlag | HeartbeatFlag, 0xFFFF, 6);

            // 11: global cluster bitmap
            WriteClusterBitmapInode();

            // 12: orphan dir
            WriteInode(OrphanDirInode, OrphanDir, ValidFlag | SystemFlag, 0xFFFF, 8);

            // 13: extent allocator (empty chain)
            WriteExtentAllocator(ExtentAllocInode, 9);

            // 14: slot 0 inode allocator
            WriteInodeAllocator(InodeAllocInode, SlotInodeGroupStart, SlotInodeCount + 1, 10);

            // 15: journal
            var Journal = NodeByPath["(system)/journal:0000"];
            WriteInode(JournalInode, Journal, ValidFlag | SystemFlag | JournalFlag, 0xFFFF, 11);

            // 16: local alloc
            WriteLocalAlloc(LocalAllocInode, 12);

            // 17: truncate log
            WriteTruncateLog(TruncateLogInode, 13);
        }

        private void WriteUserInodes()
        {
            foreach (var N in Nodes)
                WriteInode(N.Inode, N, ValidFlag, 0, (int)(N.Inode - SlotInodeGroupStart));

            if (InternalLostFound)
                WriteInode(LostFound.Inode, LostFound, ValidFlag, 0, 1);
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

        private void WriteInode(ulong Blkno, Node N, uint Flags, ushort SuballocSlot, int SuballocBit)
        {
            int Off = (int)(Blkno * BlockSize);
            var Inode = new byte[BlockSize];

            ushort Mode = ModeOf(N);
            long Size = N.Size;
            uint Clusters = N.Clusters;

            if (N.Kind == NodeKind.Directory)
            {
                Size = (long)N.DirBlocks.Count * BlockSize;
                Clusters = (uint)N.DirBlocks.Count;
            }

            WriteAscii(Inode, 0x00, "INODE01");
            WriteU32(Inode, 0x08, VolumeGeneration);
            WriteU16(Inode, 0x0C, SuballocSlot);
            WriteU16(Inode, 0x0E, (ushort)SuballocBit);
            WriteU32(Inode, 0x14, Clusters);
            WriteU32(Inode, 0x18, N.Uid);
            WriteU32(Inode, 0x1C, N.Gid);
            WriteU64(Inode, 0x20, (ulong)Size);
            WriteU16(Inode, 0x28, Mode);
            WriteU16(Inode, 0x2A, (N.Kind == NodeKind.Directory)
                ? N.Links
                : (ushort)(1 + N.ExtraLinkCount));
            WriteU32(Inode, 0x2C, Flags);
            long Modified = NyaFs.Filesystem.Universal.Helper.FsHelper.HasTimestamp(N.Modified)
                ? NyaFs.Filesystem.Universal.Helper.FsHelper.ToUnixSeconds(N.Modified)
                : TimeSeconds;
            long Created = NyaFs.Filesystem.Universal.Helper.FsHelper.HasTimestamp(N.Created)
                ? NyaFs.Filesystem.Universal.Helper.FsHelper.ToUnixSeconds(N.Created)
                : Modified;
            WriteU64(Inode, 0x30, (ulong)Modified);   // i_atime
            WriteU64(Inode, 0x38, (ulong)Created);    // i_ctime
            WriteU64(Inode, 0x40, (ulong)Modified);   // i_mtime
            WriteU64(Inode, 0x50, Blkno);
            WriteU32(Inode, 0x60, VolumeGeneration);

            if ((N.Kind == NodeKind.Character) || (N.Kind == NodeKind.Block))
                WriteU32(Inode, 0xB8, N.Rdev);

            if (N.Kind == NodeKind.SymLink && (Clusters == 0) && (N.LinkTarget != null))
            {
                int Copy = Math.Min(N.LinkTarget.Length, FastSymlinkMax);
                Array.Copy(N.LinkTarget, 0, Inode, 0xC0, Copy);
            }
            else
            {
                WriteExtentList(Inode, 0xC0, N.Extents, MaxExtentRecs);
            }

            Array.Copy(Inode, 0, Image, Off, BlockSize);

            // directory data blocks
            if (N.Kind == NodeKind.Directory)
            {
                for (int I = 0; I < N.DirBlocks.Count; I++)
                {
                    long Cluster = ClusterOfLogicalBlock(N, I);
                    Array.Copy(N.DirBlocks[I], 0, Image, (int)(Cluster * ClusterSize), BlockSize);
                }
            }
        }

        private long ClusterOfLogicalBlock(Node N, int Logical)
        {
            uint Cpos = (uint)Logical;
            foreach (var E in N.Extents)
                if ((Cpos >= E.Cpos) && (Cpos < E.Cpos + E.Clusters))
                    return (long)E.Blkno + (Cpos - E.Cpos);

            throw new PlanException($"internal error: no extent for '{N.Path}' block {Logical}");
        }

        private static void WriteExtentList(byte[] Inode, int Offset, List<Extent> Extents, int MaxRecs)
        {
            WriteU16(Inode, Offset + 0x00, 0);              // l_tree_depth
            WriteU16(Inode, Offset + 0x02, (ushort)MaxRecs);
            WriteU16(Inode, Offset + 0x04, (ushort)Math.Min(Extents.Count, MaxRecs));

            for (int I = 0; (I < Extents.Count) && (I < MaxRecs); I++)
            {
                int Rec = Offset + 0x10 + I * 0x10;
                WriteU32(Inode, Rec + 0x00, Extents[I].Cpos);
                WriteU16(Inode, Rec + 0x04, (ushort)Extents[I].Clusters);
                Inode[Rec + 0x06] = 0;
                Inode[Rec + 0x07] = 0;
                WriteU64(Inode, Rec + 0x08, Extents[I].Blkno);
            }
        }

        private void WriteEmptySystemFile(ulong Blkno, uint Flags, int SuballocBit)
        {
            var N = new Node
            {
                Name = "bad_blocks",
                Path = "(system)/bad_blocks",
                Kind = NodeKind.File,
                PermMode = 0x1A4
            };

            WriteInode(Blkno, N, Flags, 0xFFFF, SuballocBit);
        }

        /// <summary>Write a chain allocator inode with one group (inode allocators).</summary>
        private void WriteInodeAllocator(ulong Blkno, long GroupBlock, int Bits, int SuballocBit)
        {
            int Off = (int)(Blkno * BlockSize);
            var Inode = new byte[BlockSize];

            int Used = (int)CountUsed(GroupBlock, Bits);
            int Free = Bits - Used;

            WriteAscii(Inode, 0x00, "INODE01");
            WriteU32(Inode, 0x08, VolumeGeneration);
            WriteU16(Inode, 0x0C, 0xFFFF);
            WriteU16(Inode, 0x0E, (ushort)SuballocBit);
            WriteU32(Inode, 0x14, (uint)Bits);
            WriteU64(Inode, 0x20, (ulong)Bits * ClusterSize);
            WriteU16(Inode, 0x28, 0x81A4);      // S_IFREG | 0644
            WriteU16(Inode, 0x2A, 1);
            WriteU32(Inode, 0x2C, ValidFlag | SystemFlag | BitmapFlag | ChainFlag);
            WriteU64(Inode, 0x30, (ulong)TimeSeconds);
            WriteU64(Inode, 0x38, (ulong)TimeSeconds);
            WriteU64(Inode, 0x40, (ulong)TimeSeconds);
            WriteU64(Inode, 0x50, Blkno);
            WriteU32(Inode, 0x60, VolumeGeneration);

            WriteU32(Inode, 0xB8, (uint)Used);
            WriteU32(Inode, 0xBC, (uint)Bits);

            int C = 0xC0;
            WriteU16(Inode, C + 0x00, (ushort)Bits);                 // cl_cpg
            WriteU16(Inode, C + 0x02, 1);                            // cl_bpc
            WriteU16(Inode, C + 0x04, (ushort)ChainRecsPerInode);    // cl_count
            WriteU16(Inode, C + 0x06, 1);                            // cl_next_free_rec
            WriteU32(Inode, C + 0x10, (uint)Free);                   // c_free
            WriteU32(Inode, C + 0x14, (uint)Bits);                   // c_total
            WriteU64(Inode, C + 0x18, (ulong)GroupBlock);

            Array.Copy(Inode, 0, Image, Off, BlockSize);
        }

        private void WriteExtentAllocator(ulong Blkno, int SuballocBit)
        {
            int Off = (int)(Blkno * BlockSize);
            var Inode = new byte[BlockSize];

            WriteAscii(Inode, 0x00, "INODE01");
            WriteU32(Inode, 0x08, VolumeGeneration);
            WriteU16(Inode, 0x0C, 0xFFFF);
            WriteU16(Inode, 0x0E, (ushort)SuballocBit);
            WriteU32(Inode, 0x14, 0);
            WriteU64(Inode, 0x20, 0);
            WriteU16(Inode, 0x28, 0x81A4);
            WriteU16(Inode, 0x2A, 1);
            WriteU32(Inode, 0x2C, ValidFlag | SystemFlag | BitmapFlag | ChainFlag);
            WriteU64(Inode, 0x30, (ulong)TimeSeconds);
            WriteU64(Inode, 0x38, (ulong)TimeSeconds);
            WriteU64(Inode, 0x40, (ulong)TimeSeconds);
            WriteU64(Inode, 0x50, Blkno);
            WriteU32(Inode, 0x60, VolumeGeneration);

            WriteU32(Inode, 0xB8, 0);
            WriteU32(Inode, 0xBC, 0);

            int C = 0xC0;
            WriteU16(Inode, C + 0x00, 1024);                        // cl_cpg
            WriteU16(Inode, C + 0x02, 1);
            WriteU16(Inode, C + 0x04, (ushort)ChainRecsPerInode);
            WriteU16(Inode, C + 0x06, 0);                           // no groups

            Array.Copy(Inode, 0, Image, Off, BlockSize);
        }

        private void WriteClusterBitmapInode()
        {
            int Off = (int)(GlobalBitmapInode * BlockSize);
            var Inode = new byte[BlockSize];

            WriteAscii(Inode, 0x00, "INODE01");
            WriteU32(Inode, 0x08, VolumeGeneration);
            WriteU16(Inode, 0x0C, 0xFFFF);
            WriteU16(Inode, 0x0E, 7);
            WriteU32(Inode, 0x14, (uint)TotalClusters);
            WriteU64(Inode, 0x20, (ulong)(TotalClusters * ClusterSize));
            WriteU16(Inode, 0x28, 0x81A4);
            WriteU16(Inode, 0x2A, 1);
            WriteU32(Inode, 0x2C, ValidFlag | SystemFlag | BitmapFlag | ChainFlag);
            WriteU64(Inode, 0x30, (ulong)TimeSeconds);
            WriteU64(Inode, 0x38, (ulong)TimeSeconds);
            WriteU64(Inode, 0x40, (ulong)TimeSeconds);
            WriteU64(Inode, 0x50, GlobalBitmapInode);
            WriteU32(Inode, 0x60, VolumeGeneration);

            WriteU32(Inode, 0xB8, UsedClusterCount);
            WriteU32(Inode, 0xBC, (uint)TotalClusters);

            int C = 0xC0;
            WriteU16(Inode, C + 0x00, (ushort)ClusterGroupMaxBits);   // cl_cpg (max group size)
            WriteU16(Inode, C + 0x02, 1);
            WriteU16(Inode, C + 0x04, (ushort)ChainRecsPerInode);
            WriteU16(Inode, C + 0x06, (ushort)ClusterGroupCount);

            for (int G = 0; G < ClusterGroupCount; G++)
            {
                long Start = (long)G * ClusterGroupBits;
                int Bits = GroupBits(G);
                int Used = (int)CountUsed(Start, Bits);

                int Rec = C + 0x10 + G * 16;
                WriteU32(Inode, Rec + 0x00, (uint)(Bits - Used));
                WriteU32(Inode, Rec + 0x04, (uint)Bits);
                WriteU64(Inode, Rec + 0x08, (ulong)GroupDescs[G]);
            }

            Array.Copy(Inode, 0, Image, Off, BlockSize);
        }

        private void WriteLocalAlloc(ulong Blkno, int SuballocBit)
        {
            int Off = (int)(Blkno * BlockSize);
            var Inode = new byte[BlockSize];

            WriteAscii(Inode, 0x00, "INODE01");
            WriteU32(Inode, 0x08, VolumeGeneration);
            WriteU16(Inode, 0x0C, 0xFFFF);
            WriteU16(Inode, 0x0E, (ushort)SuballocBit);
            WriteU32(Inode, 0x14, 0);
            WriteU64(Inode, 0x20, 0);
            WriteU16(Inode, 0x28, 0x81A4);
            WriteU16(Inode, 0x2A, 1);
            WriteU32(Inode, 0x2C, ValidFlag | SystemFlag | BitmapFlag | LocalAllocFlag);
            WriteU64(Inode, 0x30, (ulong)TimeSeconds);
            WriteU64(Inode, 0x38, (ulong)TimeSeconds);
            WriteU64(Inode, 0x40, (ulong)TimeSeconds);
            WriteU64(Inode, 0x50, Blkno);
            WriteU32(Inode, 0x60, VolumeGeneration);

            WriteU32(Inode, 0xB8, 0);
            WriteU32(Inode, 0xBC, 0);

            WriteU32(Inode, 0xC0, 0);                                // la_bm_off
            WriteU16(Inode, 0xC4, (ushort)(BlockSize - 0xD0));       // la_size

            Array.Copy(Inode, 0, Image, Off, BlockSize);
        }

        private void WriteTruncateLog(ulong Blkno, int SuballocBit)
        {
            int Off = (int)(Blkno * BlockSize);
            var Inode = new byte[BlockSize];

            WriteAscii(Inode, 0x00, "INODE01");
            WriteU32(Inode, 0x08, VolumeGeneration);
            WriteU16(Inode, 0x0C, 0xFFFF);
            WriteU16(Inode, 0x0E, (ushort)SuballocBit);
            WriteU32(Inode, 0x14, 0);
            WriteU64(Inode, 0x20, 0);
            WriteU16(Inode, 0x28, 0x81A4);
            WriteU16(Inode, 0x2A, 1);
            WriteU32(Inode, 0x2C, ValidFlag | SystemFlag | DeallocFlag);
            WriteU64(Inode, 0x30, (ulong)TimeSeconds);
            WriteU64(Inode, 0x38, (ulong)TimeSeconds);
            WriteU64(Inode, 0x40, (ulong)TimeSeconds);
            WriteU64(Inode, 0x50, Blkno);
            WriteU32(Inode, 0x60, VolumeGeneration);

            WriteU16(Inode, 0xC0, (ushort)((BlockSize - 0xC8) / 8));  // tl_count
            WriteU16(Inode, 0xC2, 0);                                 // tl_used

            Array.Copy(Inode, 0, Image, Off, BlockSize);
        }

        private void WriteGroupDescs()
        {
            for (int G = 0; G < ClusterGroupCount; G++)
            {
                long Blk = GroupDescs[G];
                long Start = (long)G * ClusterGroupBits;
                int Bits = GroupBits(G);
                int Used = (int)CountUsed(Start, Bits);

                int Off = (int)(Blk * BlockSize);
                var Gd = new byte[BlockSize];

                WriteAscii(Gd, 0x00, "GROUP01");
                WriteU16(Gd, 0x08, (ushort)(BlockSize - 0x40));      // bg_size
                WriteU16(Gd, 0x0A, (ushort)Bits);                    // bg_bits
                WriteU16(Gd, 0x0C, (ushort)(Bits - Used));           // bg_free_bits_count
                WriteU16(Gd, 0x0E, (ushort)G);                       // bg_chain
                WriteU32(Gd, 0x10, VolumeGeneration);
                WriteU16(Gd, 0x14, 0);                               // bg_contig_free_bits
                WriteU64(Gd, 0x18, 0);                               // bg_next_group
                WriteU64(Gd, 0x20, GlobalBitmapInode);               // bg_parent_dinode
                WriteU64(Gd, 0x28, (ulong)Blk);                      // bg_blkno

                for (int I = 0; I < Bits; I++)
                    if (UsedClusters[Start + I])
                        Gd[0x40 + I / 8] |= (byte)(1 << (I % 8));

                Array.Copy(Gd, 0, Image, Off, BlockSize);
            }
        }

        private int GroupBits(int Group)
        {
            if (Group < ClusterGroupCount - 1)
                return ClusterGroupBits;

            long Bits = TotalClusters - (long)Group * ClusterGroupBits;
            return (int)Bits;
        }

        private long CountUsed(long Start, int Bits)
        {
            long Res = 0;
            for (int I = 0; I < Bits; I++)
                if ((Start + I < TotalClusters) && UsedClusters[Start + I])
                    Res++;

            return Res;
        }

        private void WriteJournalSuperblock()
        {
            var Journal = NodeByPath["(system)/journal:0000"];
            long First = Journal.Extents.Count > 0 ? (long)Journal.Extents[0].Blkno : -1;
            if (First < 0)
                return;

            int Off = (int)(First * BlockSize);
            var Sb = new byte[BlockSize];

            // struct journal_superblock_s (JBD2), big endian
            WriteU32BE(Sb, 0x00, 0xC03B3998);   // h_magic
            WriteU32BE(Sb, 0x04, 4);            // h_blocktype = JBD2_SUPERBLOCK_V2
            WriteU32BE(Sb, 0x08, 0);            // h_sequence
            WriteU32BE(Sb, 0x0C, BlockSize);    // s_blocksize
            WriteU32BE(Sb, 0x10, JournalClusters); // s_maxlen
            WriteU32BE(Sb, 0x14, 1);            // s_first
            WriteU32BE(Sb, 0x18, 1);            // s_sequence
            WriteU32BE(Sb, 0x1C, 1);            // s_start
            WriteU32BE(Sb, 0x20, 0);            // s_errno
            WriteU32BE(Sb, 0x24, 0);            // s_feature_compat
            WriteU32BE(Sb, 0x28, 0);            // s_feature_incompat
            WriteU32BE(Sb, 0x2C, 0);            // s_feature_ro_compat
            Array.Copy(VolumeUuid, 0, Sb, 0x30, 16);
            WriteU32BE(Sb, 0x40, 1);            // s_nr_users
            WriteU32BE(Sb, 0x44, 0);            // s_dynsuper
            WriteU32BE(Sb, 0x48, 0);            // s_max_transaction
            WriteU32BE(Sb, 0x4C, 0);            // s_max_trans_data

            Array.Copy(Sb, 0, Image, Off, BlockSize);
        }

        // ------------------------------------------------------------- byte helpers

        private static void WriteU16(byte[] Buffer, int Offset, ushort Value)
        {
            Buffer[Offset] = (byte)Value;
            Buffer[Offset + 1] = (byte)(Value >> 8);
        }

        private static void WriteU32(byte[] Buffer, int Offset, uint Value)
        {
            Buffer[Offset] = (byte)Value;
            Buffer[Offset + 1] = (byte)(Value >> 8);
            Buffer[Offset + 2] = (byte)(Value >> 16);
            Buffer[Offset + 3] = (byte)(Value >> 24);
        }

        private static void WriteU64(byte[] Buffer, int Offset, ulong Value)
        {
            WriteU32(Buffer, Offset, (uint)Value);
            WriteU32(Buffer, Offset + 4, (uint)(Value >> 32));
        }

        private static void WriteU32BE(byte[] Buffer, int Offset, uint Value)
        {
            Buffer[Offset] = (byte)(Value >> 24);
            Buffer[Offset + 1] = (byte)(Value >> 16);
            Buffer[Offset + 2] = (byte)(Value >> 8);
            Buffer[Offset + 3] = (byte)Value;
        }

        private static void WriteAscii(byte[] Buffer, int Offset, string Value)
        {
            for (int I = 0; I < Value.Length; I++)
                Buffer[Offset + I] = (byte)Value[I];
        }
    }
}
