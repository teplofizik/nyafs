using NyaFs.Filesystem.Universal;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.Filesystem.Jfs
{
    /// <summary>
    /// JFS/JFS2 image builder.
    ///
    /// The builder writes a complete, standalone JFS aggregate: superblock,
    /// aggregate inode map/table, block allocation map, inline journal, fileset
    /// inode map/table, legacy (non-indexed) dtree directories and xtree file
    /// data.  It does not require an external mkfs image.
    ///
    /// Hard links are supported: an extra dtree entry reuses the inode number of
    /// the first name and only <c>di_nlink</c> of that inode is increased.
    /// </summary>
    public class JfsFsBuilder : IFilesystemBuilder, IXattrBuilder, IFilesystemTimeBuilder, IFilesystemHardlinkBuilder
    {
        public const int BlockSize = 4096;
        private const int PageSize = 4096;
        private const int SuperblockOffset = 0x8000;
        private const int DinodeSize = 512;
        private const int InodeUnionOffset = 128;
        private const int BtreeRootOffset = 224;       // di_xtroot / di_dtroot
        private const int InlineDataOffset = 256;      // di_inline_all
        private const int InlineEaOffset = 384;        // di_inlineea
        private const int InlineEaSize = 128;
        private const int FastSymlinkSize = 256;
        private const int RootInode = 2;
        private const int AclInode = 3;
        private const int FirstUserInode = 4;
        private const int FilesetInode = 16;
        private const int MaxNameLength = 255;

        private const uint Ifmt = 0xF000;
        private const uint Ifdir = 0x4000;
        private const uint Ifreg = 0x8000;
        private const uint Iflnk = 0xA000;
        private const uint Ifchr = 0x2000;
        private const uint Ifblk = 0x6000;
        private const uint Iffifo = 0x1000;
        private const uint Ifsock = 0xC000;
        private const uint Ifjournal = 0x00010000;
        private const uint InlineEaBit = 0x00040000;
        private const uint MetadataMode = Ifjournal | Ifreg; // IFJOURNAL | S_IFREG
        private const uint JfsFlag = 0x10000900; // JFS_LINUX | JFS_GROUPCOMMIT | JFS_INLINELOG

        private const int XtRootInitSlots = 10;
        private const int XtRootMaxSlots = 18;
        private const int XtEntryStart = 2;
        private const int XtPageMaxSlots = 256;
        private const int ImapXadsPerLeaf = XtPageMaxSlots - XtEntryStart;
        private const int DtRootMaxSlots = 9;
        private const int DtPageMaxSlots = 128;
        private const int DtPageStblSlots = 4;
        private const int DtEntryStart = 1;
        private const int DtSlotSize = 32;
        private const int LeafNameChars = 13;
        private const int InternalNameChars = 11;
        private const int NameCharsPerSlot = 15;

        private readonly long RequestedBytes;
        private readonly int SuperblockVersion;

        private sealed class Node
        {
            public string Name = "";
            public string Path = "";
            public Node Parent;
            public uint Ino;
            public uint Type;
            public uint Mode;       // permission bits only
            public uint Uid;
            public uint Gid;
            public byte[] Content;
            public string Target;
            public uint Rdev;
            public readonly List<Node> Children = new List<Node>();
            public readonly Dictionary<string, Node> ChildByName = new Dictionary<string, Node>(StringComparer.Ordinal);

            /// <summary>Additional names (hard links) in this directory pointing at existing inodes.</summary>
            public readonly List<ExtraDirEntry> ExtraEntries = new List<ExtraDirEntry>();
            public int ExtraLinkCount;
            public readonly Dictionary<string, byte[]> Xattrs = new Dictionary<string, byte[]>();
            public DateTime Created;
            public DateTime Modified;

            // Directory layout.
            public bool InlineDt = true;
            public readonly List<DtPage> DtPages = new List<DtPage>();
            public DtRootInfo DtRoot;
            public int FirstPageBlock;
            public int PageBlocks => DtPages.Count;

            // Data layout.
            public int DataStart;
            public int DataBlocks;
            public int EaStart;
            public int EaBlocks;

            public bool IsDir => (Type & Ifmt) == Ifdir;
            public bool IsSymlink => (Type & Ifmt) == Iflnk;
        }

        private sealed class DtEntry
        {
            public string Name;
            public uint Inode;
            public DtPage Child;
            public int Slot;
        }

        /// <summary>An extra name in a directory that resolves to an already written inode.</summary>
        private sealed class ExtraDirEntry
        {
            public string Name;
            public Node Target;
        }

        private sealed class DtPage
        {
            public bool Leaf;
            public int Level;
            public int Block;
            public int GroupIndex;
            public DtPage[] Siblings;
            public readonly List<DtEntry> Entries = new List<DtEntry>();
            public string Key = "";
        }

        private sealed class DtRootInfo
        {
            public bool Leaf;
            public int Count;
            public int[] Slots = new int[DtRootMaxSlots - 1];
            public DtEntry[] Entries;
        }

        private static readonly Random Rng = new Random();

        private Node Root;
        private uint InodeStamp;
        private int NextIno = FirstUserInode;
        private readonly Dictionary<uint, Node> NodeByIno = new Dictionary<uint, Node>();

        /// <param name="TotalBytes">Requested aggregate size in bytes (0 = minimal).</param>
        /// <param name="Version">Superblock version: 1 (classic inline log) or 2 (Linux-native marker).</param>
        public JfsFsBuilder(long TotalBytes, int Version = 1)
        {
            if ((Version != 1) && (Version != 2))
                throw new ArgumentOutOfRangeException(nameof(Version), "JFS superblock version must be 1 or 2");

            RequestedBytes = TotalBytes;
            SuperblockVersion = Version;
        }

        // ---------------------------------------------------------------
        // IFilesystemBuilder
        // ---------------------------------------------------------------

        public void Directory(string Path, uint User, uint Group, uint Mode) =>
            GetOrCreate(Path, User, Group, Mode & 0xFFF, Ifdir, null, null, 0);

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode) =>
            GetOrCreate(Path, User, Group, Mode & 0xFFF, Ifreg, Content, null, 0);

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            GetOrCreate(Path, User, Group, Mode & 0xFFF, Iflnk, null, Target ?? "", 0);

        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            GetOrCreate(Path, User, Group, Mode & 0xFFF, Ifchr, null, null, EncodeDev(Major, Minor));

        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            GetOrCreate(Path, User, Group, Mode & 0xFFF, Ifblk, null, null, EncodeDev(Major, Minor));

        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            GetOrCreate(Path, User, Group, Mode & 0xFFF, Iffifo, null, null, 0);

        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            GetOrCreate(Path, User, Group, Mode & 0xFFF, Ifsock, null, null, 0);

        public void Xattr(string Path, string Name, byte[] Value)
        {
            var N = ResolveNode(Path);
            if (N != null)
                N.Xattrs[Name ?? ""] = Value ?? Array.Empty<byte>();
        }

        /// <summary>
        /// Add another directory entry for an inode that was already written (hard link).
        ///
        /// JFS dtrees only carry (name, inode) pairs, so the entry reuses
        /// <see cref="Node.Ino"/> and only <c>di_nlink</c> of the target changes: no inode,
        /// data blocks or extended attributes are allocated.
        /// </summary>
        public void HardLink(string Path, string TargetPath, uint User, uint Group, uint Mode)
        {
            var Target = ResolveNode(TargetPath);
            if (Target == null)
                throw new ArgumentException($"JFS: hard link target '{TargetPath}' does not exist");

            if (Target.IsDir)
                throw new ArgumentException($"JFS: directory '{TargetPath}' cannot be hard linked");

            var Parts = SplitPath(Path);
            if (Parts.Length == 0)
                throw new ArgumentException($"JFS: invalid hard link name '{Path}'");

            var Parent = Root;
            for (int I = 0; I < Parts.Length - 1; I++)
            {
                Parent = FindChild(Parent, Parts[I]);
                if ((Parent == null) || !Parent.IsDir)
                    throw new InvalidOperationException($"JFS: no parent directory for hard link '{Path}'");
            }

            string Name = Parts[Parts.Length - 1];
            if ((Name == ".") || (Name == ".."))
                throw new ArgumentException($"JFS: invalid hard link name '{Path}'");
            if (Encoding.UTF8.GetByteCount(Name) > MaxNameLength)
                throw new ArgumentException($"JFS: hard link name '{Name}' is longer than {MaxNameLength} bytes");
            if ((FindChild(Parent, Name) != null) || Parent.ExtraEntries.Exists(E => E.Name == Name))
                throw new ArgumentException($"JFS: hard link name '{Path}' already exists");

            Parent.ExtraEntries.Add(new ExtraDirEntry { Name = Name, Target = Target });
            Target.ExtraLinkCount++;
        }

        public void SetItemTimes(string Path, DateTime Created, DateTime Modified)
        {
            var N = ResolveNode(Path);
            if (N != null)
            {
                N.Created = Created;
                N.Modified = Modified;
            }
        }

        // ---------------------------------------------------------------
        // Tree construction
        // ---------------------------------------------------------------

        private void EnsureRoot()
        {
            if (Root == null)
            {
                Root = new Node
                {
                    Name = "",
                    Path = "",
                    Type = Ifdir,
                    Mode = 0x1ED,
                    Ino = RootInode
                };
            }
        }

        private void GetOrCreate(string Path, uint User, uint Group, uint Mode, uint Type,
            byte[] Content, string Target, uint Rdev)
        {
            EnsureRoot();
            var Parts = SplitPath(Path);
            if (Parts.Length == 0)
            {
                Root.Uid = User;
                Root.Gid = Group;
                Root.Mode = Mode;
                Root.Type = Type;
                return;
            }

            var Parent = Root;
            for (int I = 0; I < Parts.Length - 1; I++)
            {
                var Next = FindChild(Parent, Parts[I]);
                if (Next == null)
                {
                    Next = new Node
                    {
                        Name = Parts[I],
                        Path = Combine(Parent.Path, Parts[I]),
                        Parent = Parent,
                        Type = Ifdir,
                        Mode = 0x1ED,
                        Ino = (uint)NextIno++
                    };
                    Parent.Children.Add(Next);
                    Parent.ChildByName[Parts[I]] = Next;
                }
                Parent = Next;
            }

            string Name = Parts[Parts.Length - 1];
            var Node = FindChild(Parent, Name);
            if (Node == null)
            {
                Node = new Node
                {
                    Name = Name,
                    Path = Combine(Parent.Path, Name),
                    Parent = Parent,
                    Ino = (uint)NextIno++
                };
                Parent.Children.Add(Node);
                Parent.ChildByName[Name] = Node;
            }

            Node.Type = Type;
            Node.Mode = Mode;
            Node.Uid = User;
            Node.Gid = Group;
            Node.Content = Content;
            Node.Target = Target;
            Node.Rdev = Rdev;
        }

        private Node ResolveNode(string Path)
        {
            EnsureRoot();
            var Parts = SplitPath(Path);
            var Cur = Root;
            foreach (var P in Parts)
            {
                Cur = FindChild(Cur, P);
                if (Cur == null)
                    return null;
            }
            return Cur;
        }

        private static Node FindChild(Node Parent, string Name) =>
            Parent.ChildByName.TryGetValue(Name, out var Node) ? Node : null;

        private static string[] SplitPath(string Path) =>
            (Path ?? "").Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);

        private static string Combine(string Parent, string Name) =>
            String.IsNullOrEmpty(Parent) ? Name : Parent + "/" + Name;

        private static uint EncodeDev(uint Major, uint Minor) =>
            (Minor & 0xFF) | ((Major & 0xFFF) << 8) | ((Minor & ~0xFFu) << 12);

        // ---------------------------------------------------------------
        // Image generation
        // ---------------------------------------------------------------

        public byte[] GetFilesystemImage()
        {
            EnsureRoot();
            AssignInodeNumbers();
            BuildDirectoryLayouts();

            // Iterate the bmap size because it shifts every block after it.
            int bmapPages = 1;
            long usedEnd = 0;
            for (int I = 0; I < 16; I++)
            {
                usedEnd = LayoutMetadataAndData(bmapPages);
                int NewPages = GetBmapPages((int)(usedEnd + 64));
                if (NewPages == bmapPages)
                    break;
                bmapPages = NewPages;
            }

            long totalBlocks = ChooseTotalBlocks(usedEnd);
            int fsckLength = 0;
            int aggregate = 0;
            int logStart = 0;
            for (int I = 0; I < 16; I++)
            {
                aggregate = (int)(totalBlocks - JfsLogBlocks - fsckLength);
                if (aggregate < usedEnd)
                    throw new ArgumentException("JFS: image size is too small for the supplied data");
                int NewFsck = GetFsckWorkspaceBlocks(aggregate);
                if (NewFsck == fsckLength)
                    break;
                fsckLength = NewFsck;
            }
            aggregate = (int)(totalBlocks - JfsLogBlocks - fsckLength);
            if (aggregate < usedEnd)
                throw new ArgumentException("JFS: image size is too small for the supplied data");
            logStart = aggregate + fsckLength;

            // Re-run the layout with the final aggregate size; bmap pages may change.
            int finalBmapPages = GetBmapPages(aggregate);
            if (finalBmapPages != bmapPages)
            {
                bmapPages = finalBmapPages;
                usedEnd = LayoutMetadataAndData(bmapPages);
                if (usedEnd > aggregate)
                    throw new ArgumentException("JFS: image size is too small for the supplied data");
            }

            var Image = new byte[totalBlocks * (long)BlockSize];

            var Bmap = new BmapBuilder(aggregate, (int)usedEnd, bmapPages);
            Bmap.BuildInto(Image, BmapStartBlock);

            BuildSuperblocks(Image, aggregate, fsckLength, logStart, Bmap);
            BuildAggregateInodeMaps(Image, bmapPages);
            BuildAggregateInodes(Image, bmapPages);
            BuildFilesetInodeMap(Image);
            BuildImapLeaves(Image);
            BuildJournal(Image, logStart);
            WriteAllInodes(Image);
            WriteDirectoryPages(Image);
            WriteFileData(Image);
            WriteExtents(Image);

            return Image;
        }

        private const int JfsLogBlocks = 256;
        private const int BmapStartBlock = 16;
        private const int FixedMetadataBlocks = 16;

        private int AitBlock => 11;
        private int SecAimBlock;
        private int SecAitBlock;
        private int FilesetImapBlock;
        private int ImapLeafStart;
        private int SecImapLeafStart;
        private int ImapLeafCount;
        private int ImapDataBlocks;
        private int InodeExtentStart;
        private int DirPageStart;
        private int FileDataStart;
        private int EaDataStart;
        private int ExtentCount;
        private int IagCount;

        private void AssignInodeNumbers()
        {
            uint Next = FirstUserInode;
            NodeByIno.Clear();
            var Stack = new Stack<Node>();
            Stack.Push(Root);
            while (Stack.Count > 0)
            {
                var N = Stack.Pop();
                if (N != Root)
                {
                    N.Ino = Next++;
                    NodeByIno[N.Ino] = N;
                }
                foreach (var C in N.Children)
                    Stack.Push(C);
            }
            NextIno = (int)Next;
        }

        private long ComputeUsedEnd()
        {
            long Pages = 0;
            foreach (var N in EnumerateNodes())
                Pages += N.PageBlocks;
            long Data = 0;
            foreach (var N in EnumerateNodes())
            {
                if ((N.Type & Ifmt) == Ifreg)
                    Data += DivUp(N.Content?.Length ?? 0, BlockSize);
                else if ((N.Type & Ifmt) == Iflnk && (N.Target?.Length ?? 0) >= FastSymlinkSize)
                    Data += DivUp(Encoding.UTF8.GetByteCount(N.Target), BlockSize);
                Data += GetEaBlocks(N);
            }
            return FixedMetadataBlocks + 48 + Pages + Data + 2048;
        }

        private long LayoutMetadataAndData(int bmapPages)
        {
            SecAimBlock = BmapStartBlock + bmapPages;
            SecAitBlock = SecAimBlock + 2;
            FilesetImapBlock = SecAitBlock + 4;

            ExtentCount = (int)((NextIno + 31) / 32);
            IagCount = Math.Max(1, (NextIno + 4095) / 4096);
            ImapDataBlocks = 1 + IagCount;
            // A root-leaf inode map can describe one IAG per xad (16 max). Bigger
            // maps need an external xtree: leaf pages, one IAG per xad, with the
            // inline root pointing at the leaves.
            ImapLeafCount = (IagCount > XtRootMaxSlots - XtEntryStart)
                ? (IagCount + ImapXadsPerLeaf - 1) / ImapXadsPerLeaf
                : 0;
            ImapLeafStart = FilesetImapBlock + ImapDataBlocks;
            SecImapLeafStart = ImapLeafStart + ImapLeafCount;
            InodeExtentStart = SecImapLeafStart + ImapLeafCount;

            long Block = InodeExtentStart + ExtentCount * 4;
            foreach (var N in EnumerateNodes())
            {
                N.FirstPageBlock = 0;
                if (N.PageBlocks > 0)
                {
                    N.FirstPageBlock = (int)Block;
                    foreach (var P in N.DtPages)
                    {
                        P.Block = (int)Block;
                        Block++;
                    }
                }
            }

            DirPageStart = InodeExtentStart + ExtentCount * 4;
            FileDataStart = (int)Block;

            foreach (var N in EnumerateNodes())
            {
                if ((N.Type & Ifmt) == Ifreg)
                {
                    N.DataStart = (int)Block;
                    N.DataBlocks = DivUp(N.Content?.Length ?? 0, BlockSize);
                    Block += N.DataBlocks;
                }
                else if ((N.Type & Ifmt) == Iflnk)
                {
                    int Len = Encoding.UTF8.GetByteCount(N.Target ?? "");
                    if (Len >= FastSymlinkSize)
                    {
                        N.DataStart = (int)Block;
                        N.DataBlocks = DivUp(Len, BlockSize);
                        Block += N.DataBlocks;
                    }
                }
            }

            EaDataStart = (int)Block;
            foreach (var N in EnumerateNodes())
            {
                N.EaStart = (int)Block;
                N.EaBlocks = GetEaBlocks(N);
                Block += N.EaBlocks;
            }

            return Block;
        }

        private long ChooseTotalBlocks(long usedEnd)
        {
            const long MinBlocks = 16L * 1024 * 1024 / BlockSize; // 16 MiB
            long RequestedBlocks = (RequestedBytes > 0)
                ? ((RequestedBytes + BlockSize - 1) / BlockSize)
                : 0;

            long Needed = usedEnd + JfsLogBlocks + 64;
            if (RequestedBytes > 0)
            {
                long Minimum = Math.Max(MinBlocks, Needed);
                if (RequestedBlocks < Minimum)
                    throw new ArgumentException(
                        $"JFS: image size {RequestedBytes} is too small (minimum {Minimum * BlockSize} bytes)");
                return RequestedBlocks;
            }

            // Make an unrequested image a bit roomier (1 MiB of free space).
            return Math.Max(MinBlocks, usedEnd + 256 + JfsLogBlocks + 64);
        }

        private static int GetFsckWorkspaceBlocks(int aggregate)
        {
            int fsck = 52;
            for (int I = 0; I < 32; I++)
            {
                int pages = ((aggregate + fsck + 32767) / 32768) + 1 + 50;
                if (pages == fsck)
                    return fsck;
                fsck = pages;
            }
            return fsck;
        }

        private static int GetBmapPages(int aggregate)
        {
            if (aggregate <= 0)
                return 6;
            if (aggregate > (1 << 23))
                throw new ArgumentException("JFS: aggregate larger than 32 GiB is not supported by this builder");
            int ndmaps = ((aggregate + 8191) >> 13) + 1;
            int nl0 = (ndmaps + 1023) >> 10;
            if (nl0 > 1)
                throw new ArgumentException("JFS: aggregate too large for a single L0 dmapctl page");
            return ndmaps + nl0 + 2 + 1;
        }

        private static int DivUp(int Value, int Divisor) => (Value + Divisor - 1) / Divisor;

        private IEnumerable<Node> EnumerateNodes()
        {
            var Result = new List<Node>();
            Collect(Root, Result);
            return Result;
        }

        private static void Collect(Node N, List<Node> Result)
        {
            Result.Add(N);
            foreach (var C in N.Children)
                Collect(C, Result);
        }

        private int GetEaBlocks(Node N)
        {
            if (CanInlineEa(N))
                return 0;
            var Ea = BuildEaList(N);
            return (Ea == null) ? 0 : DivUp(Ea.Length, BlockSize);
        }

        private bool CanInlineEa(Node N)
        {
            if (N.IsDir)
                return false;
            var Ea = BuildEaList(N);
            if ((Ea == null) || (Ea.Length > InlineEaSize))
                return false;
            if (N.IsSymlink && (Encoding.UTF8.GetByteCount(N.Target ?? "") > 128))
                return false;
            return true;
        }

        // ---------------------------------------------------------------
        // Superblock / maps / journal
        // ---------------------------------------------------------------

        private void BuildSuperblocks(byte[] Image, int aggregate, int fsckLength, int logStart, BmapBuilder Bmap)
        {
            InodeStamp = NextRandom();
            var Sb = new byte[PageSize];
            PutAscii(Sb, 0, "JFS1");
            PutU32(Sb, 0x04, (uint)SuperblockVersion);
            PutU64(Sb, 0x08, (ulong)aggregate * 8);
            PutU32(Sb, 0x10, BlockSize);
            PutU16(Sb, 0x14, 12);
            PutU16(Sb, 0x16, 3);
            PutU32(Sb, 0x18, 512);
            PutU16(Sb, 0x1C, 9);
            PutU16(Sb, 0x1E, 0);
            PutU32(Sb, 0x20, (uint)Bmap.AgSize);
            PutU32(Sb, 0x24, JfsFlag);
            PutU32(Sb, 0x28, 0);
            PutU32(Sb, 0x2C, 0);
            PutPxd(Sb, 0x30, 4, SecAitBlock);
            PutPxd(Sb, 0x38, 2, SecAimBlock);
            PutU32(Sb, 0x40, 0);
            PutU32(Sb, 0x44, 0);
            PutPxd(Sb, 0x48, (uint)JfsLogBlocks, logStart);
            PutPxd(Sb, 0x50, (uint)fsckLength, aggregate);
            PutU32(Sb, 0x58, (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            PutU32(Sb, 0x5C, 0);
            PutU32(Sb, 0x60, 0);
            Sb[0x64] = 0;
            PutAscii(Sb, 0x65, "NyaFs");
            PutU64(Sb, 0x70, 0);
            PutPxd(Sb, 0x78, 0, 0);
            PutPxd(Sb, 0x80, 0, 0);
            FillRandom(Sb, 0x88, 16);
            PutAscii(Sb, 0x98, "NyaFs");
            Array.Clear(Sb, 0xA8, 16);

            Array.Copy(Sb, 0, Image, SuperblockOffset, PageSize);
            Array.Copy(Sb, 0, Image, 0xF000, PageSize);
        }

        private void BuildJournal(byte[] Image, int logStart)
        {
            int LogSuper = (logStart + 1) * BlockSize;
            PutU32(Image, LogSuper + 0x00, 0x87654321);
            PutU32(Image, LogSuper + 0x04, 1);
            PutU32(Image, LogSuper + 0x08, 0);
            PutU32(Image, LogSuper + 0x0C, JfsLogBlocks);
            PutU32(Image, LogSuper + 0x10, BlockSize);
            PutU32(Image, LogSuper + 0x14, 12);
            PutU32(Image, LogSuper + 0x18, JfsFlag);
            PutU32(Image, LogSuper + 0x1C, 1); // LOGREDONE
            PutU32(Image, LogSuper + 0x20, 0);
        }

        private void BuildAggregateInodeMaps(byte[] Image, int bmapPages)
        {
            BuildAggregateImap(Image, 9 * BlockSize, 11);
            BuildAggregateImap(Image, SecAimBlock * BlockSize, SecAitBlock);
        }

        private void BuildAggregateImap(byte[] Image, int AimOffset, int AitBlock)
        {
            // dinomap control page
            PutU32(Image, AimOffset + 0x00, 0xFFFFFFFF);
            PutU32(Image, AimOffset + 0x04, 1);
            PutU32(Image, AimOffset + 0x08, 32);
            PutU32(Image, AimOffset + 0x0C, 26);
            PutU32(Image, AimOffset + 0x10, 4);
            PutU32(Image, AimOffset + 0x14, 2);
            PutU32(Image, AimOffset + 0x18, 0);
            PutU32(Image, AimOffset + 0x1C, 0);
            // in_agctl[0]: IAG 0 is the head of both the free-inode and
            // free-extent IAG lists (it has both free inodes and free extents).
            PutU32(Image, AimOffset + 2048 + 0, 0);
            PutU32(Image, AimOffset + 2048 + 4, 0);
            PutU32(Image, AimOffset + 2048 + 8, 32);
            PutU32(Image, AimOffset + 2048 + 12, 26);
            for (int Ag = 1; Ag < 128; Ag++)
            {
                PutU32(Image, AimOffset + 2048 + Ag * 16 + 0, 0xFFFFFFFF);
                PutU32(Image, AimOffset + 2048 + Ag * 16 + 4, 0xFFFFFFFF);
                PutU32(Image, AimOffset + 2048 + Ag * 16 + 8, 0);
                PutU32(Image, AimOffset + 2048 + Ag * 16 + 12, 0);
            }

            // IAG 0
            int Iag = AimOffset + PageSize;
            PutU64(Image, Iag + 0x00, 0);
            PutU32(Image, Iag + 0x08, 0);
            PutU32(Image, Iag + 0x0C, 0xFFFFFFFF);
            PutU32(Image, Iag + 0x10, 0xFFFFFFFF);
            PutU32(Image, Iag + 0x14, 0xFFFFFFFF);
            PutU32(Image, Iag + 0x18, 0xFFFFFFFF);
            PutU32(Image, Iag + 0x1C, 0xFFFFFFFF);
            // inosmap: extent 0 backed with free inodes -> bit31=0
            PutU32(Image, Iag + 32 + 0, 0x7FFFFFFF);
            PutU32(Image, Iag + 32 + 4, 0xFFFFFFFF);
            PutU32(Image, Iag + 32 + 8, 0xFFFFFFFF);
            PutU32(Image, Iag + 32 + 12, 0xFFFFFFFF);
            // extsmap: extent 0 backed -> bit31=1
            PutU32(Image, Iag + 48 + 0, 0x80000000);
            PutU32(Image, Iag + 48 + 4, 0);
            PutU32(Image, Iag + 48 + 8, 0);
            PutU32(Image, Iag + 48 + 12, 0);
            PutU32(Image, Iag + 64, 26);
            PutU32(Image, Iag + 68, 127);
            PutPxd(Image, Iag + 3072, 4, AitBlock);

            uint Allocated = 0;
            for (int I = 0; I <= 4; I++)
                Allocated |= 1u << (31 - I);
            Allocated |= 1u << (31 - 16);
            PutU32(Image, Iag + 2048, Allocated);
            PutU32(Image, Iag + 2560, Allocated);
        }

        private void BuildAggregateInodes(byte[] Image, int bmapPages)
        {
            WriteAggregateAit(Image, AitBlock, 9, bmapPages, ImapLeafStart);
            WriteAggregateAit(Image, SecAitBlock, SecAimBlock, bmapPages, SecImapLeafStart);
        }

        private void WriteAggregateAit(byte[] Image, int AitBlock, int AimBlock, int bmapPages, int imapLeafStart)
        {
            int ImapBlocks = ImapDataBlocks + ImapLeafCount;
            WriteAggregateInode(Image, AitBlock, 1, AimBlock, 2, MetadataMode, 8192, imapLeafStart);
            WriteAggregateInode(Image, AitBlock, 2, 16, bmapPages, MetadataMode, bmapPages * BlockSize, imapLeafStart);
            WriteAggregateInode(Image, AitBlock, 3, 0, 0, MetadataMode, 0, imapLeafStart);
            WriteAggregateInode(Image, AitBlock, 4, 0, 0, Ifjournal | 0x00020000 | Ifreg, 0, imapLeafStart);
            WriteAggregateInode(Image, AitBlock, 16, FilesetImapBlock, ImapBlocks, MetadataMode,
                ImapDataBlocks * BlockSize, imapLeafStart);
        }

        private void WriteAggregateInode(byte[] Image, int AitBlock, uint Ino, int DataBlock, int DataBlocks,
            uint Mode, int Size, int imapLeafStart)
        {
            var B = new byte[DinodeSize];
            PutU32(B, 0x00, InodeStamp);
            PutU32(B, 0x04, 1);
            PutU32(B, 0x08, Ino);
            PutU32(B, 0x0C, 1);
            PutPxd(B, 0x10, 4, AitBlock);
            PutU64(B, 0x18, (ulong)Size);
            PutU64(B, 0x20, (ulong)Math.Max(0, DataBlocks));
            PutU32(B, 0x28, 1);
            PutU32(B, 0x34, Mode);
            uint Now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            PutU32(B, 0x38, Now); PutU32(B, 0x3C, 0);
            PutU32(B, 0x40, Now); PutU32(B, 0x44, 0);
            PutU32(B, 0x48, Now); PutU32(B, 0x4C, 0);
            PutU32(B, 0x50, Now); PutU32(B, 0x54, 0);
            if (Ino == FilesetInode)
                WriteImapXtroot(B, IagCount, DataBlock, imapLeafStart);
            else
                WriteXtroot(B, DataBlocks, DataBlock, 18);
            Array.Copy(B, 0, Image, (long)AitBlock * BlockSize + Ino * DinodeSize, DinodeSize);
        }

        private void BuildFilesetInodeMap(byte[] Image)
        {
            int Base = FilesetImapBlock * BlockSize;
            int Used = (int)NextIno;
            int Backed = ExtentCount * 32;
            int Free = Backed - Used;

            PutU32(Image, Base + 0x00, 0xFFFFFFFF);
            PutU32(Image, Base + 0x04, (uint)IagCount);
            PutU32(Image, Base + 0x08, (uint)Backed);
            PutU32(Image, Base + 0x0C, (uint)Free);
            PutU32(Image, Base + 0x10, 4);
            PutU32(Image, Base + 0x14, 2);
            PutU32(Image, Base + 2048 + 0, 0); // IAG 0 heads the inode/extent lists
            PutU32(Image, Base + 2048 + 4, 0);
            PutU32(Image, Base + 2048 + 8, (uint)Backed);
            PutU32(Image, Base + 2048 + 12, (uint)Free);
            for (int Ag = 1; Ag < 128; Ag++)
            {
                PutU32(Image, Base + 2048 + Ag * 16 + 0, 0xFFFFFFFF);
                PutU32(Image, Base + 2048 + Ag * 16 + 4, 0xFFFFFFFF);
                PutU32(Image, Base + 2048 + Ag * 16 + 8, 0);
                PutU32(Image, Base + 2048 + Ag * 16 + 12, 0);
            }

            var InoFreeIags = new List<int>();
            var ExtFreeIags = new List<int>();

            for (int IagNo = 0; IagNo < IagCount; IagNo++)
            {
                int Iag = Base + (IagNo + 1) * PageSize;
                int FirstIno = IagNo * 4096;
                PutU64(Image, Iag + 0x00, 0);
                PutU32(Image, Iag + 0x08, (uint)IagNo);
                PutU32(Image, Iag + 0x0C, 0xFFFFFFFF);
                PutU32(Image, Iag + 0x10, 0xFFFFFFFF);
                PutU32(Image, Iag + 0x14, 0xFFFFFFFF);
                PutU32(Image, Iag + 0x18, 0xFFFFFFFF);
                PutU32(Image, Iag + 0x1C, 0xFFFFFFFF);

                uint[] InosMap = new uint[4];
                uint[] ExtsMap = new uint[4];
                uint[] Wmap = new uint[128];
                uint[] Pmap = new uint[128];
                for (int I = 0; I < 4; I++)
                {
                    InosMap[I] = 0xFFFFFFFF;
                    ExtsMap[I] = 0;
                }

                int ExtentsForIag = Math.Min(128, Math.Max(0, ExtentCount - IagNo * 128));
                int UsedForIag = Math.Max(0, Math.Min(4096, Used - FirstIno));
                for (int E = 0; E < ExtentsForIag; E++)
                {
                    int Ext = IagNo * 128 + E;
                    int ExtFirstIno = Ext * 32;
                    int ExtUsed = Math.Max(0, Math.Min(32, Used - ExtFirstIno));
                    uint Bits = 0;
                    for (int J = 0; J < ExtUsed; J++)
                        Bits |= 1u << (31 - J);
                    Wmap[E] = Bits;
                    Pmap[E] = Bits;

                    ExtsMap[E >> 5] |= 1u << (31 - (E & 31));
                    if (ExtUsed >= 32)
                        InosMap[E >> 5] |= 1u << (31 - (E & 31));
                    else
                        InosMap[E >> 5] &= ~(1u << (31 - (E & 31)));

                    int ExtBlock = InodeExtentStart + Ext * 4;
                    PutPxd(Image, Iag + 3072 + E * 8, 4, ExtBlock);
                }

                for (int I = 0; I < 4; I++)
                {
                    PutU32(Image, Iag + 32 + I * 4, InosMap[I]);
                    PutU32(Image, Iag + 48 + I * 4, ExtsMap[I]);
                }
                for (int I = 0; I < 128; I++)
                {
                    PutU32(Image, Iag + 2048 + I * 4, Wmap[I]);
                    PutU32(Image, Iag + 2560 + I * 4, Pmap[I]);
                }

                int IagFree = Math.Max(0, Math.Min(4096, Backed - FirstIno)) - UsedForIag;
                int FreeExts = Math.Max(0, 128 - ExtentsForIag);
                PutU32(Image, Iag + 64, (uint)IagFree);
                PutU32(Image, Iag + 68, (uint)FreeExts);

                if (IagFree > 0)
                    InoFreeIags.Add(IagNo);
                if (FreeExts > 0)
                    ExtFreeIags.Add(IagNo);
            }

            LinkIagList(Image, Base, InoFreeIags, 0x0C, 0x10);
            LinkIagList(Image, Base, ExtFreeIags, 0x14, 0x18);
            PutU32(Image, Base + 2048 + 0, InoFreeIags.Count > 0
                ? (uint)InoFreeIags[0] : 0xFFFFFFFF);
            PutU32(Image, Base + 2048 + 4, ExtFreeIags.Count > 0
                ? (uint)ExtFreeIags[0] : 0xFFFFFFFF);
        }

        private static void LinkIagList(byte[] Image, int Base, List<int> Iags, int FwdOffset, int BackOffset)
        {
            for (int I = 0; I < Iags.Count; I++)
            {
                int Iag = Base + (Iags[I] + 1) * PageSize;
                int Fwd = (I + 1 < Iags.Count) ? Iags[I + 1] : -1;
                int Back = (I > 0) ? Iags[I - 1] : -1;
                PutU32(Image, Iag + FwdOffset, (uint)Fwd);
                PutU32(Image, Iag + BackOffset, (uint)Back);
            }
        }

        // ---------------------------------------------------------------
        // Inodes
        // ---------------------------------------------------------------

        private void WriteAllInodes(byte[] Image)
        {
            for (uint Ino = 0; Ino < (uint)NextIno; Ino++)
            {
                byte[] Data;
                if (Ino == RootInode)
                    Data = BuildDirectoryInode(Root);
                else if ((Ino == 0) || (Ino == 1) || (Ino == AclInode))
                    Data = BuildMetadataInode(Ino, 0);
                else
                {
                    var N = FindNodeByIno(Ino);
                    if (N == null)
                        Data = new byte[DinodeSize];
                    else if (N.IsDir)
                        Data = BuildDirectoryInode(N);
                    else if (N.IsSymlink)
                        Data = BuildSymlinkInode(N);
                    else if ((N.Type & Ifmt) == Ifreg)
                        Data = BuildFileInode(N);
                    else
                        Data = BuildSpecialInode(N);
                }

                int Extent = (int)(Ino / 32);
                int InExtent = (int)(Ino % 32);
                int Block = InodeExtentStart + Extent * 4 + (InExtent >> 3);
                int Slot = (int)(InExtent & 7);
                Array.Copy(Data, 0, Image, (long)Block * BlockSize + Slot * DinodeSize, DinodeSize);
            }
        }

        private Node FindNodeByIno(uint Ino) =>
            NodeByIno.TryGetValue(Ino, out var N) ? N : null;

        private byte[] BuildMetadataInode(uint Ino, uint Size)
        {
            var B = NewInode(Ino, MetadataMode, 0, 0, Size, 0, 1);
            WriteXtroot(B, 0, 0, 18);
            return B;
        }

        private byte[] BuildDirectoryInode(Node N)
        {
            int Nlink = 2;
            foreach (var C in N.Children)
                if (C.IsDir)
                    Nlink++;
            uint Mode = Ifdir | N.Mode;
            if (N == Root)
                Mode |= Ifjournal;
            var B = NewInode(N.Ino, Mode, N.Uid, N.Gid, 256, N.PageBlocks + N.EaBlocks, (uint)Nlink);
            WriteDtroot(B, N);
            WriteEa(B, N);
            ApplyTimes(B, N);
            return B;
        }

        private byte[] BuildSpecialInode(Node N)
        {
            uint Mode = N.Type | N.Mode;
            if (!CanInlineEa(N))
                Mode |= InlineEaBit;
            var B = NewInode(N.Ino, Mode, N.Uid, N.Gid, 0, N.EaBlocks, (uint)(1 + N.ExtraLinkCount));
            if (((N.Type & Ifmt) == Ifchr) || ((N.Type & Ifmt) == Ifblk))
                PutU32(B, InlineDataOffset, N.Rdev);
            WriteEa(B, N);
            ApplyTimes(B, N);
            return B;
        }

        private byte[] BuildSymlinkInode(Node N)
        {
            var Target = Encoding.UTF8.GetBytes(N.Target ?? "");
            bool InlineEa = CanInlineEa(N);
            if (Target.Length < FastSymlinkSize)
            {
                uint Mode = Iflnk | N.Mode;
                if ((Target.Length <= 128) && !InlineEa)
                    Mode |= InlineEaBit;
                var B = NewInode(N.Ino, Mode, N.Uid, N.Gid, (ulong)Target.Length, N.EaBlocks,
                    (uint)(1 + N.ExtraLinkCount));
                Array.Copy(Target, 0, B, InlineDataOffset, Target.Length);
                WriteEa(B, N);
                ApplyTimes(B, N);
                return B;
            }

            uint XMode = Iflnk | N.Mode;
            if (!InlineEa)
                XMode |= InlineEaBit;
            var R = NewInode(N.Ino, XMode, N.Uid, N.Gid, (ulong)Target.Length, N.DataBlocks + N.EaBlocks,
                (uint)(1 + N.ExtraLinkCount));
            WriteXtroot(R, N.DataBlocks, N.DataStart);
            WriteEa(R, N);
            ApplyTimes(R, N);
            return R;
        }

        private byte[] BuildFileInode(Node N)
        {
            int Length = N.Content?.Length ?? 0;
            uint Mode = Ifreg | N.Mode;
            bool InlineEa = CanInlineEa(N);
            if (!InlineEa)
                Mode |= InlineEaBit;

            int DataBlocks = DivUp(Length, BlockSize);
            var B = NewInode(N.Ino, Mode, N.Uid, N.Gid, (ulong)Length,
                DataBlocks + N.EaBlocks, (uint)(1 + N.ExtraLinkCount));
            if (Length > 0)
                WriteXtroot(B, DataBlocks, N.DataStart);
            WriteEa(B, N);
            ApplyTimes(B, N);
            return B;
        }

        /// <summary>
        /// JFS timestamps: di_atime 0x38, di_ctime 0x40, di_mtime 0x48, di_otime 0x50
        /// (each one is a 32-bit seconds field followed by a 32-bit nanoseconds field).
        /// </summary>
        private static void ApplyTimes(byte[] B, Node N)
        {
            if (!NyaFs.Filesystem.Universal.Helper.FsHelper.HasTimestamp(N.Modified))
                return;

            uint Modified = (uint)NyaFs.Filesystem.Universal.Helper.FsHelper.ToUnixSeconds(N.Modified);
            uint Created = NyaFs.Filesystem.Universal.Helper.FsHelper.HasTimestamp(N.Created)
                ? (uint)NyaFs.Filesystem.Universal.Helper.FsHelper.ToUnixSeconds(N.Created)
                : Modified;

            PutU32(B, 0x38, Modified);   // di_atime
            PutU32(B, 0x40, Modified);   // di_ctime
            PutU32(B, 0x48, Modified);   // di_mtime
            PutU32(B, 0x50, Created);    // di_otime (creation)
        }

        private byte[] NewInode(uint Ino, uint Mode, uint Uid, uint Gid, ulong Size, int Nblocks, uint Nlink)
        {            var B = new byte[DinodeSize];
            int Extent = (int)(Ino / 32);
            int Block = InodeExtentStart + Extent * 4;
            PutU32(B, 0x00, InodeStamp);
            PutU32(B, 0x04, 16);
            PutU32(B, 0x08, Ino);
            PutU32(B, 0x0C, 1);
            PutPxd(B, 0x10, 4, Block);
            PutU64(B, 0x18, Size);
            PutU64(B, 0x20, (ulong)Math.Max(0, Nblocks));
            PutU32(B, 0x28, Nlink);
            PutU32(B, 0x2C, Uid);
            PutU32(B, 0x30, Gid);
            PutU32(B, 0x34, Mode);
            uint Now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            PutU32(B, 0x38, Now); PutU32(B, 0x3C, 0);
            PutU32(B, 0x40, Now); PutU32(B, 0x44, 0);
            PutU32(B, 0x48, Now); PutU32(B, 0x4C, 0);
            PutU32(B, 0x50, Now); PutU32(B, 0x54, 0);
            PutU32(B, 0x78, 0);
            PutU32(B, 0x7C, 0);
            return B;
        }

        private void WriteImapXtroot(byte[] Inode, int Iags, int Base, int LeafStart)
        {
            int Root = BtreeRootOffset;
            if (ImapLeafCount == 0)
            {
                if (Iags > XtRootMaxSlots - XtEntryStart)
                    throw new ArgumentException("JFS: inode map needs an external xtree");

                Inode[Root + 16] = 0x83; // DXD_INDEX | BT_ROOT | BT_LEAF
                PutU16(Inode, Root + 18, XtEntryStart + Iags);
                PutU16(Inode, Root + 20, XtRootMaxSlots);
                PutPxd(Inode, Root + 24, 0, 0);

                // Control page and IAG 0 are read as one contiguous two-block extent;
                // every other IAG is one more extent.  jfs_fsck and the kernel walk
                // the map one xad per IAG page (the first one also covers the
                // control page).
                WriteXad(Inode, Root + 32, 0, 2, Base);
                for (int I = 1; I < Iags; I++)
                    WriteXad(Inode, Root + 32 + I * 16, I + 1, 1, Base + 1 + I);
                return;
            }

            if (ImapLeafCount > XtRootMaxSlots - XtEntryStart)
                throw new ArgumentException("JFS: inode map xtree is too deep");

            Inode[Root + 16] = 0x85; // DXD_INDEX | BT_ROOT | BT_INTERNAL
            PutU16(Inode, Root + 18, XtEntryStart + ImapLeafCount);
            PutU16(Inode, Root + 20, XtRootMaxSlots);
            PutPxd(Inode, Root + 24, 0, 0);

            for (int L = 0; L < ImapLeafCount; L++)
            {
                int FirstXad = L * ImapXadsPerLeaf;
                long Logical = (FirstXad == 0) ? 0 : FirstXad + 1;
                WriteXad(Inode, Root + 32 + L * 16, Logical, 1, LeafStart + L);
            }
        }

        private void BuildImapLeaves(byte[] Image)
        {
            WriteImapLeafSet(Image, ImapLeafStart);
            WriteImapLeafSet(Image, SecImapLeafStart);
        }

        private void WriteImapLeafSet(byte[] Image, int LeafStart)
        {
            for (int L = 0; L < ImapLeafCount; L++)
            {
                int Block = LeafStart + L;
                int First = L * ImapXadsPerLeaf;
                int Count = Math.Min(ImapXadsPerLeaf, IagCount - First);
                var B = new byte[PageSize];

                B[16] = 0x02; // BT_LEAF
                PutU16(B, 18, XtEntryStart + Count);
                PutU16(B, 20, XtPageMaxSlots);
                PutPxd(B, 24, 1, Block);
                PutU64(B, 0, (ulong)((L + 1 < ImapLeafCount) ? LeafStart + L + 1 : 0));
                PutU64(B, 8, (ulong)((L > 0) ? LeafStart + L - 1 : 0));

                for (int K = 0; K < Count; K++)
                {
                    int J = First + K;
                    long Logical = (J == 0) ? 0 : J + 1;
                    uint Len = (J == 0) ? 2u : 1u;
                    long Addr = (J == 0) ? FilesetImapBlock : FilesetImapBlock + 1 + J;
                    WriteXad(B, 32 + K * 16, Logical, Len, Addr);
                }

                Array.Copy(B, 0, Image, (long)Block * BlockSize, PageSize);
            }
        }

        private static void WriteXad(byte[] B, int Off, long Logical, uint Length, long Address)
        {
            B[Off] = 0;
            B[Off + 1] = 0;
            B[Off + 2] = 0;
            B[Off + 3] = (byte)(Logical >> 32);
            PutU32(B, Off + 4, (uint)Logical);
            PutPxd(B, Off + 8, Length, Address);
        }

        private void WriteXtroot(byte[] Inode, int Blocks, int Address, int MaxEntry = XtRootInitSlots)
        {
            int Base = BtreeRootOffset;
            Inode[Base + 16] = 0x83;
            PutU16(Inode, Base + 18, Blocks > 0 ? 3 : 2);
            PutU16(Inode, Base + 20, MaxEntry);
            PutPxd(Inode, Base + 24, 0, 0);
            if (Blocks <= 0)
                return;

            int Xad = Base + 32;
            Inode[Xad] = 0;
            Inode[Xad + 3] = 0;
            PutU32(Inode, Xad + 4, 0);
            PutPxd(Inode, Xad + 8, (uint)Blocks, Address);
        }

        private void WriteEa(byte[] Inode, Node N)
        {
            var Ea = BuildEaList(N);
            if (Ea == null)
                return;

            if (CanInlineEa(N))
            {
                Inode[0x68] = 0x40; // DXD_INLINE
                PutU32(Inode, 0x6C, (uint)Ea.Length);
                PutPxd(Inode, 0x70, 0, 0);
                Array.Copy(Ea, 0, Inode, InlineEaOffset, Ea.Length);
            }
            else
            {
                Inode[0x68] = 0x20; // DXD_EXTENT
                PutU32(Inode, 0x6C, (uint)Ea.Length);
                PutPxd(Inode, 0x70, (uint)N.EaBlocks, N.EaStart);
            }
        }

        private byte[] BuildEaList(Node N)
        {
            if ((N.Xattrs == null) || (N.Xattrs.Count == 0))
                return null;

            var Names = new List<string>(N.Xattrs.Keys);
            Names.Sort(StringComparer.Ordinal);

            var Body = new List<byte>();
            foreach (var Name in Names)
            {
                string DiskName = Name;
                if (!IsKnownNamespace(Name))
                    DiskName = "os2." + Name;

                var Nb = Encoding.ASCII.GetBytes(DiskName);
                if ((Nb.Length > 255) || (Nb.Length == 0))
                    continue;
                var Value = N.Xattrs[Name] ?? Array.Empty<byte>();
                if (Value.Length > 65535)
                    throw new ArgumentException($"JFS: xattr value too large for '{Name}'");

                Body.Add(0); // flag
                Body.Add((byte)Nb.Length);
                Body.Add((byte)(Value.Length & 0xFF));
                Body.Add((byte)(Value.Length >> 8));
                Body.AddRange(Nb);
                Body.Add(0);
                Body.AddRange(Value);
            }

            if (Body.Count == 0)
                return null;

            var Result = new byte[4 + Body.Count];
            PutU32(Result, 0, (uint)Result.Length);
            Body.CopyTo(Result, 4);
            if (Result.Length > 65535)
                throw new ArgumentException("JFS: extended attribute list too large");
            return Result;
        }

        private static bool IsKnownNamespace(string Name) =>
            Name.StartsWith("system.", StringComparison.Ordinal) ||
            Name.StartsWith("user.", StringComparison.Ordinal) ||
            Name.StartsWith("security.", StringComparison.Ordinal) ||
            Name.StartsWith("trusted.", StringComparison.Ordinal);

        // ---------------------------------------------------------------
        // Directory dtree
        // ---------------------------------------------------------------

        private void BuildDirectoryLayouts()
        {
            foreach (var N in EnumerateNodes())
            {
                N.DtPages.Clear();
                N.InlineDt = true;
                N.DtRoot = null;
                if (!N.IsDir)
                    continue;

                var Entries = new List<DtEntry>();
                foreach (var C in N.Children)
                    Entries.Add(new DtEntry { Name = C.Name, Inode = C.Ino });
                foreach (var L in N.ExtraEntries)
                    Entries.Add(new DtEntry { Name = L.Name, Inode = L.Target.Ino });
                Entries.Sort((A, B) => String.CompareOrdinal(A.Name, B.Name));

                int Slots = 0;
                foreach (var E in Entries)
                    Slots += LeafSlots(E.Name);

                if (Slots <= DtRootMaxSlots - 1)
                {
                    N.InlineDt = true;
                    N.DtRoot = new DtRootInfo
                    {
                        Leaf = true,
                        Count = Entries.Count,
                        Entries = Entries.ToArray()
                    };
                    for (int I = 0; I < Entries.Count; I++)
                        N.DtRoot.Slots[I] = I + 1;
                    continue;
                }

                N.InlineDt = false;
                BuildExternalDtree(N, Entries);
            }
        }

        private void BuildExternalDtree(Node Dir, List<DtEntry> Entries)
        {
            var Leaves = new List<DtPage>();
            var Current = new DtPage { Leaf = true };
            int UsedSlots = 0;
            foreach (var E in Entries)
            {
                int Need = LeafSlots(E.Name);
                if ((Current.Entries.Count > 0) &&
                    (UsedSlots + Need > DtPageMaxSlots - 1 - DtPageStblSlots))
                {
                    Leaves.Add(Current);
                    Current = new DtPage { Leaf = true };
                    UsedSlots = 0;
                }
                Current.Entries.Add(E);
                UsedSlots += Need;
                Current.Key = E.Name;
            }
            if (Current.Entries.Count > 0)
                Leaves.Add(Current);

            var Levels = new List<List<DtPage>>();
            Levels.Add(Leaves);
            var Below = Leaves;
            while (Below.Count > 1)
            {
                var Parents = new List<DtPage>();
                var Parent = new DtPage { Leaf = false };
                int Used = 0;
                // Internal entry keys are separators: the key of an entry is the
                // largest key of the *previous* child in the whole level, so the
                // separator sequence continues across page boundaries. Only the
                // leftmost entry of the level has an empty key.
                string PreviousKey = "";
                foreach (var Child in Below)
                {
                    string Key = PreviousKey;
                    int Need = InternalSlots(Key);
                    if ((Parent.Entries.Count > 0) &&
                        (Used + Need > DtPageMaxSlots - 1 - DtPageStblSlots))
                    {
                        Parents.Add(Parent);
                        Parent = new DtPage { Leaf = false };
                        Used = 0;
                        Need = InternalSlots(Key);
                    }
                    Parent.Entries.Add(new DtEntry { Name = Key, Child = Child });
                    Parent.Key = Child.Key;
                    Used += Need;
                    PreviousKey = Child.Key;
                }
                if (Parent.Entries.Count > 0)
                    Parents.Add(Parent);

                int RootSlots = 0;
                for (int I = 0; I < Parents.Count; I++)
                    RootSlots += InternalSlots((I == 0) ? "" : Parents[I - 1].Key);

                if ((Parents.Count <= DtRootMaxSlots - 1) &&
                    (RootSlots <= DtRootMaxSlots - 1))
                {
                    // Next level is pointed to by the inline root, so stop here.
                    Levels.Add(Parents);
                    Below = Parents;
                    break;
                }

                Levels.Add(Parents);
                Below = Parents;
            }

            // Flatten in level order for stable block assignment.
            foreach (var Level in Levels)
            {
                int Group = 0;
                foreach (var P in Level)
                {
                    P.Level = Levels.IndexOf(Level);
                    P.GroupIndex = Group;
                    Dir.DtPages.Add(P);
                }
                Group++;
            }

            // Link siblings within each level.
            for (int L = 0; L < Levels.Count; L++)
            {
                var Level = Levels[L];
                for (int I = 0; I < Level.Count; I++)
                {
                    Level[I].Siblings = Level.ToArray();
                }
            }

            var RootEntries = Below;
            Dir.DtRoot = new DtRootInfo
            {
                Leaf = false,
                Count = RootEntries.Count,
                Entries = new DtEntry[RootEntries.Count]
            };
            int Slot = DtEntryStart;
            for (int I = 0; I < RootEntries.Count; I++)
            {
                string Key = (I == 0) ? "" : RootEntries[I - 1].Key;
                Dir.DtRoot.Slots[I] = Slot;
                Dir.DtRoot.Entries[I] = new DtEntry { Name = Key, Child = RootEntries[I] };
                Slot += InternalSlots(Key);
            }
        }

        private static int LeafSlots(string Name) =>
            (Name.Length + 16) / NameCharsPerSlot;

        private static int InternalSlots(string Name) =>
            (Name.Length + 18) / NameCharsPerSlot;

        private void WriteDtroot(byte[] Inode, Node N)
        {
            int Root = BtreeRootOffset;
            var Info = N.DtRoot;
            if (Info == null)
                return;

            Inode[Root + 16] = (byte)(0x80 | 0x01 | (Info.Leaf ? 0x02 : 0x04));
            Inode[Root + 17] = (byte)Info.Count;
            int UsedSlots = 0;
            for (int I = 0; I < Info.Count; I++)
                UsedSlots += Info.Leaf ? LeafSlots(Info.Entries[I].Name) : InternalSlots(Info.Entries[I].Name);
            int Free = (DtRootMaxSlots - 1) - UsedSlots;
            Inode[Root + 18] = (byte)Free;
            Inode[Root + 19] = (byte)(Free > 0 ? UsedSlots + 1 : 0xFF);
            PutU32(Inode, Root + 20, N.Parent?.Ino ?? RootInode);
            for (int I = 0; I < Info.Count; I++)
                Inode[Root + 24 + I] = (byte)Info.Slots[I];

            for (int I = 0; I < Info.Count; I++)
            {
                var E = Info.Entries[I];
                int Slot = Info.Slots[I];
                if (Info.Leaf)
                    WriteLeafEntry(Inode, Root, Slot, E.Inode, E.Name);
                else
                    WriteInternalEntry(Inode, Root, Slot, E.Child.Block, E.Name);
            }

            WriteFreeList(Inode, Root, DtRootMaxSlots, UsedSlots + 1);
        }

        private void WriteDirectoryPages(byte[] Image)
        {
            foreach (var N in EnumerateNodes())
            {
                if (N.DtPages.Count == 0)
                    continue;
                for (int I = 0; I < N.DtPages.Count; I++)
                {
                    var P = N.DtPages[I];
                    var Body = P.Leaf ? BuildLeafPage(P) : BuildInternalPage(P);
                    Array.Copy(Body, 0, Image, (long)P.Block * BlockSize, PageSize);
                }
            }
        }

        private byte[] BuildLeafPage(DtPage Page)
        {
            var B = new byte[PageSize];
            int Count = Page.Entries.Count;
            int StblIndex = DtPageMaxSlots - DtPageStblSlots;
            int Used = 0;
            int Slot = DtEntryStart;
            for (int I = 0; I < Count; I++)
            {
                var E = Page.Entries[I];
                int Need = LeafSlots(E.Name);
                E.Slot = Slot;
                WriteLeafEntry(B, 0, Slot, E.Inode, E.Name);
                Slot += Need;
                Used += Need;
            }

            B[16] = (byte)(0x02 | LeftRight(Page));
            B[17] = (byte)Count;
            B[20] = DtPageMaxSlots;
            B[21] = (byte)StblIndex;
            PutPxd(B, 24, 1, Page.Block);
            PutU64(B, 0, NextSibling(Page, true));
            PutU64(B, 8, NextSibling(Page, false));

            for (int I = 0; I < Count; I++)
                B[StblIndex * DtSlotSize + I] = (byte)Page.Entries[I].Slot;

            WriteFreeList(B, 0, StblIndex, Used + 1);
            return B;
        }

        private byte[] BuildInternalPage(DtPage Page)
        {
            var B = new byte[PageSize];
            int Count = Page.Entries.Count;
            int StblIndex = DtPageMaxSlots - DtPageStblSlots;
            int Used = 0;
            int Slot = DtEntryStart;
            for (int I = 0; I < Count; I++)
            {
                var E = Page.Entries[I];
                int Need = InternalSlots(E.Name);
                E.Slot = Slot;
                WriteInternalEntry(B, 0, Slot, E.Child.Block, E.Name);
                Slot += Need;
                Used += Need;
            }

            B[16] = (byte)(0x04 | LeftRight(Page));
            B[17] = (byte)Count;
            B[20] = DtPageMaxSlots;
            B[21] = (byte)StblIndex;
            PutPxd(B, 24, 1, Page.Block);
            PutU64(B, 0, NextSibling(Page, true));
            PutU64(B, 8, NextSibling(Page, false));

            for (int I = 0; I < Count; I++)
                B[StblIndex * DtSlotSize + I] = (byte)Page.Entries[I].Slot;

            WriteFreeList(B, 0, StblIndex, Used + 1);
            return B;
        }

        private byte LeftRight(DtPage Page)
        {
            if (Page.Siblings == null)
                return 0;
            int Index = Array.IndexOf(Page.Siblings, Page);
            int Flags = 0;
            if (Index <= 0)
                Flags |= 0x20; // leftmost
            if (Index >= Page.Siblings.Length - 1)
                Flags |= 0x10; // rightmost
            return (byte)Flags;
        }

        private ulong NextSibling(DtPage Page, bool Next)
        {
            if (Page.Siblings == null)
                return 0;
            int Index = Array.IndexOf(Page.Siblings, Page);
            int Target = Next ? Index + 1 : Index - 1;
            if ((Target < 0) || (Target >= Page.Siblings.Length))
                return 0;
            return (ulong)Page.Siblings[Target].Block;
        }

        private static void WriteLeafEntry(byte[] Buffer, int Base, int SlotIndex, uint Inode, string Name)
        {
            int Offset = Base + SlotIndex * DtSlotSize;
            PutU32(Buffer, Offset, Inode);
            Buffer[Offset + 4] = 0xFF; // next terminator
            Buffer[Offset + 5] = (byte)Name.Length;
            int Chars = Math.Min(Name.Length, LeafNameChars);
            for (int I = 0; I < Chars; I++)
                PutU16(Buffer, Offset + 6 + I * 2, Name[I]);

            int Remain = Name.Length - Chars;
            int NextSlot = -1;
            int Slot = SlotIndex + 1;
            int Pos = Chars;
            while (Remain > 0)
            {
                int Take = Math.Min(Remain, NameCharsPerSlot);
                int S = Slot++;
                if (NextSlot < 0)
                    Buffer[Offset + 4] = (byte)S;
                else
                    Buffer[Base + NextSlot * DtSlotSize] = (byte)S;

                Buffer[Base + S * DtSlotSize + 1] = 1;
                for (int I = 0; I < Take; I++)
                    PutU16(Buffer, Base + S * DtSlotSize + 2 + I * 2, Name[Pos + I]);
                NextSlot = S;
                Pos += Take;
                Remain -= Take;
            }
            if (NextSlot >= 0)
                Buffer[Base + NextSlot * DtSlotSize] = 0xFF;
        }

        private static void WriteInternalEntry(byte[] Buffer, int Base, int SlotIndex, int ChildBlock, string Name)
        {
            int Offset = Base + SlotIndex * DtSlotSize;
            PutPxd(Buffer, Offset, 1, ChildBlock);
            Buffer[Offset + 8] = 0xFF;
            Buffer[Offset + 9] = (byte)Name.Length;
            int Chars = Math.Min(Name.Length, InternalNameChars);
            for (int I = 0; I < Chars; I++)
                PutU16(Buffer, Offset + 10 + I * 2, Name[I]);

            int Remain = Name.Length - Chars;
            int NextSlot = -1;
            int Slot = SlotIndex + 1;
            int Pos = Chars;
            while (Remain > 0)
            {
                int Take = Math.Min(Remain, NameCharsPerSlot);
                int S = Slot++;
                if (NextSlot < 0)
                    Buffer[Offset + 8] = (byte)S;
                else
                    Buffer[Base + NextSlot * DtSlotSize] = (byte)S;

                Buffer[Base + S * DtSlotSize + 1] = 1;
                for (int I = 0; I < Take; I++)
                    PutU16(Buffer, Base + S * DtSlotSize + 2 + I * 2, Name[Pos + I]);
                NextSlot = S;
                Pos += Take;
                Remain -= Take;
            }
            if (NextSlot >= 0)
                Buffer[Base + NextSlot * DtSlotSize] = 0xFF;
        }

        private static void WriteFreeList(byte[] Buffer, int Base, int MaxSlots, int FirstFree)
        {
            int Free = MaxSlots - FirstFree;
            if (Free <= 0)
            {
                Buffer[Base + 18] = 0;
                Buffer[Base + 19] = 0xFF;
                return;
            }

            Buffer[Base + 18] = (byte)Free;
            Buffer[Base + 19] = (byte)FirstFree;
            for (int S = FirstFree; S < MaxSlots; S++)
            {
                int Next = (S + 1 < MaxSlots) ? S + 1 : -1;
                Buffer[Base + S * DtSlotSize] = (byte)Next;
                Buffer[Base + S * DtSlotSize + 1] = 1;
            }
        }

        // ---------------------------------------------------------------
        // File data / extents
        // ---------------------------------------------------------------

        private void WriteFileData(byte[] Image)
        {
            foreach (var N in EnumerateNodes())
            {
                byte[] Data = N.Content;
                if ((N.Type & Ifmt) == Iflnk)
                {
                    var T = Encoding.UTF8.GetBytes(N.Target ?? "");
                    if (T.Length >= FastSymlinkSize)
                        Data = T;
                    else
                        continue;
                }
                if ((Data == null) || (Data.Length == 0))
                    continue;

                Array.Copy(Data, 0, Image, (long)N.DataStart * BlockSize, Data.Length);
            }
        }

        private void WriteExtents(byte[] Image)
        {
            foreach (var N in EnumerateNodes())
            {
                var Ea = BuildEaList(N);
                if ((Ea == null) || CanInlineEa(N))
                    continue;
                Array.Copy(Ea, 0, Image, (long)N.EaStart * BlockSize, Ea.Length);
            }
        }

        // ---------------------------------------------------------------
        // Binary helpers
        // ---------------------------------------------------------------

        private static void PutAscii(byte[] B, int Off, string S)
        {
            for (int I = 0; (I < S.Length) && (Off + I < B.Length); I++)
                B[Off + I] = (byte)S[I];
        }

        private static void PutU16(byte[] B, int Off, int V)
        {
            B[Off] = (byte)V;
            B[Off + 1] = (byte)(V >> 8);
        }

        private static void PutU32(byte[] B, int Off, uint V)
        {
            B[Off] = (byte)V;
            B[Off + 1] = (byte)(V >> 8);
            B[Off + 2] = (byte)(V >> 16);
            B[Off + 3] = (byte)(V >> 24);
        }

        private static void PutU64(byte[] B, int Off, ulong V)
        {
            PutU32(B, Off, (uint)V);
            PutU32(B, Off + 4, (uint)(V >> 32));
        }

        private static void PutPxd(byte[] B, int Off, uint Length, long Address)
        {
            uint LenAddr = (Length & 0xFFFFFF) | ((uint)((Address >> 32) & 0xFF) << 24);
            PutU32(B, Off, LenAddr);
            PutU32(B, Off + 4, (uint)Address);
        }

        private static uint NextRandom()
        {
            lock (Rng) return (uint)Rng.Next();
        }

        private static void FillRandom(byte[] B, int Off, int Count)
        {
            var R = new byte[Count];
            lock (Rng) Rng.NextBytes(R);
            Array.Copy(R, 0, B, Off, Count);
        }

        // ---------------------------------------------------------------
        // Block allocation map
        // ---------------------------------------------------------------

        private sealed class BmapBuilder
        {
            public readonly int Aggregate;
            public readonly int UsedEnd;
            public readonly int Pages;
            public readonly int AgSize;
            public readonly int AgL2Size;
            public readonly int NumAg;
            private readonly int Dmaps;
            private readonly int L0Pages;
            

            public BmapBuilder(int Aggregate, int UsedEnd, int Pages)
            {
                this.Aggregate = Aggregate;
                this.UsedEnd = UsedEnd;
                this.Pages = Pages;
                AgL2Size = GetAgL2Size(Aggregate);
                AgSize = 1 << AgL2Size;
                NumAg = (Aggregate + AgSize - 1) / AgSize;
                Dmaps = ((Aggregate + 8191) >> 13) + 1;
                L0Pages = (Dmaps + 1023) >> 10;
            }

            public void BuildInto(byte[] Image, int StartBlock)
            {
                var DmapRoots = new sbyte[Dmaps];
                for (int D = 0; D < Dmaps; D++)
                {
                    int Start = D * 8192;
                    int Count = Math.Min(8192, Math.Max(0, Aggregate - Start));
                    DmapRoots[D] = BuildDmap(Image, (StartBlock + 4 + D) * BlockSize, Start, Count);
                }

                // L0 dmapctl page (one page is enough for the supported range).
                var Leaves = new sbyte[1365];
                for (int I = 0; I < Leaves.Length; I++)
                    Leaves[I] = -1;
                int LeafIndex = 341;
                for (int D = 0; D < Dmaps; D++)
                    Leaves[LeafIndex + D] = DmapRoots[D];
                sbyte TreeMax = AdjTree(Leaves, 10, 13);

                int L0 = (StartBlock + 3) * BlockSize;
                PutU32(Image, L0 + 0, 1024);
                PutU32(Image, L0 + 4, 10);
                PutU32(Image, L0 + 8, 341);
                PutU32(Image, L0 + 12, 5);
                Image[L0 + 16] = (byte)(sbyte)13;
                for (int I = 0; I < 1365; I++)
                    Image[L0 + 17 + I] = (byte)Leaves[I];

                int Free = Aggregate - UsedEnd;
                if (Free < 0) Free = 0;

                int MaxAg = Math.Max(0, (UsedEnd - 1) / AgSize);
                if (MaxAg >= NumAg) MaxAg = NumAg - 1;

                int Control = StartBlock * BlockSize;
                PutU64(Image, Control + 0, (ulong)Aggregate);
                PutU64(Image, Control + 8, (ulong)Free);
                PutU32(Image, Control + 16, 0);
                PutU32(Image, Control + 20, (uint)NumAg);
                PutU32(Image, Control + 24, 0);
                PutU32(Image, Control + 28, (uint)MaxAg);
                PutU32(Image, Control + 32, 0);
                PutU32(Image, Control + 36, 0);
                PutU32(Image, Control + 40, 0);
                PutU32(Image, Control + 44, 1);
                PutU32(Image, Control + 48, 341);
                PutU32(Image, Control + 52, (uint)AgL2Size);
                for (int A = 0; A < NumAg; A++)
                {
                    long Start = (long)A * AgSize;
                    long End = Math.Min((long)Aggregate, Start + AgSize);
                    long FreeInAg = Math.Max(0, End - Math.Max(Start, UsedEnd));
                    PutU64(Image, Control + 56 + A * 8, (ulong)FreeInAg);
                }
                PutU64(Image, Control + 1080, (ulong)AgSize);
                Image[Control + 1088] = (byte)TreeMax;
            }

            private sbyte BuildDmap(byte[] Image, int Offset, int Start, int Count)
            {
                uint[] Wmap = new uint[256];
                uint[] Pmap = new uint[256];
                int Free = 0;

                for (int W = 0; W < 256; W++)
                {
                    uint Word = 0xFFFFFFFF;
                    for (int B = 0; B < 32; B++)
                    {
                        int Blk = Start + W * 32 + B;
                        if ((Blk < Count + Start) && (Blk >= UsedEnd))
                        {
                            Word &= ~(1u << (31 - B));
                            Free++;
                        }
                    }
                    Wmap[W] = Word;
                    Pmap[W] = Word;
                }

                var Tree = new sbyte[341];
                for (int I = 0; I < Tree.Length; I++)
                    Tree[I] = -1;
                for (int W = 0; W < 256; W++)
                    Tree[85 + W] = MaxBuddy(Wmap[W]);
                sbyte Root = AdjTree(Tree, 8, 5);

                PutU32(Image, Offset + 0, (uint)Count);
                PutU32(Image, Offset + 4, (uint)Free);
                PutU64(Image, Offset + 8, (ulong)Start);
                PutU32(Image, Offset + 16, 256);
                PutU32(Image, Offset + 20, 8);
                PutU32(Image, Offset + 24, 85);
                PutU32(Image, Offset + 28, 4);
                Image[Offset + 32] = (byte)(sbyte)5;
                for (int I = 0; I < 341; I++)
                    Image[Offset + 33 + I] = (byte)Tree[I];
                for (int W = 0; W < 256; W++)
                {
                    PutU32(Image, Offset + 2048 + W * 4, Wmap[W]);
                    PutU32(Image, Offset + 3072 + W * 4, Pmap[W]);
                }
                return Root;
            }

            private static int GetAgL2Size(int Size)
            {
                if (Size < 8192 * 128)
                    return 13;
                int L2 = 0;
                ulong M = 1UL << 63;
                for (L2 = 64; L2 >= 0; L2--, M >>= 1)
                    if ((M & (ulong)Size) != 0)
                        break;
                long Sz = 1L << L2;
                if (Sz < Size)
                    L2++;
                return L2 - 7;
            }

            private static sbyte MaxBuddy(uint Word)
            {
                if (Word == 0xFFFFFFFF)
                    return -1;
                for (int K = 5; K >= 0; K--)
                {
                    int Run = 1 << K;
                    for (int Start = 0; Start + Run <= 32; Start += Run)
                    {
                        uint Mask = (Run == 32) ? 0xFFFFFFFFu : ((1u << Run) - 1) << Start;
                        if ((Word & Mask) == 0)
                            return (sbyte)K;
                    }
                }
                return -1;
            }

            private static sbyte AdjTree(sbyte[] Tree, int L2Leaves, int L2Min)
            {
                int NLeaves = 1 << L2Leaves;
                int LeafIndex = (NLeaves - 1) / 3;
                int L2Max = L2Min + L2Leaves;

                int BSize = 1;
                for (int L2Free = L2Min; L2Free < L2Max; L2Free++)
                {
                    int NextB = BSize << 1;
                    for (int Index = 0, Cp = LeafIndex; Index < NLeaves; Index += NextB, Cp += NextB)
                    {
                        if ((Tree[Cp] == L2Free) && (Tree[Cp + BSize] == L2Free))
                        {
                            Tree[Cp] = (sbyte)(L2Free + 1);
                            Tree[Cp + BSize] = -1;
                        }
                    }
                    BSize = NextB;
                }

                int Leaf = LeafIndex;
                for (int Num = NLeaves >> 2; Num > 0; Num >>= 2)
                {
                    int NextP = (Leaf - 1) >> 2;
                    for (int Index = 0, Cp = Leaf, Cpp = NextP; Index < Num; Index++, Cp += 4, Cpp++)
                    {
                        sbyte Max = Tree[Cp];
                        if (Tree[Cp + 1] > Max) Max = Tree[Cp + 1];
                        if (Tree[Cp + 2] > Max) Max = Tree[Cp + 2];
                        if (Tree[Cp + 3] > Max) Max = Tree[Cp + 3];
                        Tree[Cpp] = Max;
                    }
                    Leaf = NextP;
                }
                return Tree[0];
            }
        }
    }
}
