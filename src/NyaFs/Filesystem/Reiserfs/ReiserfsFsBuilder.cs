using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFs.Filesystem.Reiserfs
{
    /// <summary>
    /// ReiserFS 3.6 image builder.
    ///
    /// Produces a fresh volume with 4096 byte blocks, the r5 name hash, the
    /// standard 8192-block (32 MiB) journal at block 18, the superblock at
    /// block 16, spread bitmaps (block 17, then every 32768 blocks) and a
    /// B+tree holding a 3.6 stat data item per object.
    ///
    /// Supported: regular files (direct tails and indirect/unformatted data),
    /// directories with "." / ".." and r5-sorted entries, short symlinks,
    /// character/block devices, fifos and sockets, uid/gid/mode, and hard links
    /// (extra directory entries that keep the object key of the first name).
    ///
    /// Not supported: journal replay, extended attributes, 3.5 output, sparse
    /// files, symlink targets longer than one item.
    /// </summary>
    public sealed class ReiserfsFsBuilder : IFilesystemBuilder, IFilesystemTimeBuilder, IFilesystemHardlinkBuilder
    {
        public const int BlockSize = 4096;

        /// <summary>Smallest volume the default journal leaves room for.</summary>
        public const long MinimumBytes = 64L * 1024 * 1024;

        /// <summary>Largest image this builder produces (must stay below the CLR array limit).</summary>
        public const long MaximumBytes = 2L * 1024 * 1024 * 1024 - 1024 * 1024;

        private const int SuperblockBlock = 16;
        private const int FirstBitmapBlock = 17;
        private const int BitmapBlockBits = BlockSize * 8;          // 32768
        private const int JournalFirstBlock = 18;
        private const int JournalDataBlocks = 8192;                 // + 1 header = 8193 used blocks
        private const int FirstAllocBlock = JournalFirstBlock + JournalDataBlocks + 1; // 8211
        private const int MaxNameLength = 255;
        private const int MaxDirectTail = ReiserfsFormat.MaxItemLen; // 4048
        private const int MaxDirItemBody = ReiserfsFormat.MaxItemLen;
        private const int MaxIndirectPointers = ReiserfsFormat.MaxItemLen / 4;      // 1012
        private const int MaxInternalChildren = 169;
        private const int MaxObjectIdMapEntries = (BlockSize - ReiserfsFormat.SuperblockSize) / 4 / 2 * 2; // 972
        private const int MaxFileSize = int.MaxValue - 1;

        private static readonly byte[] SuperblockMagic = Encoding.ASCII.GetBytes("ReIsEr2Fs\0");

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

            public uint DirId;
            public uint ObjectId;
            public uint Nlink;
            public int ExtraLinkCount;
            public readonly List<ExtraName> ExtraNames = new List<ExtraName>();
            public long Size;
            public uint Blocks;
            public uint Rdev;
            public readonly List<DataChunk> Data = new List<DataChunk>();
            public long DirSize;
            public int EntryCount;
            public List<ItemSpec> DirItems = new List<ItemSpec>();
            public DateTime Created;
            public DateTime Modified;
        }

        /// <summary>A piece of file data: an indirect pointer list or a direct tail.</summary>
        private sealed class DataChunk
        {
            public bool IsIndirect;
            public long Offset;                 // file byte offset of the first byte
            public readonly List<uint> Pointers = new List<uint>();
            public byte[] Tail;
            public int FreeSpace;               // free bytes in the last unformatted node
        }

        private sealed class ItemSpec
        {
            public ReiserfsKey Key;
            public byte[] KeyBytes;
            public byte[] Body;
            public int EntryCount;              // directory items only
            public int FreeSpace;               // indirect items only
        }

        private sealed class TreeNode
        {
            public int Level;
            public List<ItemSpec> Items;        // leaves
            public List<TreeNode> Children;     // internal nodes
            public byte[] FirstKey;
            public int UsedSize;
            public long Block;
        }

        private sealed class DirEntrySpec
        {
            public byte[] Name;
            public uint DirId;
            public uint ObjectId;
            public uint Offset;
        }

        /// <summary>An extra name in a directory that resolves to an already written object.</summary>
        private sealed class ExtraName
        {
            public byte[] Name;
            public Node Target;
        }

        private readonly long RequestedBytes;
        private readonly string Label;
        private readonly Random Rng = new Random();

        private readonly List<Node> Nodes = new List<Node>();
        private readonly Dictionary<string, Node> NodeByPath = new Dictionary<string, Node>(StringComparer.Ordinal);
        private Node Root;

        private byte[] Image;
        private long TotalBlocks;
        private int BitmapCount;
        private bool[] Used;
        private long NextBlock;
        private long TimeSeconds;
        private byte[] VolumeUuid = new byte[16];
        private uint JournalMagic;

        public ReiserfsFsBuilder(long RequestedBytes, string Label = null)
        {
            this.RequestedBytes = RequestedBytes;
            this.Label = Label ?? "";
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
                    PermMode = 0x1ED,
                    ObjectId = ReiserfsFormat.RootObjectId,
                    DirId = ReiserfsFormat.RootParentObjectId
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
        /// Add another directory entry for an object that was already written (hard link).
        ///
        /// ReiserFS identifies an object by its stat-data key <c>(dir_id, objectid)</c>; the
        /// extra entry keeps that key, so both names resolve to the one stat data item and
        /// share content, xattrs and timestamps. Only the entry and <c>sd_nlink</c> change.
        /// </summary>
        public void HardLink(string Path, string TargetPath, uint User, uint Group, uint Mode)
        {
            var Target = FindNode(TargetPath);
            if (Target == null)
                throw new ArgumentException($"ReiserFS: hard link target '{TargetPath}' does not exist");

            if (Target.Kind == NodeKind.Directory)
                throw new ArgumentException($"ReiserFS: directory '{TargetPath}' cannot be hard linked");

            string NewPath = (string.IsNullOrEmpty(Path) || (Path == "/"))
                ? "/"
                : Path.Replace('\\', '/').TrimEnd('/');

            var Existing = FindNode(NewPath);
            if (Existing != null)
            {
                if (ReferenceEquals(Existing, Target))
                    return;

                throw new ArgumentException($"ReiserFS: hard link name '{Path}' already exists");
            }

            string ParentPath = GetParent(NewPath);
            var Parent = FindNode(ParentPath);
            if ((Parent == null) || (Parent.Kind != NodeKind.Directory))
                throw new InvalidOperationException($"ReiserFS: no parent directory for hard link '{Path}'");

            string Name = GetName(NewPath);
            if ((Name.Length == 0) || (Name == ".") || (Name == ".."))
                throw new ArgumentException($"ReiserFS: invalid hard link name '{Path}'");
            int NameBytes = Encoding.UTF8.GetByteCount(Name);
            if (NameBytes > MaxNameLength)
                throw new ArgumentException(
                    $"ReiserFS: hard link name '{Name}' is longer than {MaxNameLength} bytes");
            if (Parent.Children.Exists(C => C.Name == Name) ||
                Parent.ExtraNames.Exists(E => Encoding.UTF8.GetString(E.Name) == Name))
                throw new ArgumentException($"ReiserFS: hard link name '{Path}' already exists");
            Parent.ExtraNames.Add(new ExtraName
            {
                Name = Encoding.UTF8.GetBytes(Name),
                Target = Target
            });

            NodeByPath[NewPath] = Target;
            Target.ExtraLinkCount++;
        }

        // ------------------------------------------------------------- validation

        /// <summary>Suggested image size when FsSize is not set.</summary>
        public static long ImageSize(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            long Content = 0;
            long Entries = 0;
            if ((Fs != null) && (Fs.Fs != null) && (Fs.Fs.Root != null))
                Measure(Fs.Fs.Root, ref Content, ref Entries);

            long Metadata = (long)(FirstAllocBlock + 1) * BlockSize;
            long Size = Metadata + (Content * 11) / 10 + Entries * 96 + (4L * 1024 * 1024);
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
                Log.Error(0, "ReiserFS writer has no filesystem tree");
                return false;
            }

            try
            {
                CollectAndCheck(Fs);

                long Size = (Fs.FsSize > 0) ? Fs.FsSize : ImageSize(Fs);
                if (Size < MinimumBytes)
                    throw new PlanException(
                        $"ReiserFS volume is too small (at least {MinimumBytes / (1024 * 1024)} MiB is required)");
                if (Size > MaximumBytes)
                    throw new PlanException($"ReiserFS volume is limited to {MaximumBytes} bytes");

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

            if (Encoding.UTF8.GetByteCount(Label) > 16)
                throw new PlanException("ReiserFS volume label is longer than 16 bytes");

            if ((Fs.Fs.Root.Xattrs != null) && (Fs.Fs.Root.Xattrs.Count > 0))
                throw new PlanException(
                    $"ReiserFS writer does not support extended attributes " +
                    $"('{Fs.Fs.Root.Xattrs.Keys.First()}' on '/')");

            foreach (var N in Nodes)
            {
                if ((N.Name != null) && (N.Name.Length > 0))
                {
                    if (N.Name.IndexOf('/') >= 0)
                        throw new PlanException($"ReiserFS name contains '/': {N.Name}");
                    if (N.Name.IndexOf('\0') >= 0)
                        throw new PlanException($"ReiserFS name contains a NUL byte: {N.Path}");
                    if ((N.Name == ".") || (N.Name == ".."))
                        throw new PlanException($"ReiserFS name '{N.Name}' is reserved");
                    if (Encoding.UTF8.GetByteCount(N.Name) > MaxNameLength)
                        throw new PlanException($"name '{N.Name}' is longer than {MaxNameLength} bytes");
                }
                else if (N.Parent != null)
                    throw new PlanException($"ReiserFS entry '{N.Path}' has an empty name");

                if (N.Kind == NodeKind.SymLink)
                {
                    if ((N.LinkTarget == null) || (N.LinkTarget.Length == 0))
                        throw new PlanException($"symlink '{N.Path}' has no target");
                    if (N.LinkTarget.Length > MaxDirectTail)
                        throw new PlanException(
                            $"symlink '{N.Path}' target is longer than {MaxDirectTail} bytes");
                }

                if (N.Kind == NodeKind.File)
                {
                    if ((N.Content?.LongLength ?? 0) > MaxFileSize)
                        throw new PlanException($"file '{N.Path}' is larger than {MaxFileSize} bytes");
                }

                if ((N.Kind == NodeKind.Character) || (N.Kind == NodeKind.Block))
                {
                    if ((N.Major > 0xFFF) || (N.Minor > 0xFFFFF))
                        throw new PlanException(
                            $"device '{N.Path}' has a major/minor number that does not fit ReiserFS");
                }
            }

            foreach (var Dir in AllDirectories())
            {
                var Names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var C in Dir.Children)
                    if (!Names.Add(C.Name))
                        throw new PlanException($"ReiserFS duplicate name '{C.Name}' in one directory");
                foreach (var E in Dir.ExtraNames)
                    if (!Names.Add(Encoding.UTF8.GetString(E.Name)))
                        throw new PlanException(
                            $"ReiserFS duplicate name '{Encoding.UTF8.GetString(E.Name)}' in one directory");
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
                    throw new PlanException($"ReiserFS duplicate name '{I.ShortFilename}' in one directory");

                if ((I.Xattrs != null) && (I.Xattrs.Count > 0))
                    throw new PlanException(
                        $"ReiserFS writer does not support extended attributes " +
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
                            $"ReiserFS has no entry for '{I.Filename}' ({I.ItemType})");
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
                    throw new InvalidOperationException($"ReiserFS images are limited to {MaximumBytes} bytes");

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
            for (int Attempt = 0; Attempt < 10; Attempt++)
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

            throw new InvalidOperationException("ReiserFS image is too small for the requested files");
        }

        private long SuggestedSize()
        {
            long Content = 0;
            foreach (var N in Nodes)
            {
                if (N.Kind == NodeKind.File)
                    Content += N.Content?.LongLength ?? 0;
                else if (N.Kind == NodeKind.SymLink)
                    Content += N.LinkTarget?.LongLength ?? 0;
            }

            long Entries = 0;
            foreach (var D in AllDirectories())
                Entries += D.Children.Count * 40L + ReiserfsFormat.StatDataSize;

            long Metadata = (long)(FirstAllocBlock + 1) * BlockSize;
            long Size = Metadata + Content + Entries + (4L * 1024 * 1024);
            long Bitmaps = ((Size / BlockSize) + BitmapBlockBits - 1) / BitmapBlockBits;
            Size += Bitmaps * BlockSize;
            if (Size < MinimumBytes)
                Size = MinimumBytes;
            if (Size > MaximumBytes)
                Size = MaximumBytes;

            return (Size + BlockSize - 1) & ~(long)(BlockSize - 1);
        }

        // ---------------------------------------------------------------- planning

        private void Plan(long Size)
        {
            TotalBlocks = Size / BlockSize;
            if (TotalBlocks <= FirstAllocBlock)
                throw new PlanException("ReiserFS image is too small for the journal", true);

            BitmapCount = (int)((TotalBlocks + BitmapBlockBits - 1) / BitmapBlockBits);
            if (BitmapCount < 1)
                BitmapCount = 1;

            Used = new bool[TotalBlocks];
            NextBlock = FirstAllocBlock;
            Image = new byte[checked((int)Size)];
            TimeSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            JournalMagic = (uint)Rng.Next(int.MinValue, int.MaxValue);
            Rng.NextBytes(VolumeUuid);
            VolumeUuid[6] = (byte)((VolumeUuid[6] & 0x0F) | 0x40);
            VolumeUuid[8] = (byte)((VolumeUuid[8] & 0x3F) | 0x80);

            MarkMetadataBlocks();

            AssignObjectIds();

            foreach (var N in Nodes)
                PlanNodeData(N);
            PlanNodeData(Root);
            foreach (var N in AllDirectories())
                PlanDirectory(N);
            var Items = BuildItems();
            var RootNode = BuildTree(Items);

            AllocateTreeBlocks(RootNode);

            int UsedCount = 0;
            for (long I = 0; I < TotalBlocks; I++)
                if (Used[I])
                    UsedCount++;

            WriteTree(RootNode);
            WriteJournalHeader();
            WriteSuperblock(UsedCount, RootNode);
            WriteBitmapBlocks();
        }

        private void MarkMetadataBlocks()
        {
            for (int I = 0; I <= SuperblockBlock; I++)
                Used[I] = true;

            Used[FirstBitmapBlock] = true;
            for (int I = 1; I < BitmapCount; I++)
                Used[(long)I * BitmapBlockBits] = true;

            for (int I = 0; I <= JournalDataBlocks; I++)
                Used[JournalFirstBlock + I] = true;
        }

        private long AllocateBlock()
        {
            while ((NextBlock < TotalBlocks) && Used[NextBlock])
                NextBlock++;

            if (NextBlock >= TotalBlocks)
                throw new PlanException("ReiserFS image has no free blocks left", true);

            Used[NextBlock] = true;
            return NextBlock++;
        }

        private void AssignObjectIds()
        {
            Root.ObjectId = ReiserfsFormat.RootObjectId;
            Root.DirId = ReiserfsFormat.RootParentObjectId;

            uint Next = ReiserfsFormat.RootObjectId;
            foreach (var N in Nodes)
            {
                Next++;
                N.ObjectId = Next;
                N.DirId = N.Parent.ObjectId;
            }
        }

        private static int RoundUp8(int Value) => (Value + 7) & ~7;

        private static ushort ModeOf(NodeKind Kind) => Kind switch
        {
            NodeKind.Directory => ReiserfsFormat.SIfDir,
            NodeKind.File => ReiserfsFormat.SIfReg,
            NodeKind.SymLink => ReiserfsFormat.SIfLnk,
            NodeKind.Character => ReiserfsFormat.SIfChr,
            NodeKind.Block => ReiserfsFormat.SIfBlk,
            NodeKind.Fifo => ReiserfsFormat.SIfFifo,
            _ => ReiserfsFormat.SIfSock
        };

        private void PlanNodeData(Node N)
        {
            N.Data.Clear();
            N.Blocks = 0;
            N.Size = 0;
            N.Rdev = 0;

            switch (N.Kind)
            {
                case NodeKind.Directory:
                    N.Nlink = (uint)((N.Parent == null ? 3 : 2) +
                        N.Children.Count(C => C.Kind == NodeKind.Directory));
                    break;

                case NodeKind.SymLink:
                    N.Size = N.LinkTarget.LongLength;
                    N.Nlink = 1;
                    N.Blocks = (uint)((N.Size + 511) / 512);
                    N.Data.Add(new DataChunk
                    {
                        IsIndirect = false,
                        Offset = 0,
                        Tail = N.LinkTarget
                    });
                    break;

                case NodeKind.File:
                    PlanFileData(N);
                    N.Nlink = 1;
                    break;

                case NodeKind.Character:
                case NodeKind.Block:
                    N.Nlink = 1;
                    N.Rdev = ReiserfsFormat.NewEncodeDev(N.Major, N.Minor);
                    break;

                default:
                    N.Nlink = 1;
                    break;
            }

            // Every extra hard link name bumps the shared inode's link count.
            N.Nlink += (uint)N.ExtraLinkCount;
        }

        private static bool StoreTailInUnfm(long Size, int Tail, int BlockSizeValue)
        {
            int MaxItem = BlockSizeValue - ReiserfsFormat.BlockHeadSize - ReiserfsFormat.ItemHeadSize;
            if (Tail == 0)
                return true;
            if (Tail > MaxItem)
                return true;
            if (Size >= (long)BlockSizeValue * 4)
                return true;
            if ((Size >= (long)BlockSizeValue * 3) && (Tail >= MaxItem / 4))
                return true;
            if ((Size >= (long)BlockSizeValue * 2) && (Tail >= MaxItem / 2))
                return true;
            if ((Size >= BlockSizeValue) && (Tail >= MaxItem * 3 / 4))
                return true;

            return false;
        }

        private void PlanFileData(Node N)
        {
            long Length = N.Content?.LongLength ?? 0;
            N.Size = Length;

            if (Length <= 0)
            {
                N.Blocks = 0;
                return;
            }

            int Tail = (int)(Length % BlockSize);
            int Full = (int)(Length / BlockSize);
            bool TailInUnfm = StoreTailInUnfm(Length, Tail, BlockSize);

            int DataBlocks = TailInUnfm ? Full + (Tail > 0 ? 1 : 0) : Full;

            var Pointers = new List<uint>(DataBlocks);
            var Chunks = N.Data;

            long Position = 0;
            var Current = new DataChunk { IsIndirect = true, Offset = 0 };
            DataChunk LastIndirect = null;

            for (int I = 0; I < DataBlocks; I++)
            {
                long BlockNumber = AllocateBlock();
                int Offset = checked((int)(BlockNumber * BlockSize));

                int Copy = (int)Math.Min(BlockSize, Length - Position);
                if (Copy > 0)
                    Array.Copy(N.Content, Position, Image, Offset, Copy);

                Current.Pointers.Add((uint)BlockNumber);
                Position += BlockSize;

                if (Current.Pointers.Count == MaxIndirectPointers)
                {
                    Chunks.Add(Current);
                    LastIndirect = Current;
                    Current = new DataChunk { IsIndirect = true, Offset = Position };
                }
            }

            if (Current.Pointers.Count > 0)
            {
                LastIndirect = Current;
                Chunks.Add(Current);
            }

            if (TailInUnfm && (Tail > 0) && (LastIndirect != null))
                LastIndirect.FreeSpace = BlockSize - Tail;

            N.Blocks = (uint)(DataBlocks * (BlockSize / 512));

            if (!TailInUnfm && (Tail > 0))
            {
                byte[] Body = new byte[Tail];
                Array.Copy(N.Content, Full * (long)BlockSize, Body, 0, Tail);
                Chunks.Add(new DataChunk
                {
                    IsIndirect = false,
                    Offset = (long)Full * BlockSize,
                    Tail = Body
                });

                N.Blocks += (uint)(BlockSize / 512);
            }
        }

        private void PlanDirectory(Node Dir)
        {
            var Entries = new List<DirEntrySpec>();
            long DirSize = 0;

            Entries.Add(new DirEntrySpec
            {
                Name = Encoding.ASCII.GetBytes("."),
                DirId = Dir.DirId,
                ObjectId = Dir.ObjectId,
                Offset = 1
            });

            uint ParentDirId = (Dir.Parent == null) ? 0 : Dir.Parent.DirId;
            uint ParentObjectId = (Dir.Parent == null) ? ReiserfsFormat.RootParentObjectId : Dir.Parent.ObjectId;
            Entries.Add(new DirEntrySpec
            {
                Name = Encoding.ASCII.GetBytes(".."),
                DirId = ParentDirId,
                ObjectId = ParentObjectId,
                Offset = 2
            });

            var HashUse = new Dictionary<uint, int>();
            foreach (var C in Dir.Children)
            {
                byte[] Name = Encoding.UTF8.GetBytes(C.Name);
                uint Hash = ReiserfsFormat.R5Hash(Name, 0, Name.Length);

                HashUse.TryGetValue(Hash, out int Generation);
                if (Generation > 127)
                    throw new PlanException($"ReiserFS too many identical name hashes in '{Dir.Path}'");
                HashUse[Hash] = Generation + 1;

                Entries.Add(new DirEntrySpec
                {
                    Name = Name,
                    DirId = C.DirId,
                    ObjectId = C.ObjectId,
                    Offset = Hash + (uint)Generation
                });
            }

            // Hard link names keep the object key of the inode they point at.
            foreach (var Extra in Dir.ExtraNames)
            {
                byte[] Name = Extra.Name;
                uint Hash = ReiserfsFormat.R5Hash(Name, 0, Name.Length);

                HashUse.TryGetValue(Hash, out int Generation);
                if (Generation > 127)
                    throw new PlanException($"ReiserFS too many identical name hashes in '{Dir.Path}'");
                HashUse[Hash] = Generation + 1;

                Entries.Add(new DirEntrySpec
                {
                    Name = Name,
                    DirId = Extra.Target.DirId,
                    ObjectId = Extra.Target.ObjectId,
                    Offset = Hash + (uint)Generation
                });
            }

            Entries.Sort((A, B) => A.Offset.CompareTo(B.Offset));

            Dir.EntryCount = Entries.Count;
            Dir.DirItems = BuildDirectoryItems(Dir, Entries);
            foreach (var Item in Dir.DirItems)
                DirSize += Item.Body.Length;

            Dir.DirSize = DirSize;
            Dir.Size = DirSize;
            Dir.Blocks = (uint)((DirSize + 511) / 512);
        }

        private static List<ItemSpec> BuildDirectoryItems(Node Dir, List<DirEntrySpec> Entries)
        {
            var Result = new List<ItemSpec>();
            int Index = 0;

            while (Index < Entries.Count)
            {
                int Start = Index;
                int Body = 0;
                while (Index < Entries.Count)
                {
                    int Slot = ReiserfsFormat.DirEntryHeadSize + RoundUp8(Entries[Index].Name.Length);
                    if ((Index > Start) && (Body + Slot > MaxDirItemBody))
                        break;
                    Body += Slot;
                    Index++;
                }

                if ((Index == Start) || (Body > ReiserfsFormat.MaxItemLen))
                    throw new PlanException("ReiserFS directory item does not fit in a block");

                int Count = Index - Start;
                byte[] ItemBody = new byte[Body];
                int Location = Body;

                for (int I = Start; I < Index; I++)
                {
                    DirEntrySpec E = Entries[I];
                    Location -= RoundUp8(E.Name.Length);
                    int Deh = (I - Start) * ReiserfsFormat.DirEntryHeadSize;

                    ReiserfsFormat.WriteU32(ItemBody, Deh, E.Offset);
                    ReiserfsFormat.WriteU32(ItemBody, Deh + 4, E.DirId);
                    ReiserfsFormat.WriteU32(ItemBody, Deh + 8, E.ObjectId);
                    ReiserfsFormat.WriteU16(ItemBody, Deh + 12, (ushort)Location);
                    ReiserfsFormat.WriteU16(ItemBody, Deh + 14, 4); // DEH_Visible
                    Array.Copy(E.Name, 0, ItemBody, Location, E.Name.Length);
                }

                var Key = new ReiserfsKey
                {
                    DirId = Dir.DirId,
                    ObjectId = Dir.ObjectId,
                    Offset = Entries[Start].Offset,
                    Type = ReiserfsItemType.Direntry,
                    Format = 0
                };

                Result.Add(new ItemSpec
                {
                    Key = Key,
                    KeyBytes = EncodeKey(Key),
                    Body = ItemBody,
                    EntryCount = Count
                });
            }

            return Result;
        }

        private static byte[] EncodeKey(ReiserfsKey Key)
        {
            byte[] Res = new byte[ReiserfsFormat.KeySize];
            ReiserfsFormat.WriteKey(Res, 0, Key.DirId, Key.ObjectId, Key.Offset,
                (int)Key.Type, Key.Format);
            return Res;
        }

        private List<ItemSpec> BuildItems()
        {
            var Items = new List<ItemSpec>();

            foreach (var N in Nodes)
            {
                if (N.Parent == null)
                    continue;

                AddStatData(Items, N);
            }
            AddStatData(Items, Root);

            foreach (var D in AllDirectories())
                foreach (var Item in D.DirItems)
                    Items.Add(Item);

            foreach (var N in Nodes)
                AddDataItems(Items, N);

            Items.Sort((A, B) =>
            {
                ReiserfsKey KA = A.Key;
                ReiserfsKey KB = B.Key;
                return ReiserfsFormat.CompareKeys(ref KA, ref KB);
            });

            return Items;
        }

        private void AddStatData(List<ItemSpec> Items, Node N)
        {
            byte[] Body = new byte[ReiserfsFormat.StatDataSize];
            ReiserfsFormat.WriteU16(Body, 0, (ushort)(ModeOf(N.Kind) | N.PermMode));
            ReiserfsFormat.WriteU16(Body, 2, 0);
            ReiserfsFormat.WriteU32(Body, 4, N.Nlink);
            ReiserfsFormat.WriteU64(Body, 8, (ulong)N.Size);
            ReiserfsFormat.WriteU32(Body, 16, N.Uid);
            ReiserfsFormat.WriteU32(Body, 20, N.Gid);
            long Modified = NyaFs.Filesystem.Universal.Helper.FsHelper.HasTimestamp(N.Modified)
                ? NyaFs.Filesystem.Universal.Helper.FsHelper.ToUnixSeconds(N.Modified)
                : TimeSeconds;
            long Created = NyaFs.Filesystem.Universal.Helper.FsHelper.HasTimestamp(N.Created)
                ? NyaFs.Filesystem.Universal.Helper.FsHelper.ToUnixSeconds(N.Created)
                : Modified;

            ReiserfsFormat.WriteU32(Body, 24, (uint)Modified);   // st_atime
            ReiserfsFormat.WriteU32(Body, 28, (uint)Modified);   // st_mtime
            ReiserfsFormat.WriteU32(Body, 32, (uint)Created);    // st_ctime
            ReiserfsFormat.WriteU32(Body, 36, N.Blocks);
            ReiserfsFormat.WriteU32(Body, 40, N.Rdev);

            var Key = new ReiserfsKey
            {
                DirId = N.DirId,
                ObjectId = N.ObjectId,
                Offset = 0,
                Type = ReiserfsItemType.StatData,
                Format = 1
            };

            Items.Add(new ItemSpec
            {
                Key = Key,
                KeyBytes = EncodeKey(Key),
                Body = Body,
                FreeSpace = 0xFFFF
            });
        }

        private void AddDataItems(List<ItemSpec> Items, Node N)
        {
            foreach (var Chunk in N.Data)
            {
                if (Chunk.IsIndirect)
                {
                    byte[] Body = new byte[Chunk.Pointers.Count * 4];
                    for (int I = 0; I < Chunk.Pointers.Count; I++)
                        ReiserfsFormat.WriteU32(Body, I * 4, Chunk.Pointers[I]);

                    var Key = new ReiserfsKey
                    {
                        DirId = N.DirId,
                        ObjectId = N.ObjectId,
                        Offset = (ulong)(Chunk.Offset + 1),
                        Type = ReiserfsItemType.Indirect,
                        Format = 1
                    };

                    Items.Add(new ItemSpec
                    {
                        Key = Key,
                        KeyBytes = EncodeKey(Key),
                        Body = Body,
                        FreeSpace = (Chunk.FreeSpace > 0) ? Chunk.FreeSpace : 0
                    });
                }
                else
                {
                    var Key = new ReiserfsKey
                    {
                        DirId = N.DirId,
                        ObjectId = N.ObjectId,
                        Offset = (ulong)(Chunk.Offset + 1),
                        Type = ReiserfsItemType.Direct,
                        Format = (N.Kind == NodeKind.SymLink) ? 0 : 1
                    };

                    Items.Add(new ItemSpec
                    {
                        Key = Key,
                        KeyBytes = EncodeKey(Key),
                        Body = Chunk.Tail,
                        FreeSpace = 0xFFFF
                    });
                }
            }
        }

        // ------------------------------------------------------------- leaf packing

        private static bool CanAppend(List<ItemSpec> Leaf, ItemSpec Item)
        {
            if (Leaf.Count == 0)
                return true;

            ItemSpec Prev = Leaf[Leaf.Count - 1];

            switch (Item.Key.Type)
            {
                case ReiserfsItemType.StatData:
                    return true;

                case ReiserfsItemType.Indirect:
                case ReiserfsItemType.Direntry:
                    return (Prev.Key.Type == ReiserfsItemType.StatData) &&
                           (Prev.Key.DirId == Item.Key.DirId) &&
                           (Prev.Key.ObjectId == Item.Key.ObjectId);

                case ReiserfsItemType.Direct:
                    if ((Prev.Key.DirId != Item.Key.DirId) || (Prev.Key.ObjectId != Item.Key.ObjectId))
                        return false;

                    if (Prev.Key.Type == ReiserfsItemType.StatData)
                        return Item.Key.Offset == 1;

                    if (Prev.Key.Type == ReiserfsItemType.Indirect)
                    {
                        ulong PrevEnd = Prev.Key.Offset + (ulong)(Prev.Body.Length / 4) * (ulong)BlockSize;
                        return PrevEnd == Item.Key.Offset;
                    }

                    return false;

                default:
                    return false;
            }
        }

        private static List<List<ItemSpec>> PackLeaves(List<ItemSpec> Items)
        {
            var Leaves = new List<List<ItemSpec>>();
            var Current = new List<ItemSpec>();
            int Used = ReiserfsFormat.BlockHeadSize;

            foreach (var Item in Items)
            {
                if (Item.Body.Length > ReiserfsFormat.MaxItemLen)
                    throw new PlanException("ReiserFS item is too large for a leaf block");

                int Need = ReiserfsFormat.ItemHeadSize + Item.Body.Length;
                bool Fits = (Used + Need) <= BlockSize;
                bool Adjacent = CanAppend(Current, Item);

                if ((Current.Count > 0) && (!Fits || !Adjacent))
                {
                    Leaves.Add(Current);
                    Current = new List<ItemSpec>();
                    Used = ReiserfsFormat.BlockHeadSize;
                }

                if (ReiserfsFormat.BlockHeadSize + Need > BlockSize)
                    throw new PlanException("ReiserFS item does not fit in an empty leaf");

                Current.Add(Item);
                Used += Need;
            }

            if (Current.Count > 0)
                Leaves.Add(Current);

            return Leaves;
        }

        // ---------------------------------------------------------------- B+tree

        private TreeNode BuildTree(List<ItemSpec> Items)
        {
            var Leaves = new List<TreeNode>();
            foreach (var ItemsInLeaf in PackLeaves(Items))
            {
                int Size = ReiserfsFormat.BlockHeadSize;
                foreach (var Item in ItemsInLeaf)
                    Size += ReiserfsFormat.ItemHeadSize + Item.Body.Length;

                Leaves.Add(new TreeNode
                {
                    Level = 1,
                    Items = ItemsInLeaf,
                    FirstKey = ItemsInLeaf[0].KeyBytes,
                    UsedSize = Size
                });
            }

            var Level = Leaves;
            int NodeLevel = 2;

            while (Level.Count > 1)
            {
                var Next = new List<TreeNode>();
                int Index = 0;

                while (Index < Level.Count)
                {
                    int Count = Math.Min(MaxInternalChildren, Level.Count - Index);
                    var Children = Level.GetRange(Index, Count);
                    Index += Count;

                    int Size = ReiserfsFormat.BlockHeadSize +
                               (Count - 1) * ReiserfsFormat.KeySize +
                               Count * ReiserfsFormat.DiskChildSize;

                    if (Size > BlockSize)
                        throw new PlanException("ReiserFS internal node does not fit in a block");

                    Next.Add(new TreeNode
                    {
                        Level = NodeLevel,
                        Children = Children,
                        FirstKey = Children[0].FirstKey,
                        UsedSize = Size
                    });
                }

                Level = Next;
                NodeLevel++;
            }

            TreeNode RootNode = Level[0];
            if (RootNode.Level > ReiserfsFormat.MaxHeight)
                throw new PlanException("ReiserFS tree is too deep");

            return RootNode;
        }

        private void AllocateTreeBlocks(TreeNode Node)
        {
            Node.Block = AllocateBlock();
            if (Node.Children != null)
                foreach (var Child in Node.Children)
                    AllocateTreeBlocks(Child);
        }

        // ---------------------------------------------------------------- writing

        private void WriteTree(TreeNode Node)
        {
            if (Node.Level == 1)
                WriteLeaf(Node);
            else
                WriteInternal(Node);
        }

        private void WriteLeaf(TreeNode Node)
        {
            long BlockOffset = Node.Block * BlockSize;
            int Offset = checked((int)BlockOffset);
            int Count = Node.Items.Count;

            ReiserfsFormat.WriteU16(Image, Offset, 1);
            ReiserfsFormat.WriteU16(Image, Offset + 2, (ushort)Count);

            int FreeSpace = BlockSize - ReiserfsFormat.BlockHeadSize;
            int BodyPosition = BlockSize;

            for (int I = 0; I < Count; I++)
            {
                ItemSpec Item = Node.Items[I];
                BodyPosition -= Item.Body.Length;
                FreeSpace -= ReiserfsFormat.ItemHeadSize + Item.Body.Length;

                int Ih = Offset + ReiserfsFormat.BlockHeadSize + I * ReiserfsFormat.ItemHeadSize;
                Array.Copy(Item.KeyBytes, 0, Image, Ih, ReiserfsFormat.KeySize);

                int CountOrFree;
                if (Item.Key.Type == ReiserfsItemType.Direntry)
                    CountOrFree = Item.EntryCount;
                else if (Item.Key.Type == ReiserfsItemType.Indirect)
                    CountOrFree = Item.FreeSpace;
                else
                    CountOrFree = Item.FreeSpace;

                ReiserfsFormat.WriteU16(Image, Ih + 16, (ushort)CountOrFree);
                ReiserfsFormat.WriteU16(Image, Ih + 18, (ushort)Item.Body.Length);
                ReiserfsFormat.WriteU16(Image, Ih + 20, (ushort)BodyPosition);
                ReiserfsFormat.WriteU16(Image, Ih + 22, (ushort)Item.Key.Format);
            }

            ReiserfsFormat.WriteU16(Image, Offset + 4, (ushort)FreeSpace);
            ReiserfsFormat.WriteU16(Image, Offset + 6, 0);

            BodyPosition = BlockSize;
            for (int I = 0; I < Count; I++)
            {
                ItemSpec Item = Node.Items[I];
                BodyPosition -= Item.Body.Length;
                Array.Copy(Item.Body, 0, Image, Offset + BodyPosition, Item.Body.Length);
            }
        }

        private void WriteInternal(TreeNode Node)
        {
            int Offset = checked((int)(Node.Block * BlockSize));
            int Children = Node.Children.Count;
            int Keys = Children - 1;

            ReiserfsFormat.WriteU16(Image, Offset, (ushort)Node.Level);
            ReiserfsFormat.WriteU16(Image, Offset + 2, (ushort)Keys);
            ReiserfsFormat.WriteU16(Image, Offset + 4, (ushort)(BlockSize - Node.UsedSize));
            ReiserfsFormat.WriteU16(Image, Offset + 6, 0);

            for (int I = 1; I < Children; I++)
            {
                byte[] Key = Node.Children[I].FirstKey;
                Array.Copy(Key, 0, Image, Offset + ReiserfsFormat.BlockHeadSize + (I - 1) * ReiserfsFormat.KeySize,
                    ReiserfsFormat.KeySize);
            }

            int ChildBase = Offset + ReiserfsFormat.BlockHeadSize + Keys * ReiserfsFormat.KeySize;
            for (int I = 0; I < Children; I++)
            {
                TreeNode Child = Node.Children[I];
                ReiserfsFormat.WriteU32(Image, ChildBase + I * ReiserfsFormat.DiskChildSize, (uint)Child.Block);
                ReiserfsFormat.WriteU16(Image, ChildBase + I * ReiserfsFormat.DiskChildSize + 4,
                    (ushort)(Child.UsedSize - ReiserfsFormat.BlockHeadSize));
                ReiserfsFormat.WriteU16(Image, ChildBase + I * ReiserfsFormat.DiskChildSize + 6, 0);
            }

            foreach (var Child in Node.Children)
                WriteTree(Child);
        }

        /// <summary>
        /// The journal header block lives right after the journal data blocks
        /// (first block + size). reiserfsck compares its journal_params with the
        /// superblock copy and rewrites the block when they differ.
        /// </summary>
        private void WriteJournalHeader()
        {
            int Offset = (JournalFirstBlock + JournalDataBlocks) * BlockSize;

            ReiserfsFormat.WriteU32(Image, Offset + 0, 0);    // jh_last_flush_trans_id
            ReiserfsFormat.WriteU32(Image, Offset + 4, 0);    // jh_first_unflushed_offset
            ReiserfsFormat.WriteU32(Image, Offset + 8, 0);    // jh_mount_id

            ReiserfsFormat.WriteU32(Image, Offset + 12, JournalFirstBlock);
            ReiserfsFormat.WriteU32(Image, Offset + 16, 0);
            ReiserfsFormat.WriteU32(Image, Offset + 20, JournalDataBlocks);
            ReiserfsFormat.WriteU32(Image, Offset + 24, 1024);
            ReiserfsFormat.WriteU32(Image, Offset + 28, JournalMagic);
            ReiserfsFormat.WriteU32(Image, Offset + 32, 900);
            ReiserfsFormat.WriteU32(Image, Offset + 36, 30);
            ReiserfsFormat.WriteU32(Image, Offset + 40, 30);

            ReiserfsFormat.WriteU32(Image, Offset + 44, 0);   // jh_last_check_mount_id
        }

        private void WriteSuperblock(int UsedCount, TreeNode RootNode)
        {            int Offset = SuperblockBlock * BlockSize;

            ReiserfsFormat.WriteU32(Image, Offset + 0, (uint)TotalBlocks);
            ReiserfsFormat.WriteU32(Image, Offset + 4, (uint)(TotalBlocks - UsedCount));
            ReiserfsFormat.WriteU32(Image, Offset + 8, (uint)RootNode.Block);

            // journal_params
            ReiserfsFormat.WriteU32(Image, Offset + 12, JournalFirstBlock);
            ReiserfsFormat.WriteU32(Image, Offset + 16, 0);
            ReiserfsFormat.WriteU32(Image, Offset + 20, JournalDataBlocks);
            ReiserfsFormat.WriteU32(Image, Offset + 24, 1024);
            ReiserfsFormat.WriteU32(Image, Offset + 28, JournalMagic);
            ReiserfsFormat.WriteU32(Image, Offset + 32, 900);
            ReiserfsFormat.WriteU32(Image, Offset + 36, 30);
            ReiserfsFormat.WriteU32(Image, Offset + 40, 30);

            ReiserfsFormat.WriteU16(Image, Offset + 44, BlockSize);
            ReiserfsFormat.WriteU16(Image, Offset + 46, (ushort)MaxObjectIdMapEntries);
            ReiserfsFormat.WriteU16(Image, Offset + 48, 2);
            ReiserfsFormat.WriteU16(Image, Offset + 50, 1);   // FS_CLEANLY_UMOUNTED
            Array.Copy(SuperblockMagic, 0, Image, Offset + 52, SuperblockMagic.Length);
            ReiserfsFormat.WriteU16(Image, Offset + 62, 0);   // fs_state
            ReiserfsFormat.WriteU32(Image, Offset + 64, 3);   // r5 hash
            ReiserfsFormat.WriteU16(Image, Offset + 68, (ushort)(RootNode.Level + 1));
            ReiserfsFormat.WriteU16(Image, Offset + 70, (ushort)BitmapCount);
            ReiserfsFormat.WriteU16(Image, Offset + 72, 2);   // format 3.6
            ReiserfsFormat.WriteU16(Image, Offset + 74, 0);

            ReiserfsFormat.WriteU32(Image, Offset + 76, 0);   // inode generation
            ReiserfsFormat.WriteU32(Image, Offset + 80, 1);   // attributes cleared
            Array.Copy(VolumeUuid, 0, Image, Offset + 84, 16);

            byte[] LabelBytes = Encoding.UTF8.GetBytes(Label);
            if (LabelBytes.Length > 16)
                LabelBytes = LabelBytes.Take(16).ToArray();
            Array.Copy(LabelBytes, 0, Image, Offset + 100, LabelBytes.Length);

            ReiserfsFormat.WriteU16(Image, Offset + 116, 1);
            ReiserfsFormat.WriteU16(Image, Offset + 118, 30);
            ReiserfsFormat.WriteU32(Image, Offset + 120, (uint)TimeSeconds);
            ReiserfsFormat.WriteU32(Image, Offset + 124, 180u * 24 * 60 * 60);

            // Object id map: [1, last + 1) — all ids from 1 to N are in use.
            uint LastObjectId = Root.ObjectId;
            foreach (var N in Nodes)
                if (N.ObjectId > LastObjectId)
                    LastObjectId = N.ObjectId;

            ReiserfsFormat.WriteU32(Image, Offset + ReiserfsFormat.SuperblockSize + 0, 1);
            ReiserfsFormat.WriteU32(Image, Offset + ReiserfsFormat.SuperblockSize + 4, LastObjectId + 1);
        }

        private void WriteBitmapBlocks()
        {
            for (int Bitmap = 0; Bitmap < BitmapCount; Bitmap++)
            {
                long Base = (Bitmap == 0) ? 0 : (long)Bitmap * BitmapBlockBits;
                long DiskBlock = (Bitmap == 0) ? FirstBitmapBlock : Base;
                int Offset = checked((int)(DiskBlock * BlockSize));

                var Bits = new byte[BlockSize];
                for (int I = 0; I < BitmapBlockBits; I++)
                {
                    long Block = Base + I;
                    bool Set = (Block >= TotalBlocks) || Used[Block];
                    if (Set)
                        Bits[I >> 3] |= (byte)(1 << (I & 7));
                }

                Array.Copy(Bits, 0, Image, Offset, BlockSize);
            }
        }
    }
}
