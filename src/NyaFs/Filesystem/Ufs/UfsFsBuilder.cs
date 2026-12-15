using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFs.Filesystem.Ufs
{
    /// <summary>
    /// Builder for fresh UFS1/UFS2 (Berkeley Fast Filesystem) volumes.
    ///
    /// Geometry follows the classic <c>newfs</c> / <c>makefs -t ffs</c> layout:
    /// 8 KiB blocks with 1 KiB fragments (8 fragments per block), a superblock at
    /// offset 8192 (UFS1) or 65536 (UFS2) plus a backup copy inside every cylinder
    /// group, 128 byte (UFS1) or 256 byte (UFS2) inodes and a block/inode bitmap per
    /// cylinder group. The cylinder group summary area lives at <c>fs_csaddr</c> and
    /// every group descriptor carries its own copy of the summary.
    ///
    /// Supported: regular files (direct plus single/double/triple indirect blocks),
    /// directories (512 byte directory blocks with <c>.</c> and <c>..</c>), fast
    /// (inline) and extent backed symlinks, character/block devices, fifos,
    /// sockets, uid/gid and file modes, names up to 255 bytes, and hard links
    /// (one inode referenced by several directory entries, <c>di_nlink</c> bumped).
    ///
    /// Not supported: soft updates/journal, extended attributes and ACLs.
    /// </summary>
    public sealed class UfsFsBuilder : IFilesystemBuilder, IFilesystemTimeBuilder, IFilesystemHardlinkBuilder
    {
        public const int BlockSize = UfsFsConstants.BlockSize;
        public const int FragmentSize = UfsFsConstants.FragmentSize;
        public const int FragsPerBlock = UfsFsConstants.FragsPerBlock;
        public const int ContigSumSize = 8;

        /// <summary>Smallest volume this builder produces for the classic geometry.</summary>
        public const long MinimumBytes = 32L << 20;

        /// <summary>Largest image handled by the byte[] based pipeline.</summary>
        public const long MaximumBytes = 2L << 30;

        private const int MaxNameLength = UfsDirect.MaxNameLength;

        private const byte FsFlagsUpdated = 0x80;

        /// <summary>SBLOCKSIZE: the fixed-size superblock/boot area in front of the first data block.</summary>
        private const int SblockArea = UfsSuperblock.SbsizeUfs2;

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

        private sealed class PointerBlock
        {
            public int Frag;
            public ulong[] Entries;
        }

        /// <summary>An extra directory entry that points at an inode created for another name.</summary>
        private sealed class ExtraLink
        {
            public string Name;
            public Node Target;
        }

        private sealed class Node
        {
            public string Name;
            public string Path;
            public NodeKind Kind;
            public ushort Perm;
            public uint Uid;
            public uint Gid;
            public byte[] Content;
            public byte[] Target;
            public uint Major;
            public uint Minor;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();

            /// <summary>Additional names (hard links) in this directory pointing at existing inodes.</summary>
            public readonly List<ExtraLink> ExtraLinks = new List<ExtraLink>();

            public long Ino;
            public long Size;
            public byte[] Payload;
            public bool FastSymlink;
            public uint[] BlockMap;
            public readonly ulong[] Db = new ulong[UfsDinode.DirectCount];
            public readonly ulong[] Ib = new ulong[UfsDinode.IndirectCount];
            public readonly List<PointerBlock> Pointers = new List<PointerBlock>();
            public long BlocksSectors;
            public ushort Nlink = 1;
            public int ExtraLinkCount;
            public DateTime Created;
            public DateTime Modified;
        }

        private sealed class CgState
        {
            public int NDblk;
            public byte[] Free;             // 1 = free fragment
            public byte[] InodeUsed;        // 1 = allocated inode
            public int Rotor;
            public int LastFrag;
            public int LastInode;
            public int NDir;
            public int Nbfree;
            public int Nifree;
            public int Nffree;
            public readonly int[] FrSum = new int[FragsPerBlock];
            public readonly int[] ClusterSum = new int[ContigSumSize + 1];
            public byte[] ClusterFree;
        }

        private readonly long RequestedBytes;
        private readonly string Label;
        private readonly Random Rng = new Random();

        /// <summary>On-disk format version: 1 (UFS1) or 2 (UFS2).</summary>
        public readonly int Version;

        /// <summary>On-disk inode size (128 for UFS1, 256 for UFS2).</summary>
        public readonly int InodeSize;

        /// <summary>Inodes that fit into one block.</summary>
        public readonly int InodesPerBlock;

        private readonly int NIndir;
        private readonly int PointerWidth;
        private readonly int SymlinkInlineMax;
        private readonly int SymlinkOffset;

        // Superblock / cylinder group placement.
        private readonly int SbOffset;
        private readonly int SbFieldSize;
        private readonly int Sblkno;
        private readonly int Cblkno;
        private readonly int Iblkno;

        private readonly List<Node> Nodes = new List<Node>();
        private readonly Dictionary<string, Node> NodeByPath = new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly List<CgState> Cgs = new List<CgState>();
        private Node Root;

        private byte[] Image;

        // geometry
        private long TotalFrags;
        private int Ncg;
        private int Fpg;
        private int Ipg;
        private int InodeFrags;
        private int Dblkno;
        private int CsAddr;
        private int CsFrags;
        private int CsSize;
        private int CgSize;
        private int AllocCg;
        private long TimeSeconds;

        public UfsFsBuilder(long RequestedBytes, string Label = null, int Version = 1)
        {
            if ((Version != 1) && (Version != 2))
                throw new ArgumentOutOfRangeException(nameof(Version), "UFS version must be 1 or 2");

            this.RequestedBytes = RequestedBytes;
            this.Label = string.IsNullOrEmpty(Label) ? UfsFsConstants.DefaultLabel : Label;
            this.Version = Version;

            InodeSize = (Version == 2) ? Ufs2Dinode.Size : UfsDinode.Size;
            InodesPerBlock = BlockSize / InodeSize;
            PointerWidth = (Version == 2) ? 8 : 4;
            NIndir = BlockSize / PointerWidth;
            SymlinkInlineMax = (Version == 2) ? Ufs2Dinode.SymlinkBlockBytes : UfsDinode.SymlinkBlockBytes;
            SymlinkOffset = (Version == 2) ? Ufs2Dinode.Db : UfsDinode.Db;

            SbOffset = (Version == 2) ? UfsSuperblock.OffsetUfs2 : UfsSuperblock.Offset;
            // fs_sbsize = fragroundup(sizeof(struct fs)) capped at SBLOCKSIZE.
            SbFieldSize = RoundUp(UfsSuperblock.Size, FragmentSize);

            // fs_sblkno: first fragment after the boot area + superblock, block aligned.
            // Both newfs and makefs use SBLOCKSIZE (8192), not fs_sbsize, here.
            int SuperFrags = (SbOffset + SblockArea + FragmentSize - 1) / FragmentSize;
            Sblkno = RoundUp(SuperFrags, FragsPerBlock);
            Cblkno = Sblkno + RoundUp((SblockArea + FragmentSize - 1) / FragmentSize, FragsPerBlock);
            Iblkno = Cblkno + FragsPerBlock;
        }

        // ------------------------------------------------------------------ model

        private static string GetName(string Path)
        {
            int Pos = Path.LastIndexOf('/');
            return (Pos >= 0) ? Path.Substring(Pos + 1) : Path;
        }

        private static string GetParentPath(string Path)
        {
            int Pos = Path.LastIndexOf('/');
            if (Pos <= 0)
                return "/";
            return Path.Substring(0, Pos);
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

        private Node FindTimeNode(string Path)
        {
            string Normalized = (string.IsNullOrEmpty(Path) || (Path == "/"))
                ? "/"
                : Path.Replace('\\', '/').TrimEnd('/');

            if (NodeByPath.TryGetValue(Normalized, out Node Res))
                return Res;

            if ((Normalized.Length > 1) && (Normalized[0] != '/') &&
                NodeByPath.TryGetValue("/" + Normalized, out Node SlashRes))
                return SlashRes;

            return null;
        }

        public void SetItemTimes(string Path, DateTime Created, DateTime Modified)
        {
            var N = FindTimeNode(Path);
            if (N != null)
            {
                N.Created = Created;
                N.Modified = Modified;
            }
        }

        private Node EnsureRoot()
        {
            if (Root == null)
            {
                Root = new Node
                {
                    Name = "",
                    Path = "/",
                    Kind = NodeKind.Directory,
                    Perm = 0x1ED
                };
                NodeByPath["/"] = Root;
                Nodes.Add(Root);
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
                Root.Perm = Mode;
                Root.Uid = User;
                Root.Gid = Group;
                return Root;
            }

            if (NodeByPath.TryGetValue(Normalized, out Node Existing))
                return Existing;

            Node Parent = EnsureNode(GetParentPath(Normalized), NodeKind.Directory, null, null, 0, 0, 0, 0, 0x1ED);

            var N = new Node
            {
                Name = GetName(Normalized),
                Path = Normalized,
                Kind = Kind,
                Perm = Mode,
                Uid = User,
                Gid = Group,
                Content = Content,
                Target = Target,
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
        /// Add another directory entry for an inode that was already written (hard link).
        ///
        /// No new inode, data blocks or extended attributes are created: the entry points at
        /// the inode of <paramref name="TargetPath"/> and its <c>di_nlink</c> is increased, so
        /// both names share content, xattrs and timestamps.
        /// </summary>
        public void HardLink(string Path, string TargetPath, uint User, uint Group, uint Mode)
        {
            var Target = FindNode(TargetPath);
            if (Target == null)
                throw new ArgumentException($"UFS: hard link target '{TargetPath}' does not exist");

            if (Target.Kind == NodeKind.Directory)
                throw new ArgumentException($"UFS: directory '{TargetPath}' cannot be hard linked");

            string NewPath = (string.IsNullOrEmpty(Path) || (Path == "/"))
                ? "/"
                : Path.Replace('\\', '/').TrimEnd('/');

            var Existing = FindNode(NewPath);
            if (Existing != null)
            {
                // Re-running a write on the same builder instance must not add the entry twice.
                if (ReferenceEquals(Existing, Target))
                    return;

                throw new ArgumentException($"UFS: hard link name '{Path}' already exists");
            }

            string ParentPath = GetParentPath(NewPath);
            var Parent = FindNode(ParentPath);
            if ((Parent == null) || (Parent.Kind != NodeKind.Directory))
                throw new InvalidOperationException($"UFS: no parent directory for hard link '{Path}'");

            string Name = GetName(NewPath);
            if ((Name.Length == 0) || (Name == ".") || (Name == ".."))
                throw new ArgumentException($"UFS: invalid hard link name '{Path}'");
            if (Encoding.UTF8.GetByteCount(Name) > MaxNameLength)
                throw new ArgumentException($"UFS: hard link name '{Name}' is longer than {MaxNameLength} bytes");
            if (Parent.Children.Exists(C => C.Name == Name) ||
                Parent.ExtraLinks.Exists(L => L.Name == Name))
                throw new ArgumentException($"UFS: hard link name '{Path}' already exists");

            Parent.ExtraLinks.Add(new ExtraLink { Name = Name, Target = Target });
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

            // At most one fragment per directory entry plus a generous per-group
            // metadata area; the builder still grows the image when it does not fit.
            long Size = Content + Entries * 128 + (4L << 20);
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
                Log.Error(0, "UFS writer has no filesystem tree");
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
            Cgs.Clear();
            Root = null;

            Collect(Fs.Fs.Root);

            if (Encoding.UTF8.GetByteCount(Label) > UfsFsConstants.MaxVolumeName)
                throw new PlanException(
                    $"UFS volume name is longer than {UfsFsConstants.MaxVolumeName} bytes");

            if ((Fs.Fs.Root.Xattrs != null) && (Fs.Fs.Root.Xattrs.Count > 0))
                throw new PlanException(
                    "UFS writer does not support extended attributes " +
                    $"('{Fs.Fs.Root.Xattrs.Keys.First()}' on '/')");

            foreach (var N in Nodes)
            {
                if ((N.Name != null) && (N.Name.Length > 0))
                {
                    if (N.Name.IndexOf('/') >= 0)
                        throw new PlanException($"UFS name contains '/': {N.Name}");
                    if (Encoding.UTF8.GetByteCount(N.Name) > MaxNameLength)
                        throw new PlanException($"name '{N.Name}' is longer than {MaxNameLength} bytes");
                }
                else if (N.Path != "/")
                {
                    throw new PlanException(
                        $"UFS entry with an empty name in '{(N.Parent != null ? N.Parent.Path : "/")}'");
                }

                if (N.Kind == NodeKind.SymLink)
                {
                    if (N.Target == null)
                        throw new PlanException($"symlink '{N.Path}' has no target");
                    if (N.Target.LongLength > MaximumBytes / 2)
                        throw new PlanException($"symlink '{N.Path}' target is larger than 1 GiB");
                }

                if (N.Kind == NodeKind.File)
                {
                    if ((N.Content?.LongLength ?? 0) > MaximumBytes / 2)
                        throw new PlanException($"file '{N.Path}' is larger than 1 GiB");
                }

                if ((N.Kind == NodeKind.Character) || (N.Kind == NodeKind.Block))
                {
                    if ((N.Minor > 0xFFu) || (N.Major > 0xFFFFFFu))
                        throw new PlanException(
                            $"device '{N.Path}' has a major/minor number that does not fit UFS " +
                            "(minor must be <= 255)");
                }
            }

            foreach (var Dir in AllDirectories())
            {
                var Names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var C in Dir.Children)
                    if (!Names.Add(C.Name))
                        throw new PlanException($"UFS duplicate name '{C.Name}' in one directory");
                foreach (var L in Dir.ExtraLinks)
                    if (!Names.Add(L.Name))
                        throw new PlanException($"UFS duplicate name '{L.Name}' in one directory");
            }
        }

        private void Collect(Universal.Items.Dir Dir)
        {
            EnsureNode(Dir.Filename, NodeKind.Directory, null, null, 0, 0,
                Dir.User, Dir.Group, (ushort)(Dir.Mode & 0xFFF));

            var Seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var I in Dir.Items)
            {
                if (string.IsNullOrEmpty(I.ShortFilename))
                    throw new PlanException(
                        $"UFS entry with an empty name in '{(string.IsNullOrEmpty(Dir.Filename) ? "/" : Dir.Filename)}'");

                if (!Seen.Add(I.ShortFilename))
                    throw new PlanException($"UFS duplicate name '{I.ShortFilename}' in one directory");

                if ((I.Xattrs != null) && (I.Xattrs.Count > 0))
                    throw new PlanException(
                        "UFS writer does not support extended attributes " +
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
                        throw new PlanException($"UFS has no entry for '{I.Filename}' ({I.ItemType})");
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
                    throw new InvalidOperationException($"UFS images are limited to {MaximumBytes} bytes");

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
            for (int Attempt = 0; Attempt < 12; Attempt++)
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

            throw new InvalidOperationException("UFS image is too small for the requested files");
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
                    Content += N.Target?.LongLength ?? 0;

                Entries += 64 + Encoding.UTF8.GetByteCount(N.Name ?? "");
            }

            long Size = Content + Entries * 128 + (4L << 20);
            if (Size < MinimumBytes)
                Size = MinimumBytes;

            return (Size + BlockSize - 1) & ~(long)(BlockSize - 1);
        }

        private void Plan(long Size)
        {
            EnsureRoot();

            if (Size > int.MaxValue)
                throw new PlanException($"UFS image of {Size} bytes does not fit a managed byte array");

            TimeSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            ComputeGeometry(Size);

            Image = new byte[Size];

            AssignInodes();
            BuildPayloads();
            InitCylinderGroups();
            AllocateAll();
            ComputeSums();

            WritePayloads();
            WriteInodes();
            WriteCylinderGroups();
            WriteSuperblocks();
            WriteSummaryArea();
        }

        // -------------------------------------------------------------- geometry

        private static int HowMany(int Value, int Bits) => (Value + Bits - 1) / Bits;

        private static int RoundUp(int Value, int To) => ((Value + To - 1) / To) * To;

        private int RoundUpInodes(int Value) =>
            Math.Max(InodesPerBlock, RoundUp(Value, InodesPerBlock));

        private void MapOffsets(int FpgValue, int IpgValue,
            out int IusedOff, out int FreeOff, out int ClusterSumField, out int ClusterOff, out int NextFreeOff)
        {
            int FreeBytes = HowMany(FpgValue, 8);

            IusedOff = (Version == 2) ? UfsCylinderGroup.IusedBaseUfs2 : UfsCylinderGroup.IusedBase;
            FreeOff = IusedOff + HowMany(IpgValue, 8);

            if (Version == 2)
            {
                // FreeBSD initcg(): cg_clustersumoff is four bytes before the end of
                // the free bitmap (its slot 0 is never stored), cg_clusteroff follows
                // contigsumsize + 1 slots.
                ClusterSumField = FreeOff + FreeBytes - 4;
                ClusterOff = ClusterSumField + (ContigSumSize + 1) * 4;
            }
            else
            {
                ClusterSumField = FreeOff + FreeBytes;
                ClusterOff = ClusterSumField + (ContigSumSize + 1) * 4;
            }

            NextFreeOff = ClusterOff + HowMany(FpgValue / FragsPerBlock, 8);
        }

        private int MaxFragmentsPerGroup(int IpgValue)
        {
            int Lo = 0;
            int Hi = 1 << 20;
            while (Lo < Hi)
            {
                int Mid = (Lo + Hi + 1) / 2;
                MapOffsets(Mid, IpgValue, out _, out _, out _, out _, out int Next);
                if (Next <= BlockSize)
                    Lo = Mid;
                else
                    Hi = Mid - 1;
            }

            // The cylinder group descriptor lives in one block (cblkno..iblkno).
            return (Lo / FragsPerBlock) * FragsPerBlock;
        }

        private void ComputeGeometry(long Size)
        {
            long Total = Size / FragmentSize;
            if ((Total % FragsPerBlock) != 0)
                throw new PlanException("UFS volume size must be a multiple of the block size");

            int Need = Nodes.Count + 2;         // inodes 0 and 1 are reserved
            int ipg = InodesPerBlock;
            int ncg = 0;
            int fpg = 0;

            for (int Iter = 0; Iter < 64; Iter++)
            {
                int MaxFpg = MaxFragmentsPerGroup(ipg);
                if (MaxFpg < Iblkno + FragsPerBlock * 2)
                    throw new PlanException("UFS cylinder group geometry does not fit in one block");

                int Groups = (int)((Total + MaxFpg - 1) / MaxFpg);
                if (Groups < 1)
                    Groups = 1;

                int GroupFrags = (Groups == 1)
                    ? (int)Total
                    : Math.Min(MaxFpg, RoundUp((int)((Total + Groups - 1) / Groups), FragsPerBlock));

                int Count = (int)((Total + GroupFrags - 1) / GroupFrags);
                int Want = RoundUpInodes((Need + Count - 1) / Count);

                if (Want > ipg)
                {
                    ipg = Want;
                    continue;
                }

                ncg = Count;
                fpg = GroupFrags;
                break;
            }

            if ((fpg <= 0) || (ncg <= 0))
                throw new PlanException("UFS geometry did not converge", true);

            if ((long)ncg * ipg < Need)
                throw new PlanException("UFS volume is too small for the requested files", true);

            TotalFrags = Total;
            Ncg = ncg;
            Fpg = fpg;
            Ipg = ipg;
            InodeFrags = ipg * InodeSize / FragmentSize;
            Dblkno = Iblkno + InodeFrags;
            CsSize = RoundUp(ncg * 16, FragmentSize);
            CsFrags = CsSize / FragmentSize;
            CsAddr = Dblkno;

            MapOffsets(Fpg, Ipg, out _, out _, out _, out _, out int NextFree);
            CgSize = RoundUp(NextFree, (Version == 2) ? FragmentSize : 512);
            if (CgSize > BlockSize)
                CgSize = BlockSize;

            for (int G = 0; G < Ncg; G++)
            {
                int NDblk = (int)Math.Min(Fpg, TotalFrags - (long)G * Fpg);
                int First = (G == 0) ? (Dblkno + CsFrags) : (Sblkno + 1);
                if (NDblk < First + FragsPerBlock)
                    throw new PlanException("UFS volume is too small for the requested files", true);
            }
        }

        // --------------------------------------------------------------- payloads

        private static int TypeBits(NodeKind Kind)
        {
            switch (Kind)
            {
                case NodeKind.Directory: return 0x4000;
                case NodeKind.File: return 0x8000;
                case NodeKind.SymLink: return 0xA000;
                case NodeKind.Character: return 0x2000;
                case NodeKind.Block: return 0x6000;
                case NodeKind.Fifo: return 0x1000;
                case NodeKind.Socket: return 0xC000;
                default: return 0;
            }
        }

        private static int DType(NodeKind Kind)
        {
            switch (Kind)
            {
                case NodeKind.Directory: return UfsDirect.DtDir;
                case NodeKind.File: return UfsDirect.DtReg;
                case NodeKind.SymLink: return UfsDirect.DtLnk;
                case NodeKind.Character: return UfsDirect.DtChr;
                case NodeKind.Block: return UfsDirect.DtBlk;
                case NodeKind.Fifo: return UfsDirect.DtFifo;
                case NodeKind.Socket: return UfsDirect.DtSock;
                default: return UfsDirect.DtUnknown;
            }
        }

        private void AssignInodes()
        {
            for (int I = 0; I < Nodes.Count; I++)
                Nodes[I].Ino = UfsConstants.RootIno + I;
        }

        private void BuildPayloads()
        {
            foreach (var N in Nodes)
            {
                switch (N.Kind)
                {
                    case NodeKind.Directory:
                        N.Nlink = (ushort)(2 + N.Children.Count(C => C.Kind == NodeKind.Directory));
                        N.Payload = BuildDirectoryPayload(N);
                        N.Size = N.Payload.LongLength;
                        break;

                    case NodeKind.File:
                        N.Nlink = (ushort)(1 + N.ExtraLinkCount);
                        N.Payload = N.Content ?? Array.Empty<byte>();
                        N.Size = N.Payload.LongLength;
                        break;

                    case NodeKind.SymLink:
                        {
                            N.Nlink = (ushort)(1 + N.ExtraLinkCount);
                            byte[] Target = N.Target ?? Array.Empty<byte>();
                            if (Target.LongLength < SymlinkInlineMax)
                            {
                                N.FastSymlink = true;
                                N.Payload = Array.Empty<byte>();
                                N.Size = Target.LongLength;
                            }
                            else
                            {
                                N.Payload = Target;
                                N.Size = Target.LongLength;
                            }
                        }
                        break;

                    default:
                        N.Nlink = (ushort)(1 + N.ExtraLinkCount);
                        N.Payload = Array.Empty<byte>();
                        N.Size = 0;
                        break;
                }
            }
        }

        /// <summary>
        /// Encode a BSD directory: entries never cross a 512 byte directory block and
        /// the last entry of every block absorbs the trailing padding.
        /// </summary>
        private byte[] BuildDirectoryPayload(Node Dir)
        {
            var Entries = new List<(string Name, long Ino, NodeKind Kind)>();
            foreach (var C in Dir.Children)
                Entries.Add((C.Name, C.Ino, C.Kind));
            foreach (var L in Dir.ExtraLinks)
                Entries.Add((L.Name, L.Target.Ino, L.Target.Kind));
            Entries.Sort((A, B) => string.CompareOrdinal(A.Name, B.Name));

            var Buf = new List<byte>(1024);
            int ChunkStart = 0;
            int Last = -1;

            AddDirEntry(Buf, ref ChunkStart, ref Last, Dir.Ino, ".", UfsDirect.DtDir);
            AddDirEntry(Buf, ref ChunkStart, ref Last,
                (Dir.Parent != null) ? Dir.Parent.Ino : Dir.Ino, "..", UfsDirect.DtDir);

            foreach (var C in Entries)
                AddDirEntry(Buf, ref ChunkStart, ref Last, C.Ino, C.Name, DType(C.Kind));

            CloseDirChunk(Buf, ref ChunkStart, ref Last);

            return Buf.ToArray();
        }

        private static void AddDirEntry(List<byte> Buf, ref int ChunkStart, ref int Last,
            long Ino, string Name, int Type)
        {
            byte[] Raw = Encoding.UTF8.GetBytes(Name ?? "");
            if (Raw.Length == 0)
                throw new PlanException("UFS directory entry with an empty name");
            if (Raw.Length > MaxNameLength)
                throw new PlanException($"name '{Name}' is longer than {MaxNameLength} bytes");

            int Need = (UfsDirect.HeaderSize + Raw.Length + 1 + 3) & ~3;
            if ((Buf.Count - ChunkStart) + Need > UfsDirect.BlockSize)
                CloseDirChunk(Buf, ref ChunkStart, ref Last);

            Last = Buf.Count;
            AddU32(Buf, (uint)Ino);
            AddU16(Buf, (ushort)Need);
            Buf.Add((byte)Type);
            Buf.Add((byte)Raw.Length);
            Buf.AddRange(Raw);
            while ((Buf.Count - Last) < Need)
                Buf.Add(0);
        }

        private static void CloseDirChunk(List<byte> Buf, ref int ChunkStart, ref int Last)
        {
            int ChunkEnd = ChunkStart + UfsDirect.BlockSize;
            if (Last >= 0)
            {
                int Fixed = ChunkEnd - Last;
                if (Fixed >= UfsDirect.HeaderSize)
                {
                    Buf[Last + 4] = (byte)Fixed;
                    Buf[Last + 5] = (byte)(Fixed >> 8);
                }
            }

            while (Buf.Count < ChunkEnd)
                Buf.Add(0);

            ChunkStart = Buf.Count;
            Last = -1;
        }

        private static void AddU16(List<byte> Buf, ushort Value)
        {
            Buf.Add((byte)Value);
            Buf.Add((byte)(Value >> 8));
        }

        private static void AddU32(List<byte> Buf, uint Value)
        {
            Buf.Add((byte)Value);
            Buf.Add((byte)(Value >> 8));
            Buf.Add((byte)(Value >> 16));
            Buf.Add((byte)(Value >> 24));
        }

        // ------------------------------------------------------------- allocation

        private void InitCylinderGroups()
        {
            Cgs.Clear();
            AllocCg = 0;

            for (int G = 0; G < Ncg; G++)
            {
                int NDblk = (int)Math.Min(Fpg, TotalFrags - (long)G * Fpg);
                var Cg = new CgState
                {
                    NDblk = NDblk,
                    Free = new byte[HowMany(Fpg, 8)],
                    InodeUsed = new byte[HowMany(Ipg, 8)],
                    ClusterFree = new byte[HowMany(Fpg / FragsPerBlock, 8)]
                };

                for (int I = 0; I < NDblk; I++)
                    SetFree(Cg, I, true);

                int From = (G == 0) ? 0 : Sblkno;
                int To = (G == 0) ? (Dblkno + CsFrags) : Dblkno;
                for (int I = From; I < To; I++)
                    SetFree(Cg, I, false);

                Cgs.Add(Cg);
            }

            // inodes 0 and 1 are reserved in the first group
            Cgs[0].InodeUsed[0] = 0x03;
            Cgs[0].LastInode = 1;
        }

        private static void SetFree(CgState Cg, int Frag, bool Free)
        {
            int Index = Frag >> 3;
            int Bit = 1 << (Frag & 7);
            if (Index >= Cg.Free.Length)
                return;

            if (Free)
                Cg.Free[Index] |= (byte)Bit;
            else
                Cg.Free[Index] &= (byte)~Bit;
        }

        private static bool IsFree(CgState Cg, int Frag)
        {
            int Index = Frag >> 3;
            if (Index >= Cg.Free.Length)
                return false;
            return (Cg.Free[Index] & (1 << (Frag & 7))) != 0;
        }

        private static int FindRun(CgState Cg, int From, int Count)
        {
            int Limit = Cg.NDblk - Count;
            int Pos = Math.Max(From, 0);

            while (Pos <= Limit)
            {
                if (!IsFree(Cg, Pos))
                {
                    Pos++;
                    continue;
                }

                int K = 1;
                while ((K < Count) && IsFree(Cg, Pos + K))
                    K++;

                if (K == Count)
                    return Pos;

                Pos += K;
            }

            return -1;
        }

        private int AllocFrags(int Count)
        {
            while (AllocCg < Ncg)
            {
                var Cg = Cgs[AllocCg];
                int Pos = FindRun(Cg, Cg.Rotor, Count);
                if (Pos < 0)
                {
                    AllocCg++;
                    continue;
                }

                for (int I = 0; I < Count; I++)
                    SetFree(Cg, Pos + I, false);

                Cg.Rotor = Pos + Count;
                Cg.LastFrag = Pos + Count - 1;
                return AllocCg * Fpg + Pos;
            }

            throw new PlanException("UFS volume is too small for the requested files", true);
        }

        private void AllocateAll()
        {
            foreach (var N in Nodes)
            {
                MarkInode(N);
                AllocateNode(N);
            }
        }

        private void MarkInode(Node N)
        {
            int G = (int)(N.Ino / Ipg);
            int Local = (int)(N.Ino % Ipg);
            if (G >= Ncg)
                throw new PlanException("UFS inode table is too small for the requested files", true);

            Cgs[G].InodeUsed[Local >> 3] |= (byte)(1 << (Local & 7));
            Cgs[G].LastInode = Local;
        }

        private void AllocateNode(Node N)
        {
            if ((N.Size <= 0) || N.FastSymlink)
                return;

            long Blocks = (N.Size + BlockSize - 1) / BlockSize;
            var Data = new uint[Blocks];
            long Frags = 0;
            long MetaFrags = 0;

            for (long I = 0; I < Blocks; I++)
            {
                long Remain = N.Size - I * BlockSize;

                int Count;
                if (Version == 2)
                {
                    // FFS only allocates fragments for the tail of a *direct* block;
                    // every indirect-referenced data block occupies a full block.
                    Count = ((I >= UfsDinode.DirectCount) || (Remain >= BlockSize))
                        ? FragsPerBlock
                        : (int)((Remain + FragmentSize - 1) / FragmentSize);
                }
                else
                {
                    Count = (Remain >= BlockSize)
                        ? FragsPerBlock
                        : (int)((Remain + FragmentSize - 1) / FragmentSize);
                }
                if (Count < 1)
                    Count = 1;

                int Addr = AllocFrags(Count);
                Data[I] = (uint)Addr;
                Frags += Count;
                if (I < UfsDinode.DirectCount)
                    N.Db[I] = (ulong)Addr;
            }

            long Index = UfsDinode.DirectCount;
            long Left = Blocks - Index;

            N.BlockMap = Data;

            if (Left > 0)
            {
                long Count = Math.Min(NIndir, Left);
                N.Ib[0] = (ulong)BuildIndirect(N, 1, Index, Count, ref Frags, ref MetaFrags);
                Index += Count;
                Left -= Count;
            }

            if (Left > 0)
            {
                long Count = Math.Min((long)NIndir * NIndir, Left);
                N.Ib[1] = (ulong)BuildIndirect(N, 2, Index, Count, ref Frags, ref MetaFrags);
                Index += Count;
                Left -= Count;
            }

            if (Left > 0)
            {
                long Count = Math.Min((long)NIndir * NIndir * NIndir, Left);
                N.Ib[2] = (ulong)BuildIndirect(N, 3, Index, Count, ref Frags, ref MetaFrags);
                Index += Count;
                Left -= Count;
            }

            if (Left > 0)
                throw new PlanException($"file '{N.Path}' is too large for a UFS inode");

            N.BlockMap = Data;

            // UFS2/FFS counts indirect metadata blocks in di_blocks; UFS1 output keeps
            // the historical (data only) value this builder has always produced.
            N.BlocksSectors = (Version == 2)
                ? (Frags + MetaFrags) * (FragmentSize / 512)
                : Frags * (FragmentSize / 512);
        }

        private int BuildIndirect(Node N, int Level, long FirstBlock, long Count,
            ref long Frags, ref long MetaFrags)
        {
            int Frag = AllocFrags(FragsPerBlock);
            Frags += FragsPerBlock;
            MetaFrags += FragsPerBlock;

            var Entries = new ulong[NIndir];
            long PerChild = 1;
            for (int I = 1; I < Level; I++)
                PerChild *= NIndir;

            if (Level == 1)
            {
                for (long I = 0; I < Count; I++)
                    Entries[I] = N.BlockMap[FirstBlock + I];
            }
            else
            {
                int Child = 0;
                long Left = Count;
                while (Left > 0)
                {
                    long Take = Math.Min(PerChild, Left);
                    Entries[Child] = (ulong)BuildIndirect(N, Level - 1,
                        FirstBlock + (long)Child * PerChild, Take, ref Frags, ref MetaFrags);
                    Child++;
                    Left -= Take;
                }
            }

            N.Pointers.Add(new PointerBlock { Frag = Frag, Entries = Entries });
            return Frag;
        }

        private void ComputeSums()
        {
            foreach (var Cg in Cgs)
            {
                Cg.NDir = 0;
                Cg.Nbfree = 0;
                Cg.Nifree = 0;
                Cg.Nffree = 0;
                Array.Clear(Cg.FrSum, 0, Cg.FrSum.Length);
                Array.Clear(Cg.ClusterSum, 0, Cg.ClusterSum.Length);

                int Blocks = Cg.NDblk / FragsPerBlock;
                for (int B = 0; B < Blocks; B++)
                {
                    int Free = 0;
                    for (int F = 0; F < FragsPerBlock; F++)
                        if (IsFree(Cg, B * FragsPerBlock + F))
                            Free++;

                    if (Free == FragsPerBlock)
                        Cg.Nbfree++;
                    else if (Free > 0)
                    {
                        Cg.Nffree += Free;
                        Cg.FrSum[Free]++;
                    }
                }

                for (int I = 0; I < Ipg; I++)
                {
                    bool Used = (Cg.InodeUsed[I >> 3] & (1 << (I & 7))) != 0;
                    if (!Used)
                        Cg.Nifree++;
                }

                Array.Clear(Cg.ClusterFree, 0, Cg.ClusterFree.Length);
                for (int C = 0; C < Blocks; C++)
                {
                    bool All = true;
                    for (int F = 0; F < FragsPerBlock; F++)
                        if (!IsFree(Cg, C * FragsPerBlock + F))
                        {
                            All = false;
                            break;
                        }

                    if (All)
                        Cg.ClusterFree[C >> 3] |= (byte)(1 << (C & 7));
                }

                int Run = 0;
                for (int C = 0; C < Blocks; C++)
                {
                    bool FreeCluster = (Cg.ClusterFree[C >> 3] & (1 << (C & 7))) != 0;
                    if (FreeCluster)
                        Run++;
                    else if (Run > 0)
                    {
                        Cg.ClusterSum[Math.Min(Run, ContigSumSize)]++;
                        Run = 0;
                    }
                }

                if (Run > 0)
                    Cg.ClusterSum[Math.Min(Run, ContigSumSize)]++;
            }

            foreach (var N in Nodes)
                if (N.Kind == NodeKind.Directory)
                    Cgs[(int)(N.Ino / Ipg)].NDir++;
        }

        // ----------------------------------------------------------------- writing

        private void WritePayloads()
        {
            foreach (var N in Nodes)
            {
                if (N.BlockMap != null)
                {
                    for (long I = 0; I < N.BlockMap.LongLength; I++)
                    {
                        long Off = I * BlockSize;
                        int Len = (int)Math.Min(BlockSize, N.Size - Off);
                        if (Len <= 0)
                            break;

                        long Dst = (long)N.BlockMap[I] * FragmentSize;
                        if ((N.Payload.LongLength - Off) < Len)
                            throw new PlanException(
                                $"internal: '{N.Path}' size {N.Size} payload {N.Payload.LongLength} block {I}");
                        Array.Copy(N.Payload, (int)Off, Image, (int)Dst, Len);
                    }
                }

                foreach (var P in N.Pointers)
                {
                    long Off = (long)P.Frag * FragmentSize;
                    for (int I = 0; I < NIndir; I++)
                    {
                        if (PointerWidth == 8)
                            WriteU64(Image, Off + I * 8, P.Entries[I]);
                        else
                            WriteU32(Image, Off + I * 4, (uint)P.Entries[I]);
                    }
                }
            }
        }

        /// <summary>
        /// Per-inode timestamp: the value supplied through <see cref="SetItemTimes"/> when present,
        /// otherwise the volume build time (the historical behaviour).
        /// </summary>
        private long NodeTime(Node N, bool Created)
        {
            if (Created)
            {
                if (NyaFs.Filesystem.Universal.Helper.FsHelper.HasTimestamp(N.Created))
                    return NyaFs.Filesystem.Universal.Helper.FsHelper.ToUnixSeconds(N.Created);
                if (NyaFs.Filesystem.Universal.Helper.FsHelper.HasTimestamp(N.Modified))
                    return NyaFs.Filesystem.Universal.Helper.FsHelper.ToUnixSeconds(N.Modified);
                return TimeSeconds;
            }

            return NyaFs.Filesystem.Universal.Helper.FsHelper.HasTimestamp(N.Modified)
                ? NyaFs.Filesystem.Universal.Helper.FsHelper.ToUnixSeconds(N.Modified)
                : TimeSeconds;
        }

        private void WriteInodes()
        {
            foreach (var N in Nodes)
            {
                long Off = InodeOffset(N.Ino);
                if ((Off < 0) || (Off + InodeSize > Image.LongLength))
                    throw new PlanException("UFS inode does not fit the volume");

                if (Version == 2)
                    WriteInodeUfs2(N, Off);
                else
                    WriteInodeUfs1(N, Off);
            }
        }

        private void WriteInodeUfs1(Node N, long Off)
        {            WriteU16(Image, Off + UfsDinode.Mode, (ushort)(TypeBits(N.Kind) | (N.Perm & 0xFFF)));
            WriteU16(Image, Off + UfsDinode.Nlink, N.Nlink);
            WriteU32(Image, Off + UfsDinode.OldId, N.Uid);
            WriteU64(Image, Off + UfsDinode.SizeField, (ulong)N.Size);

            WriteU32(Image, Off + UfsDinode.Atime, (uint)NodeTime(N, false));
            WriteU32(Image, Off + UfsDinode.Mtime, (uint)NodeTime(N, false));
            WriteU32(Image, Off + UfsDinode.Ctime, (uint)NodeTime(N, true));

            if (N.FastSymlink)
            {
                byte[] Target = N.Target ?? Array.Empty<byte>();
                Array.Copy(Target, 0, Image, Off + UfsDinode.Db,
                    Math.Min(Target.Length, UfsDinode.SymlinkBlockBytes));
            }
            else
            {
                for (int I = 0; I < UfsDinode.DirectCount; I++)
                    WriteU32(Image, Off + UfsDinode.Db + I * 4, (uint)N.Db[I]);
                for (int I = 0; I < UfsDinode.IndirectCount; I++)
                    WriteU32(Image, Off + UfsDinode.Ib + I * 4, (uint)N.Ib[I]);
            }

            if ((N.Kind == NodeKind.Character) || (N.Kind == NodeKind.Block))
                WriteU32(Image, Off + UfsDinode.Db, EncodeDevice(N.Major, N.Minor));

            WriteU32(Image, Off + UfsDinode.Flags, 0);
            WriteU32(Image, Off + UfsDinode.Blocks, (uint)N.BlocksSectors);
            WriteU32(Image, Off + UfsDinode.Gen, (uint)(N.Ino & 0xFFFF));
            WriteU32(Image, Off + UfsDinode.Uid, N.Uid);
            WriteU32(Image, Off + UfsDinode.Gid, N.Gid);
        }

        private void WriteInodeUfs2(Node N, long Off)
        {
            WriteU16(Image, Off + Ufs2Dinode.Mode, (ushort)(TypeBits(N.Kind) | (N.Perm & 0xFFF)));
            WriteU16(Image, Off + Ufs2Dinode.Nlink, N.Nlink);
            WriteU32(Image, Off + Ufs2Dinode.Uid, N.Uid);
            WriteU32(Image, Off + Ufs2Dinode.Gid, N.Gid);
            WriteU32(Image, Off + Ufs2Dinode.BSizeField, (uint)BlockSize);
            WriteU64(Image, Off + Ufs2Dinode.SizeField, (ulong)N.Size);
            WriteU64(Image, Off + Ufs2Dinode.Blocks, (ulong)N.BlocksSectors);

            WriteU64(Image, Off + Ufs2Dinode.Atime, (ulong)NodeTime(N, false));
            WriteU64(Image, Off + Ufs2Dinode.Mtime, (ulong)NodeTime(N, false));
            WriteU64(Image, Off + Ufs2Dinode.Ctime, (ulong)NodeTime(N, true));
            WriteU64(Image, Off + Ufs2Dinode.Birthtime, (ulong)NodeTime(N, true));

            if (N.FastSymlink)
            {
                byte[] Target = N.Target ?? Array.Empty<byte>();
                Array.Copy(Target, 0, Image, Off + Ufs2Dinode.Db,
                    Math.Min(Target.Length, Ufs2Dinode.SymlinkBlockBytes));
            }
            else
            {
                for (int I = 0; I < Ufs2Dinode.DirectCount; I++)
                    WriteU64(Image, Off + Ufs2Dinode.Db + I * 8, N.Db[I]);
                for (int I = 0; I < Ufs2Dinode.IndirectCount; I++)
                    WriteU64(Image, Off + Ufs2Dinode.Ib + I * 8, N.Ib[I]);
            }

            if ((N.Kind == NodeKind.Character) || (N.Kind == NodeKind.Block))
                WriteU64(Image, Off + Ufs2Dinode.Db, EncodeDevice(N.Major, N.Minor));

            WriteU32(Image, Off + Ufs2Dinode.Gen, (uint)(N.Ino & 0xFFFF));
            WriteU32(Image, Off + Ufs2Dinode.KernFlags, 0);
            WriteU32(Image, Off + Ufs2Dinode.Flags, 0);
            WriteU32(Image, Off + Ufs2Dinode.ExtSize, 0);
            WriteU64(Image, Off + Ufs2Dinode.ExtB, 0);
            WriteU64(Image, Off + Ufs2Dinode.ExtB + 8, 0);
        }

        internal static uint EncodeDevice(uint Major, uint Minor) =>
            ((Major & 0xFFFFFFu) << 8) | (Minor & 0xFFu);

        private long InodeOffset(long Ino)
        {
            long Cg = Ino / Ipg;
            long Local = Ino % Ipg;
            long Block = Local / InodesPerBlock;
            long FragStart = Cg * Fpg + Iblkno + Block * FragsPerBlock;
            return FragStart * FragmentSize + (Local % InodesPerBlock) * InodeSize;
        }

        private void WriteCylinderGroups()
        {
            for (int G = 0; G < Ncg; G++)
            {
                var Cg = Cgs[G];
                int Off = (int)(((long)G * Fpg + Cblkno) * FragmentSize);

                WriteU32(Image, Off + UfsCylinderGroup.FirstField, 0);
                WriteU32(Image, Off + UfsCylinderGroup.Magic, UfsConstants.CgMagic);
                WriteU32(Image, Off + UfsCylinderGroup.OldTime, (Version == 2) ? 0u : (uint)TimeSeconds);
                WriteU32(Image, Off + UfsCylinderGroup.Cgx, (uint)G);
                WriteU16(Image, Off + UfsCylinderGroup.OldNcyl, (Version == 2) ? (ushort)0 : (ushort)1);
                if (Version == 2)
                    WriteU16(Image, Off + UfsCylinderGroup.OldNiblk, 0);
                else
                    WriteU16(Image, Off + UfsCylinderGroup.OldNiblk, (ushort)Math.Min(Ipg, 32767));
                WriteU32(Image, Off + UfsCylinderGroup.NDblk, (uint)Cg.NDblk);

                WriteU32(Image, Off + UfsCylinderGroup.Cs + 0, (uint)Cg.NDir);
                WriteU32(Image, Off + UfsCylinderGroup.Cs + 4, (uint)Cg.Nbfree);
                WriteU32(Image, Off + UfsCylinderGroup.Cs + 8, (uint)Cg.Nifree);
                WriteU32(Image, Off + UfsCylinderGroup.Cs + 12, (uint)Cg.Nffree);

                WriteU32(Image, Off + UfsCylinderGroup.Rotor, (uint)Cg.LastFrag);
                WriteU32(Image, Off + UfsCylinderGroup.FRotor, (uint)Cg.LastFrag);
                WriteU32(Image, Off + UfsCylinderGroup.IRotor, (uint)Cg.LastInode);

                for (int I = 0; I < Cg.FrSum.Length; I++)
                    WriteU32(Image, Off + UfsCylinderGroup.FrSum + I * 4, (uint)Cg.FrSum[I]);

                MapOffsets(Fpg, Ipg, out int IusedOff, out int FreeOff,
                    out int ClusterSumField, out int ClusterOff, out int NextFreeOff);

                int FreeBytes = HowMany(Fpg, 8);
                int ClusterSumBase = FreeOff + FreeBytes;

                if (Version == 2)
                {
                    // UFS2 has no legacy rotation tables: cg_old_btotoff/cg_old_boff are zero.
                    WriteU32(Image, Off + UfsCylinderGroup.BtotOff, 0);
                    WriteU32(Image, Off + UfsCylinderGroup.Boff, 0);
                }
                else
                {
                    WriteU32(Image, Off + UfsCylinderGroup.BtotOff, UfsCylinderGroup.Space);
                    WriteU32(Image, Off + UfsCylinderGroup.Boff, UfsCylinderGroup.Space + 4);
                }
                WriteU32(Image, Off + UfsCylinderGroup.IusedOff, (uint)IusedOff);
                WriteU32(Image, Off + UfsCylinderGroup.FreeOff, (uint)FreeOff);
                WriteU32(Image, Off + UfsCylinderGroup.NextFreeOff, (uint)NextFreeOff);
                WriteU32(Image, Off + UfsCylinderGroup.ClusterSumOff, (uint)ClusterSumField);
                WriteU32(Image, Off + UfsCylinderGroup.ClusterOff, (uint)ClusterOff);
                WriteU32(Image, Off + UfsCylinderGroup.NClusterBlks, (uint)(Cg.NDblk / FragsPerBlock));
                WriteU32(Image, Off + UfsCylinderGroup.Niblk,
                    (Version == 2) ? (uint)Ipg : (uint)(Ipg / InodesPerBlock));
                if (Version == 2)
                {
                    // All inodes below the CG's high-water mark must be marked initialized.
                    int Inited = Math.Min(Ipg, RoundUp(Cg.LastInode + 1, InodesPerBlock));
                    if (Inited < InodesPerBlock)
                        Inited = InodesPerBlock;
                    WriteU32(Image, Off + UfsCylinderGroup.InitedIblk, (uint)Inited);
                    WriteU64(Image, Off + UfsCylinderGroup.Time, (ulong)TimeSeconds);
                }
                else
                {
                    WriteU32(Image, Off + UfsCylinderGroup.InitedIblk, (uint)Ipg);
                }
                WriteU32(Image, Off + UfsCylinderGroup.Unrefs, 0);

                Array.Copy(Cg.InodeUsed, 0, Image, Off + IusedOff,
                    Math.Min(Cg.InodeUsed.Length, Image.Length - Off - IusedOff));
                Array.Copy(Cg.Free, 0, Image, Off + FreeOff,
                    Math.Min(Cg.Free.Length, Image.Length - Off - FreeOff));

                if (Version == 2)
                {
                    // Slot 0 is never stored: it overlaps the free bitmap tail.
                    for (int I = 1; I <= ContigSumSize; I++)
                        WriteU32(Image, Off + ClusterSumBase + (I - 1) * 4, (uint)Cg.ClusterSum[I]);
                }
                else
                {
                    for (int I = 0; I < Cg.ClusterSum.Length; I++)
                        WriteU32(Image, Off + ClusterSumField + I * 4, (uint)Cg.ClusterSum[I]);
                }

                Array.Copy(Cg.ClusterFree, 0, Image, Off + ClusterOff,
                    Math.Min(Cg.ClusterFree.Length, Image.Length - Off - ClusterOff));
            }
        }

        private void WriteSuperblocks()
        {
            WriteSuperblockAt(SbOffset);
            WriteSuperblockAt(Sblkno * FragmentSize);

            for (int G = 1; G < Ncg; G++)
                WriteSuperblockAt(((long)G * Fpg + Sblkno) * FragmentSize);
        }

        private void WriteSuperblockAt(long Offset)
        {
            int Sb = (int)Offset;

            WriteU32(Image, Sb + UfsSuperblock.FirstField, 0);
            WriteU32(Image, Sb + UfsSuperblock.Sblkno, (uint)Sblkno);
            WriteU32(Image, Sb + UfsSuperblock.Cblkno, (uint)Cblkno);
            WriteU32(Image, Sb + UfsSuperblock.Iblkno, (uint)Iblkno);
            WriteU32(Image, Sb + UfsSuperblock.Dblkno, (uint)Dblkno);

            WriteU32(Image, Sb + UfsSuperblock.OldTime, (Version == 2) ? 0u : (uint)TimeSeconds);
            WriteU32(Image, Sb + UfsSuperblock.OldSize, (Version == 2) ? 0u : (uint)TotalFrags);
            WriteU32(Image, Sb + UfsSuperblock.OldDsize, (Version == 2) ? 0u : (uint)ComputeDsize());
            WriteU32(Image, Sb + UfsSuperblock.Ncg, (uint)Ncg);
            WriteU32(Image, Sb + UfsSuperblock.Bsize, BlockSize);
            WriteU32(Image, Sb + UfsSuperblock.Fsize, FragmentSize);
            WriteU32(Image, Sb + UfsSuperblock.Frag, FragsPerBlock);
            WriteU32(Image, Sb + UfsSuperblock.MinFree, (Version == 2) ? 8u : 5u);
            WriteU32(Image, Sb + UfsSuperblock.RotDelay, 0);
            WriteU32(Image, Sb + UfsSuperblock.Rps, (Version == 2) ? 0u : 60u);
            WriteU32(Image, Sb + UfsSuperblock.Bmask, unchecked((uint)-BlockSize));
            WriteU32(Image, Sb + UfsSuperblock.Fmask, unchecked((uint)-FragmentSize));
            WriteU32(Image, Sb + UfsSuperblock.Bshift, 13);
            WriteU32(Image, Sb + UfsSuperblock.Fshift, 10);
            WriteU32(Image, Sb + UfsSuperblock.MaxContig, FragsPerBlock);
            WriteU32(Image, Sb + UfsSuperblock.MaxBpg, (uint)NIndir);
            WriteU32(Image, Sb + UfsSuperblock.FragShift, 3);
            WriteU32(Image, Sb + UfsSuperblock.FsToDbShift, 1);
            WriteU32(Image, Sb + UfsSuperblock.SbSizeField, (uint)SbFieldSize);
            WriteU32(Image, Sb + UfsSuperblock.NIndir, (uint)NIndir);
            WriteU32(Image, Sb + UfsSuperblock.Inopb, (uint)InodesPerBlock);
            WriteU32(Image, Sb + UfsSuperblock.OldNsPf, (Version == 2) ? 0u : (uint)(FragmentSize / 512));
            WriteU32(Image, Sb + UfsSuperblock.Optim, 0);
            WriteU32(Image, Sb + UfsSuperblock.OldNpsect, (Version == 2) ? 0u : (uint)(Fpg * 2));
            WriteU32(Image, Sb + UfsSuperblock.OldInterleave, (Version == 2) ? 0u : 1u);
            WriteU32(Image, Sb + UfsSuperblock.OldTrackSkew, 0);
            WriteU32(Image, Sb + UfsSuperblock.FsId, (uint)TimeSeconds);
            WriteU32(Image, Sb + UfsSuperblock.FsId + 4, (uint)Rng.Next());
            WriteU32(Image, Sb + UfsSuperblock.OldCsAddr, (Version == 2) ? 0u : (uint)CsAddr);
            WriteU32(Image, Sb + UfsSuperblock.CsSize, (uint)CsSize);
            WriteU32(Image, Sb + UfsSuperblock.CgSize, (uint)CgSize);
            WriteU32(Image, Sb + UfsSuperblock.OldNsect, (Version == 2) ? 0u : (uint)(Fpg * 2));
            WriteU32(Image, Sb + UfsSuperblock.OldSpc, (Version == 2) ? 0u : (uint)(Fpg * 2));
            WriteU32(Image, Sb + UfsSuperblock.OldNcyl, (Version == 2) ? 0u : (uint)Ncg);
            WriteU32(Image, Sb + UfsSuperblock.OldCpg, (Version == 2) ? 0u : 1u);
            WriteU32(Image, Sb + UfsSuperblock.Ipg, (uint)Ipg);
            WriteU32(Image, Sb + UfsSuperblock.Fpg, (uint)Fpg);

            WriteU32(Image, Sb + UfsSuperblock.OldCsTotal + 0, (uint)SumDirs());
            WriteU32(Image, Sb + UfsSuperblock.OldCsTotal + 4, (uint)SumFreeBlocks());
            WriteU32(Image, Sb + UfsSuperblock.OldCsTotal + 8, (uint)SumFreeInodes());
            WriteU32(Image, Sb + UfsSuperblock.OldCsTotal + 12, (uint)SumFreeFrags());

            Image[Sb + UfsSuperblock.Fmod] = 0;
            Image[Sb + UfsSuperblock.Clean] = 1;
            Image[Sb + UfsSuperblock.Ronly] = 0;
            Image[Sb + UfsSuperblock.OldFlags] = FsFlagsUpdated;

            if (Version == 2)
            {
                WriteVolumeName(Sb + UfsSuperblock.VolNameUfs2);
            }
            else
            {
                WriteVolumeName(Sb + UfsSuperblock.VolName);
            }

            WriteU64(Image, Sb + UfsSuperblock.SbLockActuAlloc, (ulong)SbOffset);
            WriteU64(Image, Sb + UfsSuperblock.SbLockLoc, (ulong)SbOffset);

            WriteU64(Image, Sb + UfsSuperblock.CsTotal + 0, (ulong)SumDirs());
            WriteU64(Image, Sb + UfsSuperblock.CsTotal + 8, (ulong)SumFreeBlocks());
            WriteU64(Image, Sb + UfsSuperblock.CsTotal + 16, (ulong)SumFreeInodes());
            WriteU64(Image, Sb + UfsSuperblock.CsTotal + 24, (ulong)SumFreeFrags());
            WriteU64(Image, Sb + UfsSuperblock.CsTotal + 32, 0);

            WriteU64(Image, Sb + UfsSuperblock.Time, (uint)TimeSeconds);
            WriteU64(Image, Sb + UfsSuperblock.Size64, (ulong)TotalFrags);
            WriteU64(Image, Sb + UfsSuperblock.Dsize64, (ulong)ComputeDsize());
            WriteU64(Image, Sb + UfsSuperblock.CsAddr, (ulong)CsAddr);

            WriteU32(Image, Sb + UfsSuperblock.AvgFileSize, 16384);
            WriteU32(Image, Sb + UfsSuperblock.AvgFpDir, 64);
            WriteU32(Image, Sb + UfsSuperblock.Mtime, (uint)TimeSeconds);

            if (Version == 2)
            {
                WriteU32(Image, Sb + UfsSuperblock.MaxBSize, 65536);
                WriteU64(Image, Sb + UfsSuperblock.ProviderSize, (ulong)TotalFrags);
                WriteU64(Image, Sb + UfsSuperblock.MetaSpace, (ulong)ComputeMetaSpace());
            }

            WriteU32(Image, Sb + UfsSuperblock.Flags, 0);
            WriteU32(Image, Sb + UfsSuperblock.ContigSumSize, ContigSumSize);
            WriteU32(Image, Sb + UfsSuperblock.MaxSymlinkLen, (uint)SymlinkInlineMax);
            WriteU32(Image, Sb + UfsSuperblock.OldInodeFmt, (Version == 2) ? 0u : 2u);
            WriteU64(Image, Sb + UfsSuperblock.MaxFileSize, MaxFileSize);
            WriteU64(Image, Sb + UfsSuperblock.QbMask, unchecked((ulong)(-BlockSize)));
            WriteU64(Image, Sb + UfsSuperblock.QfMask, unchecked((ulong)(-FragmentSize)));
            WriteU32(Image, Sb + UfsSuperblock.State, 0);
            WriteU32(Image, Sb + UfsSuperblock.OldPostBlFormat, (Version == 2) ? 0u : 1u);
            WriteU32(Image, Sb + UfsSuperblock.OldNrPos, (Version == 2) ? 0u : 1u);
            WriteU32(Image, Sb + UfsSuperblock.Magic,
                (Version == 2) ? UfsConstants.MagicUfs2 : UfsConstants.MagicUfs1);
        }

        private void WriteVolumeName(int Offset)
        {
            byte[] VolName = Encoding.UTF8.GetBytes(Label);
            Array.Copy(VolName, 0, Image, Offset,
                Math.Min(VolName.Length, UfsFsConstants.MaxVolumeName));
        }

        private ulong MaxFileSize =>
            (ulong)BlockSize * (ulong)((long)UfsDinode.DirectCount + NIndir +
                                      (long)NIndir * NIndir + (long)NIndir * NIndir * NIndir) - 1;

        private void WriteSummaryArea()
        {
            int Off = CsAddr * FragmentSize;
            for (int G = 0; G < Ncg; G++)
            {
                var Cg = Cgs[G];
                int Pos = Off + G * 16;
                WriteU32(Image, Pos + 0, (uint)Cg.NDir);
                WriteU32(Image, Pos + 4, (uint)Cg.Nbfree);
                WriteU32(Image, Pos + 8, (uint)Cg.Nifree);
                WriteU32(Image, Pos + 12, (uint)Cg.Nffree);
            }
        }

        private long ComputeDsize()
        {
            long Meta = 0;
            for (int G = 0; G < Ncg; G++)
                Meta += (G == 0) ? (Dblkno + CsFrags) : (Dblkno - Sblkno);

            return TotalFrags - Meta;
        }

        private long ComputeMetaSpace()
        {
            long PerGroup = (long)Fpg * 8 / 200 / FragsPerBlock * FragsPerBlock;
            return PerGroup;
        }

        private int SumDirs() => Cgs.Sum(C => C.NDir);

        private int SumFreeBlocks() => Cgs.Sum(C => C.Nbfree);

        private int SumFreeInodes() => Cgs.Sum(C => C.Nifree);

        private int SumFreeFrags() => Cgs.Sum(C => C.Nffree);

        // ------------------------------------------------------------- primitives

        internal static void WriteU16(byte[] Raw, long Offset, ushort Value)
        {
            Raw[Offset] = (byte)Value;
            Raw[Offset + 1] = (byte)(Value >> 8);
        }

        internal static void WriteU32(byte[] Raw, long Offset, uint Value)
        {
            Raw[Offset] = (byte)Value;
            Raw[Offset + 1] = (byte)(Value >> 8);
            Raw[Offset + 2] = (byte)(Value >> 16);
            Raw[Offset + 3] = (byte)(Value >> 24);
        }

        internal static void WriteU64(byte[] Raw, long Offset, ulong Value)
        {
            WriteU32(Raw, Offset, (uint)Value);
            WriteU32(Raw, Offset + 4, (uint)(Value >> 32));
        }
    }

    internal static class UfsFsConstants
    {
        public const int BlockSize = 8192;
        public const int FragmentSize = 1024;
        public const int FragsPerBlock = BlockSize / FragmentSize;
        public const int MaxVolumeName = 32;
        public const string DefaultLabel = "NYAUFS";
    }
}
