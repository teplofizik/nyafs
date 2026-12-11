using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFs.Filesystem.Ufs
{
    /// <summary>
    /// Builder for fresh UFS1 (Berkeley Fast Filesystem) volumes.
    ///
    /// Geometry follows the classic <c>newfs</c> / <c>makefs -t ffs -o version=1</c>
    /// layout: 8 KiB blocks with 1 KiB fragments (8 fragments per block), a
    /// superblock at offset 8192 plus a backup copy inside every cylinder group,
    /// 128 byte inodes and a block/inode bitmap per cylinder group. The cylinder
    /// group summary area lives at <c>fs_csaddr</c> and every group descriptor
    /// carries its own copy of the summary.
    ///
    /// Supported: regular files (direct plus single/double/triple indirect blocks),
    /// directories (512 byte directory blocks with <c>.</c> and <c>..</c>), fast
    /// (inline) and extent backed symlinks, character/block devices, fifos,
    /// sockets, uid/gid and file modes, names up to 255 bytes.
    ///
    /// Not supported: UFS2, soft updates/journal, extended attributes, ACLs and
    /// hard link identity (a hard link is stored as a separate file).
    /// </summary>
    public sealed class UfsFsBuilder : IFilesystemBuilder
    {
        public const int BlockSize = UfsFsConstants.BlockSize;
        public const int FragmentSize = UfsFsConstants.FragmentSize;
        public const int FragsPerBlock = UfsFsConstants.FragsPerBlock;
        public const int InodeSize = UfsDinode.Size;
        public const int InodesPerBlock = BlockSize / InodeSize;
        public const int NIndir = BlockSize / 4;
        public const int ContigSumSize = 8;

        /// <summary>Smallest volume this builder produces for the classic geometry.</summary>
        public const long MinimumBytes = 32L << 20;

        /// <summary>Largest image handled by the byte[] based pipeline.</summary>
        public const long MaximumBytes = 2L << 30;

        private const int Sblkno = 16;
        private const int Cblkno = 24;
        private const int Iblkno = 32;
        private const int MaxNameLength = UfsDirect.MaxNameLength;

        private const byte FsFlagsUpdated = 0x80;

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
            public uint[] Entries;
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

            public long Ino;
            public long Size;
            public byte[] Payload;
            public bool FastSymlink;
            public uint[] BlockMap;
            public readonly uint[] Db = new uint[UfsDinode.DirectCount];
            public readonly uint[] Ib = new uint[UfsDinode.IndirectCount];
            public readonly List<PointerBlock> Pointers = new List<PointerBlock>();
            public long BlocksSectors;
            public ushort Nlink = 1;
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

        public UfsFsBuilder(long RequestedBytes, string Label = null)
        {
            this.RequestedBytes = RequestedBytes;
            this.Label = string.IsNullOrEmpty(Label) ? UfsFsConstants.DefaultLabel : Label;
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
                            $"device '{N.Path}' has a major/minor number that does not fit UFS1 " +
                            "(minor must be <= 255)");
                }
            }

            foreach (var Dir in AllDirectories())
            {
                var Names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var C in Dir.Children)
                    if (!Names.Add(C.Name))
                        throw new PlanException($"UFS duplicate name '{C.Name}' in one directory");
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

        private static int RoundUpInodes(int Value) =>
            Math.Max(InodesPerBlock, RoundUp(Value, InodesPerBlock));

        private static void MapOffsets(int FpgValue, int IpgValue,
            out int IusedOff, out int FreeOff, out int ClusterSumOff, out int ClusterOff, out int NextFreeOff)
        {
            IusedOff = UfsCylinderGroup.IusedBase;
            FreeOff = IusedOff + HowMany(IpgValue, 8);
            ClusterSumOff = FreeOff + HowMany(FpgValue, 8);
            ClusterOff = ClusterSumOff + (ContigSumSize + 1) * 4;
            NextFreeOff = ClusterOff + HowMany(FpgValue / FragsPerBlock, 8);
        }

        private static int MaxFragmentsPerGroup(int IpgValue)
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
            CgSize = RoundUp(NextFree, 512);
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
                        N.Payload = N.Content ?? Array.Empty<byte>();
                        N.Size = N.Payload.LongLength;
                        break;

                    case NodeKind.SymLink:
                        {
                            byte[] Target = N.Target ?? Array.Empty<byte>();
                            if (Target.LongLength < UfsDinode.SymlinkBlockBytes)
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
            var Entries = new List<Node>(Dir.Children);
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

            for (long I = 0; I < Blocks; I++)
            {
                long Remain = N.Size - I * BlockSize;
                int Count = (Remain >= BlockSize)
                    ? FragsPerBlock
                    : (int)((Remain + FragmentSize - 1) / FragmentSize);
                if (Count < 1)
                    Count = 1;

                int Addr = AllocFrags(Count);
                Data[I] = (uint)Addr;
                Frags += Count;
                if (I < UfsDinode.DirectCount)
                    N.Db[I] = (uint)Addr;
            }

            long Index = UfsDinode.DirectCount;
            long Left = Blocks - Index;

            N.BlockMap = Data;

            if (Left > 0)
            {
                long Count = Math.Min(NIndir, Left);
                N.Ib[0] = (uint)BuildIndirect(N, 1, Index, Count, ref Frags);
                Index += Count;
                Left -= Count;
            }

            if (Left > 0)
            {
                long Count = Math.Min((long)NIndir * NIndir, Left);
                N.Ib[1] = (uint)BuildIndirect(N, 2, Index, Count, ref Frags);
                Index += Count;
                Left -= Count;
            }

            if (Left > 0)
            {
                long Count = Math.Min((long)NIndir * NIndir * NIndir, Left);
                N.Ib[2] = (uint)BuildIndirect(N, 3, Index, Count, ref Frags);
                Index += Count;
                Left -= Count;
            }

            if (Left > 0)
                throw new PlanException($"file '{N.Path}' is too large for a UFS1 inode");

            N.BlockMap = Data;
            N.BlocksSectors = Frags * (FragmentSize / 512);
        }

        private int BuildIndirect(Node N, int Level, long FirstBlock, long Count, ref long Frags)
        {
            int Frag = AllocFrags(FragsPerBlock);
            Frags += FragsPerBlock;

            var Entries = new uint[NIndir];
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
                    Entries[Child] = (uint)BuildIndirect(N, Level - 1,
                        FirstBlock + (long)Child * PerChild, Take, ref Frags);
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
                        WriteU32(Image, Off + I * 4, P.Entries[I]);
                }
            }
        }

        private void WriteInodes()
        {
            foreach (var N in Nodes)
            {
                long Off = InodeOffset(N.Ino);
                if ((Off < 0) || (Off + InodeSize > Image.LongLength))
                    throw new PlanException("UFS inode does not fit the volume");

                WriteU16(Image, Off + UfsDinode.Mode, (ushort)(TypeBits(N.Kind) | (N.Perm & 0xFFF)));
                WriteU16(Image, Off + UfsDinode.Nlink, N.Nlink);
                WriteU32(Image, Off + UfsDinode.OldId, N.Uid);
                WriteU64(Image, Off + UfsDinode.SizeField, (ulong)N.Size);

                WriteU32(Image, Off + UfsDinode.Atime, (uint)TimeSeconds);
                WriteU32(Image, Off + UfsDinode.Mtime, (uint)TimeSeconds);
                WriteU32(Image, Off + UfsDinode.Ctime, (uint)TimeSeconds);

                if (N.FastSymlink)
                {
                    byte[] Target = N.Target ?? Array.Empty<byte>();
                    Array.Copy(Target, 0, Image, Off + UfsDinode.Db,
                        Math.Min(Target.Length, UfsDinode.SymlinkBlockBytes));
                }
                else
                {
                    for (int I = 0; I < UfsDinode.DirectCount; I++)
                        WriteU32(Image, Off + UfsDinode.Db + I * 4, N.Db[I]);
                    for (int I = 0; I < UfsDinode.IndirectCount; I++)
                        WriteU32(Image, Off + UfsDinode.Ib + I * 4, N.Ib[I]);
                }

                if ((N.Kind == NodeKind.Character) || (N.Kind == NodeKind.Block))
                    WriteU32(Image, Off + UfsDinode.Db, EncodeDevice(N.Major, N.Minor));

                WriteU32(Image, Off + UfsDinode.Flags, 0);
                WriteU32(Image, Off + UfsDinode.Blocks, (uint)N.BlocksSectors);
                WriteU32(Image, Off + UfsDinode.Gen, (uint)(N.Ino & 0xFFFF));
                WriteU32(Image, Off + UfsDinode.Uid, N.Uid);
                WriteU32(Image, Off + UfsDinode.Gid, N.Gid);
            }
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
                WriteU32(Image, Off + UfsCylinderGroup.OldTime, (uint)TimeSeconds);
                WriteU32(Image, Off + UfsCylinderGroup.Cgx, (uint)G);
                WriteU16(Image, Off + UfsCylinderGroup.OldNcyl, 1);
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
                    out int ClusterSumOff, out int ClusterOff, out int NextFreeOff);

                WriteU32(Image, Off + UfsCylinderGroup.BtotOff, UfsCylinderGroup.Space);
                WriteU32(Image, Off + UfsCylinderGroup.Boff, UfsCylinderGroup.Space + 4);
                WriteU32(Image, Off + UfsCylinderGroup.IusedOff, (uint)IusedOff);
                WriteU32(Image, Off + UfsCylinderGroup.FreeOff, (uint)FreeOff);
                WriteU32(Image, Off + UfsCylinderGroup.NextFreeOff, (uint)NextFreeOff);
                WriteU32(Image, Off + UfsCylinderGroup.ClusterSumOff, (uint)ClusterSumOff);
                WriteU32(Image, Off + UfsCylinderGroup.ClusterOff, (uint)ClusterOff);
                WriteU32(Image, Off + UfsCylinderGroup.NClusterBlks, (uint)(Cg.NDblk / FragsPerBlock));
                WriteU32(Image, Off + UfsCylinderGroup.Niblk, (uint)(Ipg / InodesPerBlock));
                WriteU32(Image, Off + UfsCylinderGroup.InitedIblk, (uint)Ipg);
                WriteU32(Image, Off + UfsCylinderGroup.Unrefs, 0);

                Array.Copy(Cg.InodeUsed, 0, Image, Off + IusedOff,
                    Math.Min(Cg.InodeUsed.Length, Image.Length - Off - IusedOff));
                Array.Copy(Cg.Free, 0, Image, Off + FreeOff,
                    Math.Min(Cg.Free.Length, Image.Length - Off - FreeOff));

                for (int I = 0; I < Cg.ClusterSum.Length; I++)
                    WriteU32(Image, Off + ClusterSumOff + I * 4, (uint)Cg.ClusterSum[I]);

                Array.Copy(Cg.ClusterFree, 0, Image, Off + ClusterOff,
                    Math.Min(Cg.ClusterFree.Length, Image.Length - Off - ClusterOff));
            }
        }

        private void WriteSuperblocks()
        {
            WriteSuperblockAt(UfsSuperblock.Offset);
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

            WriteU32(Image, Sb + UfsSuperblock.OldTime, (uint)TimeSeconds);
            WriteU32(Image, Sb + UfsSuperblock.OldSize, (uint)TotalFrags);
            WriteU32(Image, Sb + UfsSuperblock.OldDsize, (uint)ComputeDsize());
            WriteU32(Image, Sb + UfsSuperblock.Ncg, (uint)Ncg);
            WriteU32(Image, Sb + UfsSuperblock.Bsize, BlockSize);
            WriteU32(Image, Sb + UfsSuperblock.Fsize, FragmentSize);
            WriteU32(Image, Sb + UfsSuperblock.Frag, FragsPerBlock);
            WriteU32(Image, Sb + UfsSuperblock.MinFree, 5);
            WriteU32(Image, Sb + UfsSuperblock.RotDelay, 0);
            WriteU32(Image, Sb + UfsSuperblock.Rps, 60);
            WriteU32(Image, Sb + UfsSuperblock.Bmask, unchecked((uint)-BlockSize));
            WriteU32(Image, Sb + UfsSuperblock.Fmask, unchecked((uint)-FragmentSize));
            WriteU32(Image, Sb + UfsSuperblock.Bshift, 13);
            WriteU32(Image, Sb + UfsSuperblock.Fshift, 10);
            WriteU32(Image, Sb + UfsSuperblock.MaxContig, FragsPerBlock);
            WriteU32(Image, Sb + UfsSuperblock.MaxBpg, NIndir);
            WriteU32(Image, Sb + UfsSuperblock.FragShift, 3);
            WriteU32(Image, Sb + UfsSuperblock.FsToDbShift, 1);
            WriteU32(Image, Sb + UfsSuperblock.SbSizeField, UfsSuperblock.Sbsize);
            WriteU32(Image, Sb + UfsSuperblock.NIndir, NIndir);
            WriteU32(Image, Sb + UfsSuperblock.Inopb, InodesPerBlock);
            WriteU32(Image, Sb + UfsSuperblock.OldNsPf, FragmentSize / 512);
            WriteU32(Image, Sb + UfsSuperblock.Optim, 0);
            WriteU32(Image, Sb + UfsSuperblock.OldNpsect, (uint)(Fpg * 2));
            WriteU32(Image, Sb + UfsSuperblock.OldInterleave, 1);
            WriteU32(Image, Sb + UfsSuperblock.OldTrackSkew, 0);
            WriteU32(Image, Sb + UfsSuperblock.FsId, (uint)TimeSeconds);
            WriteU32(Image, Sb + UfsSuperblock.FsId + 4, (uint)Rng.Next());
            WriteU32(Image, Sb + UfsSuperblock.OldCsAddr, (uint)CsAddr);
            WriteU32(Image, Sb + UfsSuperblock.CsSize, (uint)CsSize);
            WriteU32(Image, Sb + UfsSuperblock.CgSize, (uint)CgSize);
            WriteU32(Image, Sb + UfsSuperblock.OldNsect, (uint)(Fpg * 2));
            WriteU32(Image, Sb + UfsSuperblock.OldSpc, (uint)(Fpg * 2));
            WriteU32(Image, Sb + UfsSuperblock.OldNcyl, (uint)Ncg);
            WriteU32(Image, Sb + UfsSuperblock.OldCpg, 1);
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

            byte[] VolName = Encoding.UTF8.GetBytes(Label);
            Array.Copy(VolName, 0, Image, Sb + UfsSuperblock.VolName,
                Math.Min(VolName.Length, UfsFsConstants.MaxVolumeName));

            WriteU64(Image, Sb + UfsSuperblock.SbLockActuAlloc, 0);
            WriteU64(Image, Sb + UfsSuperblock.SbLockLoc, UfsSuperblock.Offset);

            WriteU64(Image, Sb + UfsSuperblock.CsTotal + 0, (ulong)SumDirs());
            WriteU64(Image, Sb + UfsSuperblock.CsTotal + 8, (ulong)SumFreeBlocks());
            WriteU64(Image, Sb + UfsSuperblock.CsTotal + 16, (ulong)SumFreeInodes());
            WriteU64(Image, Sb + UfsSuperblock.CsTotal + 24, (ulong)SumFreeFrags());

            WriteU64(Image, Sb + UfsSuperblock.Time, (uint)TimeSeconds);
            WriteU64(Image, Sb + UfsSuperblock.Size64, (ulong)TotalFrags);
            WriteU64(Image, Sb + UfsSuperblock.Dsize64, (ulong)ComputeDsize());
            WriteU64(Image, Sb + UfsSuperblock.CsAddr, (ulong)CsAddr);

            WriteU32(Image, Sb + UfsSuperblock.AvgFileSize, 16384);
            WriteU32(Image, Sb + UfsSuperblock.AvgFpDir, 64);
            WriteU32(Image, Sb + UfsSuperblock.Mtime, (uint)TimeSeconds);

            WriteU32(Image, Sb + UfsSuperblock.Flags, 0);
            WriteU32(Image, Sb + UfsSuperblock.ContigSumSize, ContigSumSize);
            WriteU32(Image, Sb + UfsSuperblock.MaxSymlinkLen, UfsDinode.SymlinkBlockBytes);
            WriteU32(Image, Sb + UfsSuperblock.OldInodeFmt, 2);
            WriteU64(Image, Sb + UfsSuperblock.MaxFileSize, MaxFileSize);
            WriteU64(Image, Sb + UfsSuperblock.QbMask, unchecked((ulong)(-BlockSize)));
            WriteU64(Image, Sb + UfsSuperblock.QfMask, unchecked((ulong)(-FragmentSize)));
            WriteU32(Image, Sb + UfsSuperblock.State, 0);
            WriteU32(Image, Sb + UfsSuperblock.OldPostBlFormat, 1);
            WriteU32(Image, Sb + UfsSuperblock.OldNrPos, 1);
            WriteU32(Image, Sb + UfsSuperblock.Magic, UfsConstants.MagicUfs1);
        }

        private static readonly ulong MaxFileSize =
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
