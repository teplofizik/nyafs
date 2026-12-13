using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFs.Filesystem.Apfs
{
    /// <summary>
    /// APFS container builder for a fresh container with one or more volumes.
    ///
    /// The layout follows <c>mkapfs</c>: 4096 byte blocks, the container
    /// superblock in block 0 with a checkpoint superblock copy and a checkpoint
    /// map in the descriptor area, the reaper, space manager and free queue
    /// roots in the checkpoint data area, the container object map and one
    /// volume superblock, volume object map, catalog tree, extent-reference
    /// tree and snapshot metadata tree per volume.
    ///
    /// Populated volumes are supported: regular files with data extents (split
    /// into multiple extents when configured), directories with hashed names,
    /// symlinks stored in the <c>com.apple.fs.symlink</c> attribute, character
    /// and block devices, fifos, sockets, ownership/mode bits, timestamps,
    /// inline extended attributes and extended attributes stored as data
    /// streams.  With <see cref="ApfsFsBuilder"/>'s split-volume mode every
    /// direct child directory of the universal root becomes a separate volume.
    /// Hard links (one inode, several directory records, sibling link and
    /// sibling map records) are supported for every non-directory type.
    /// Snapshots, clones and encryption are not implemented.
    /// </summary>
    public sealed class ApfsFsBuilder : IFilesystemBuilder, IXattrBuilder, IFilesystemTimeBuilder,
        IFilesystemHardlinkBuilder
    {
        public const int BlockSize = 4096;

        /// <summary>Smallest container <c>mkapfs</c> accepts.</summary>
        public const long MinimumBytes = 512L * 1024;

        /// <summary>Largest image produced by this builder.</summary>
        public const long MaximumBytes = 2L * 1024 * 1024 * 1024 - BlockSize;

        private const uint Xid = 1;
        private const ulong SpacemanOid = 1024;
        private const ulong ReaperOid = 1025;
        private const ulong FirstVolumeOid = 1026;
        private const ulong CatRootOid = 1027;
        private const ulong IpFreeQueueOid = 1028;
        private const ulong MainFreeQueueOid = 1029;

        /// <summary>First object id handed out to additional catalog tree nodes.</summary>
        private const ulong CatNodeOidBase = 0x4000;

        /// <summary>First object id handed out to extended attribute data streams.</summary>
        private const ulong FirstXattrStreamId = 0x100000;

        private const uint ObjEphemeral = 0x80000000;
        private const uint ObjPhysical = 0x40000000;
        private const uint ObjVirtual = 0x00000000;

        private const uint TypeNxSuperblock = 0x01;
        private const uint TypeBtree = 0x02;
        private const uint TypeBtreeNode = 0x03;
        private const uint TypeSpaceman = 0x05;
        private const uint TypeSpacemanCib = 0x07;
        private const uint TypeSpacemanFreeQueue = 0x09;
        private const uint TypeOmap = 0x0B;
        private const uint TypeCheckpointMap = 0x0C;
        private const uint TypeFs = 0x0D;
        private const uint TypeFsTree = 0x0E;
        private const uint TypeBlockrefTree = 0x0F;
        private const uint TypeSnapMetaTree = 0x10;
        private const uint TypeNxReaper = 0x11;

        private const int BtreeRoot = 0x01;
        private const int BtreeLeaf = 0x02;
        private const int BtreeFixed = 0x04;

        private const int ObjHeaderSize = 0x20;
        private const int BtreeNodeHeaderSize = 0x38;
        private const int BtreeInfoSize = 40;
        private const int BlocksPerChunk = 8 * BlockSize;
        private const int ChunkInfoSize = 32;
        private const int CibHeaderSize = 0x28;
        private const int CibAddrHeaderSize = 0x28;

        private const int MaxNameBytes = 255;
        private const int MaxXattrNameBytes = 255;
        private const int MaxInlineXattr = 3804;
        private const int MaxVolumeNameBytes = 255;

        private const ushort SIfDir = 0x4000;
        private const ushort SIfReg = 0x8000;
        private const ushort SIfLnk = 0xA000;
        private const ushort SIfChr = 0x2000;
        private const ushort SIfBlk = 0x6000;
        private const ushort SIfFifo = 0x1000;
        private const ushort SIfSock = 0xC000;

        private const ulong InodeType = 3;
        private const ulong XattrType = 4;
        private const ulong DstreamType = 6;
        private const ulong ExtentType = 8;
        private const ulong DirRecType = 9;
        private const ulong SiblingLinkType = 5;
        private const ulong SiblingMapType = 12;

        private const string SymlinkXattr = "com.apple.fs.symlink";

        private static readonly byte[] NxMagic = Encoding.ASCII.GetBytes("NXSB");
        private static readonly byte[] VolumeMagic = Encoding.ASCII.GetBytes("APSB");

        private readonly string Label;
        private readonly long RequestedBytes;
        private readonly int MaxExtentBlocks;
        private readonly bool SplitVolumes;

        private readonly List<Volume> Volumes = new List<Volume>();

        private string BuildError;
        private ulong BuildTime;

        private readonly Dictionary<string, (DateTime Created, DateTime Modified)> Times =
            new Dictionary<string, (DateTime, DateTime)>(StringComparer.Ordinal);

        public void SetItemTimes(string Path, DateTime Created, DateTime Modified) =>
            Times[NormPath(Path)] = (Created, Modified);

        public ApfsFsBuilder(long RequestedBytes, string Label = null, int MaxExtentBlocks = 0,
            bool SplitVolumes = false)
        {
            this.RequestedBytes = RequestedBytes;
            this.Label = Label ?? "";
            this.MaxExtentBlocks = Math.Max(0, MaxExtentBlocks);
            this.SplitVolumes = SplitVolumes;

            if (!SplitVolumes)
                Volumes.Add(NewVolume("", this.Label));
        }

        // ------------------------------------------------------------------ model

        private sealed class Node
        {
            public ulong Ino;
            public ulong ParentIno;
            public string Name;
            public string Path;
            public ushort Mode;
            public uint Uid;
            public uint Gid;
            public byte[] Content;
            public string Link;
            public uint Rdev;
            public bool HasRdev;
            public readonly List<Node> Children = new List<Node>();
            public readonly SortedDictionary<string, byte[]> Xattrs =
                new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
            public readonly List<Extent> Extents = new List<Extent>();
            public readonly List<XattrStream> XattrStreams = new List<XattrStream>();

            /// <summary>
            /// Shared inode model for an additional hard link name; <c>null</c> for the
            /// first name of every inode.  A link name owns no inode/data/xattr records:
            /// the catalog only gets one more directory record pointing at the inode.
            /// </summary>
            public Node LinkTarget;

            /// <summary>Sibling link id (0 while the inode has a single name).</summary>
            public ulong SiblingId;

            /// <summary>Additional names of this inode, in the order they were linked.</summary>
            public readonly List<Node> ExtraNames = new List<Node>();

            public bool IsDirectory => (Mode & 0xF000) == SIfDir;
            public bool IsRegular => (Mode & 0xF000) == SIfReg;
            public bool IsSymlink => (Mode & 0xF000) == SIfLnk;
            public bool IsDevice => ((Mode & 0xF000) == SIfChr) || ((Mode & 0xF000) == SIfBlk);
            public long Size => Content?.LongLength ?? 0;
        }

        private sealed class Extent
        {
            public long Logical;
            public int Blocks;
            public int Paddr;
        }

        /// <summary>An extended attribute value stored as its own data stream.</summary>
        private sealed class XattrStream
        {
            public string Name;
            public byte[] Value;
            public ulong Id;
            public readonly List<Extent> Extents = new List<Extent>();

            public int Blocks => (Value.Length + BlockSize - 1) / BlockSize;
        }

        /// <summary>One APFS volume: its own catalog, extent and object-map trees.</summary>
        private sealed class Volume
        {
            public string SourceName;
            public string Label;
            public Node Root;
            public Node Private;
            public readonly Dictionary<string, Node> ByPath =
                new Dictionary<string, Node>(StringComparer.Ordinal);
            public ulong NextIno = 16;
            public int Index;
            public ulong VolumeOid;

            // Layout (filled while planning).
            public int VolumeBlock;
            public int VolOmap;
            public int VolOmapRoot;
            public int CatRoot;
            public int ExtrefRoot;
            public int SnapRoot;

            // Trees (filled while planning).
            public List<TreeNode> Catalog = new List<TreeNode>();
            public List<TreeNode> Extref = new List<TreeNode>();
            public List<TreeNode> Omap = new List<TreeNode>();

            public ulong FsAlloc;
            public ulong NextObjId;
            public ulong NumFiles;
            public ulong NumDirectories;
            public ulong NumSymlinks;
            public ulong NumOthers;
        }

        private static Volume NewVolume(string SourceName, string Label)
        {
            var Res = new Volume
            {
                SourceName = SourceName,
                Label = Label,
                Root = new Node
                {
                    Ino = 2,
                    ParentIno = 1,
                    Name = "root",
                    Path = "/",
                    Mode = SIfDir | 0x1ED
                },
                Private = new Node
                {
                    Ino = 3,
                    ParentIno = 1,
                    Name = "private-dir",
                    Path = "/private-dir",
                    Mode = SIfDir | 0x1ED
                }
            };
            Res.ByPath["/"] = Res.Root;
            return Res;
        }

        private static string NormPath(string Path)
        {
            if (string.IsNullOrEmpty(Path))
                return "/";
            var Parts = new List<string>();
            foreach (var Part in Path.Replace('\\', '/').Split('/'))
                if ((Part.Length > 0) && (Part != "."))
                    Parts.Add(Part);

            return "/" + string.Join("/", Parts);
        }

        private static string GetName(string Path)
        {
            int Pos = Path.LastIndexOf('/');
            return (Pos >= 0) ? Path.Substring(Pos + 1) : Path;
        }

        private static string GetParent(string Path)
        {
            int Pos = Path.LastIndexOf('/');
            return (Pos <= 0) ? "/" : Path.Substring(0, Pos);
        }

        private void Fail(string Reason)
        {
            if (BuildError == null)
                BuildError = Reason;
        }

        // --------------------------------------------------------------- volumes

        private Volume FindSource(string Name)
        {
            foreach (var V in Volumes)
                if (string.Equals(V.SourceName, Name, StringComparison.Ordinal))
                    return V;

            return null;
        }

        /// <summary>Sanitize a directory name into an APFS volume name.</summary>
        private static string SanitizeVolumeName(string Name)
        {
            if (string.IsNullOrEmpty(Name))
                return "";

            var Text = new StringBuilder(Name.Length);
            foreach (char C in Name)
                Text.Append((C == '\0') ? '_' : C);

            string Res = Text.ToString();
            if (Res.Trim().Length == 0)
                return "";

            if (Encoding.UTF8.GetByteCount(Res) <= MaxVolumeNameBytes)
                return Res;

            var Cut = new StringBuilder(Res.Length);
            int Bytes = 0;
            for (int I = 0; I < Res.Length; I++)
            {
                int Size = Encoding.UTF8.GetByteCount(Res.Substring(I, 1));
                if (Bytes + Size > MaxVolumeNameBytes)
                    break;

                Cut.Append(Res[I]);
                Bytes += Size;
            }

            return Cut.ToString();
        }

        private string UniqueVolumeLabel(int Index)
        {
            int N = Index + 1;
            string Candidate;
            do
            {
                Candidate = "volume" + N.ToString();
                N++;
            }
            while (Volumes.Exists(V => string.Equals(V.Label, Candidate, StringComparison.Ordinal)));

            return Candidate;
        }

        private Volume CreateSplitVolume(string SourceName)
        {
            string Label = SanitizeVolumeName(SourceName);
            bool Duplicate = (Label.Length == 0);
            if (!Duplicate)
                Duplicate = Volumes.Exists(V => string.Equals(V.Label, Label, StringComparison.Ordinal));
            if (Duplicate)
                Label = UniqueVolumeLabel(Volumes.Count);

            var Res = NewVolume(SourceName, Label);
            Volumes.Add(Res);
            return Res;
        }

        /// <summary>
        /// Split-volume routing: the first path component selects the volume.
        /// A missing first component means the path is a container-root object.
        /// </summary>
        private Volume RouteSplit(string Norm, out string Relative, out string Head)
        {
            Relative = Norm;
            Head = null;
            if (Norm == "/")
                return null;

            string Rest = Norm.Substring(1);
            int Slash = Rest.IndexOf('/');
            Head = (Slash < 0) ? Rest : Rest.Substring(0, Slash);

            var Vol = FindSource(Head);
            if (Vol == null)
                return null;

            Relative = (Slash < 0) ? "/" : Norm.Substring(1 + Head.Length);
            return Vol;
        }

        private void AddNode(Volume Vol, string Path, uint User, uint Group, ushort Mode)
        {
            string Norm = NormPath(Path);
            if (Vol.ByPath.ContainsKey(Norm))
            {
                Fail($"APFS duplicate path '{Norm}' in volume '{Vol.Label}'");
                return;
            }

            string ParentPath = GetParent(Norm);
            if (!Vol.ByPath.TryGetValue(ParentPath, out Node Parent) || !Parent.IsDirectory)
            {
                Fail($"APFS parent directory '{ParentPath}' is missing for '{Norm}' " +
                     $"in volume '{Vol.Label}'");
                return;
            }

            var Item = new Node
            {
                Ino = Vol.NextIno++,
                ParentIno = Parent.Ino,
                Name = GetName(Norm),
                Path = Norm,
                Uid = User,
                Gid = Group,
                Mode = Mode
            };

            Parent.Children.Add(Item);
            Vol.ByPath[Norm] = Item;
        }

        public void Directory(string Path, uint User, uint Group, uint Mode)
        {
            string Norm = NormPath(Path);

            if (!SplitVolumes)
            {
                var Vol = Volumes[0];
                if (Norm == "/")
                {
                    Vol.Root.Uid = User;
                    Vol.Root.Gid = Group;
                    Vol.Root.Mode = (ushort)(SIfDir | (Mode & 0xFFF));
                    return;
                }

                AddNode(Vol, Path, User, Group, (ushort)(SIfDir | (Mode & 0xFFF)));
                return;
            }

            // The container root has no inode of its own.
            if (Norm == "/")
                return;

            string Rest = Norm.Substring(1);
            int Slash = Rest.IndexOf('/');
            string Head = (Slash < 0) ? Rest : Rest.Substring(0, Slash);
            int RelativeStart = 1 + Head.Length;

            var Target = FindSource(Head);
            if (Target == null)
            {
                if (Slash >= 0)
                {
                    Fail($"APFS split-volumes volume '{Head}' is missing for '{Norm}'");
                    return;
                }

                Target = CreateSplitVolume(Head);
                Target.Root.Uid = User;
                Target.Root.Gid = Group;
                Target.Root.Mode = (ushort)(SIfDir | (Mode & 0xFFF));
                return;
            }

            if (Slash < 0)
            {
                // Volume root directory (repeated call).
                Target.Root.Uid = User;
                Target.Root.Gid = Group;
                Target.Root.Mode = (ushort)(SIfDir | (Mode & 0xFFF));
                return;
            }

            AddNode(Target, Norm.Substring(RelativeStart), User, Group,
                (ushort)(SIfDir | (Mode & 0xFFF)));
        }

        private Volume VolumeForItem(string Path, out string Relative)
        {
            string Norm = NormPath(Path);
            if (!SplitVolumes)
            {
                Relative = Norm;
                return Volumes[0];
            }

            var Vol = RouteSplit(Norm, out Relative, out string Head);
            if ((Vol == null) && (Norm == "/"))
            {
                Fail("APFS split-volumes cannot store an object at the container root");
                return null;
            }
            if (Vol == null)
            {
                if (Norm.Substring(1).Contains("/"))
                    Fail($"APFS split-volumes volume '{Head}' is missing for '{Norm}'");
                else
                    Fail($"APFS split-volumes requires every direct child of the container root " +
                         $"to be a directory; '{Norm}' is not");
                return null;
            }

            if (Relative == "/")
            {
                Fail($"APFS split-volumes cannot replace volume root '{Norm}' with a non-directory");
                return null;
            }

            return Vol;
        }

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode)
        {
            var Vol = VolumeForItem(Path, out string Relative);
            if (Vol == null)
                return;

            AddNode(Vol, Relative, User, Group, (ushort)(SIfReg | (Mode & 0xFFF)));
            if (Vol.ByPath.TryGetValue(NormPath(Relative), out Node Item))
                Item.Content = Content ?? new byte[0];
        }

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode)
        {
            var Vol = VolumeForItem(Path, out string Relative);
            if (Vol == null)
                return;

            AddNode(Vol, Relative, User, Group, (ushort)(SIfLnk | (Mode & 0xFFF)));
            if (Vol.ByPath.TryGetValue(NormPath(Relative), out Node Item))
                Item.Link = Target ?? "";
        }

        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode)
        {
            var Vol = VolumeForItem(Path, out string Relative);
            if (Vol == null)
                return;

            AddNode(Vol, Relative, User, Group, (ushort)(SIfChr | (Mode & 0xFFF)));
            if (Vol.ByPath.TryGetValue(NormPath(Relative), out Node Item))
            {
                Item.Rdev = EncodeRdev(Major, Minor);
                Item.HasRdev = true;
            }
        }

        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode)
        {
            var Vol = VolumeForItem(Path, out string Relative);
            if (Vol == null)
                return;

            AddNode(Vol, Relative, User, Group, (ushort)(SIfBlk | (Mode & 0xFFF)));
            if (Vol.ByPath.TryGetValue(NormPath(Relative), out Node Item))
            {
                Item.Rdev = EncodeRdev(Major, Minor);
                Item.HasRdev = true;
            }
        }

        public void Fifo(string Path, uint User, uint Group, uint Mode)
        {
            var Vol = VolumeForItem(Path, out string Relative);
            if (Vol == null)
                return;

            AddNode(Vol, Relative, User, Group, (ushort)(SIfFifo | (Mode & 0xFFF)));
        }

        public void Socket(string Path, uint User, uint Group, uint Mode)
        {
            var Vol = VolumeForItem(Path, out string Relative);
            if (Vol == null)
                return;

            AddNode(Vol, Relative, User, Group, (ushort)(SIfSock | (Mode & 0xFFF)));
        }

        /// <summary>
        /// Add another directory record for an inode that has already been written.
        ///
        /// APFS keeps one inode for all names of a file: no second inode, data stream, extent
        /// set or attribute set is allocated.  Every name gets a directory record with its own
        /// parent/name key and a sibling link id, and the inode gets one sibling link record
        /// per name plus one sibling map record per sibling id (the
        /// <c>APFS_FEATURE_HARDLINK_MAP_RECORDS</c> feature this builder always advertises).
        /// The inode's <c>nchildren_or_nlink</c> ends up as the number of names.
        /// </summary>
        public void HardLink(string Path, string TargetPath, uint User, uint Group, uint Mode)
        {
            string Norm = NormPath(Path);

            var Vol = VolumeForItem(Path, out string Relative);
            if (Vol == null)
                return;

            string TargetNorm = NormPath(TargetPath);
            var TargetVol = VolumeForItem(TargetPath, out string TargetRelative);
            if (TargetVol == null)
                return;

            if (!ReferenceEquals(Vol, TargetVol))
                throw new ArgumentException(
                    $"APFS: hard link '{Norm}' cannot point at '{TargetNorm}' in another volume");

            if (!Vol.ByPath.TryGetValue(NormPath(TargetRelative), out Node Target))
                throw new ArgumentException($"APFS: hard link target '{TargetNorm}' does not exist");

            // A target that is itself a link name resolves to the shared inode model.
            while (Target.LinkTarget != null)
                Target = Target.LinkTarget;

            if (Target.IsDirectory)
                throw new ArgumentException(
                    $"APFS: directory '{TargetNorm}' cannot be hard linked");

            string TargetPathNorm = NormPath(Relative);
            if (Vol.ByPath.ContainsKey(TargetPathNorm))
                throw new ArgumentException(
                    $"APFS: hard link name '{Norm}' already exists");

            string ParentPath = GetParent(TargetPathNorm);
            if (!Vol.ByPath.TryGetValue(ParentPath, out Node Parent) || !Parent.IsDirectory)
                throw new InvalidOperationException(
                    $"APFS: no parent directory ('{ParentPath}') for hard link '{Norm}'");

            // Sibling ids come from the inode pool, and the primary link must own the lowest
            // one (apfsck compares the inode name against the first sibling), so the primary id
            // is handed out when the first extra name appears.
            if (Target.SiblingId == 0)
                Target.SiblingId = Vol.NextIno++;

            var Item = new Node
            {
                Ino = Target.Ino,
                ParentIno = Parent.Ino,
                Name = GetName(TargetPathNorm),
                Path = TargetPathNorm,
                Uid = Target.Uid,
                Gid = Target.Gid,
                Mode = Target.Mode,
                Link = Target.Link,
                Rdev = Target.Rdev,
                HasRdev = Target.HasRdev,
                LinkTarget = Target,
                SiblingId = Vol.NextIno++
            };

            Parent.Children.Add(Item);
            Vol.ByPath[Item.Path] = Item;
            Target.ExtraNames.Add(Item);
        }

        public void Xattr(string Path, string Name, byte[] Value)
        {
            string Norm = NormPath(Path);

            if (SplitVolumes && (Norm == "/"))
                return;                         // the container root has no inode

            Volume Vol;
            string Relative;
            if (!SplitVolumes)
            {
                Vol = Volumes[0];
                Relative = Norm;
            }
            else
            {
                Vol = RouteSplit(Norm, out Relative, out string Head);
                if (Vol == null)
                {
                    Fail($"APFS split-volumes volume '{Head}' is missing for extended " +
                         $"attribute target '{Norm}'");
                    return;
                }
            }

            if (!Vol.ByPath.TryGetValue(NormPath(Relative), out Node Item))
            {
                Fail($"APFS extended attribute target '{Path}' is missing");
                return;
            }

            // Attributes belong to the inode, not to one of its hard link names.
            while (Item.LinkTarget != null)
                Item = Item.LinkTarget;

            Item.Xattrs[Name ?? ""] = Value ?? new byte[0];
        }

        private static uint EncodeRdev(uint Major, uint Minor)
        {
            if ((Major > 0xFF) || (Minor > 0xFFFFFF))
                return 0xFFFFFFFF;
            return (Major << 24) | (Minor & 0xFFFFFF);
        }

        // ------------------------------------------------------------- validation

        /// <summary>Suggested image size for a filesystem tree.</summary>
        public static long ImageSize(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs,
            bool SplitVolumes = false)
        {
            long Size = MinimumBytes;
            if ((Fs != null) && (Fs.Fs != null) && (Fs.Fs.Root != null))
            {
                long Entries = CountEntries(Fs.Fs.Root);
                long Content = CountContent(Fs.Fs.Root) + CountXattrs(Fs.Fs.Root.Xattrs);
                long VolumeMeta = 0;
                if (SplitVolumes)
                    VolumeMeta = CountVolumes(Fs.Fs.Root) * 6L * BlockSize;

                Size = Math.Max(MinimumBytes, Content + Entries * 512 + (2L << 20) + VolumeMeta);
            }

            if (Size > MaximumBytes)
                Size = MaximumBytes;

            return (Size + BlockSize - 1) & ~(long)(BlockSize - 1);
        }

        private static long CountVolumes(Universal.Items.Dir Root)
        {
            long Res = 0;
            foreach (var Item in Root.Items)
                if (Item.ItemType == FilesystemItemType.Directory)
                    Res++;

            return Res;
        }

        private static long CountEntries(Universal.Items.Dir Dir)
        {
            long Res = 0;
            foreach (var Item in Dir.Items)
            {
                Res++;
                if (Item is Universal.Items.Dir Sub)
                    Res += CountEntries(Sub);
            }

            return Res;
        }

        private static long CountContent(Universal.Items.Dir Dir)
        {
            long Res = 0;
            foreach (var Item in Dir.Items)
            {
                Res += CountXattrs(Item.Xattrs);
                if (Item is Universal.Items.File File)
                    Res += ((File.Content?.LongLength ?? 0) + BlockSize - 1) & ~(long)(BlockSize - 1);
                else if (Item is Universal.Items.Dir Sub)
                    Res += CountContent(Sub);
            }

            return Res;
        }

        private static long CountXattrs(Dictionary<string, byte[]> Xattrs)
        {
            long Res = 0;
            foreach (var X in Xattrs)
                Res += ((X.Value?.LongLength ?? 0) + BlockSize - 1) & ~(long)(BlockSize - 1);

            return Res;
        }

        /// <summary>Validate the filesystem tree; logs the first problem.</summary>
        public bool CheckFilesystem(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
            {
                Log.Error(0, "APFS writer has no filesystem tree");
                return false;
            }

            if (!SplitVolumes && (Encoding.UTF8.GetByteCount(Label) > MaxNameBytes))
            {
                Log.Error(0, $"APFS volume name is longer than {MaxNameBytes} bytes");
                return false;
            }

            if (!SplitVolumes && (Label.IndexOf('\0') >= 0))
            {
                Log.Error(0, "APFS volume name contains a NUL byte");
                return false;
            }

            var Probe = new ApfsFsBuilder(RequestedBytes, Label, MaxExtentBlocks, SplitVolumes);
            Probe.Populate(Fs);

            BuildPlan Plan;
            try
            {
                Plan = Probe.CreatePlan(out string Error);
                if (Plan == null)
                {
                    Log.Error(0, Error ?? "APFS cannot build this filesystem");
                    return false;
                }
            }
            catch (Exception E)
            {
                Log.Error(0, "APFS cannot build this filesystem: " + E.Message);
                return false;
            }

            return true;
        }

        private void Populate(NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
        {
            WalkDirectory(Fs.Fs.Root, new Dictionary<ulong, string>());
        }

        private void WalkDirectory(Universal.Items.Dir Dir, Dictionary<ulong, string> Hardlinks)
        {
            Directory(Dir.Filename, Dir.User, Dir.Group, Dir.Mode);
            foreach (var X in Dir.Xattrs)
                Xattr(Dir.Filename, X.Key, X.Value);

            foreach (var Item in Dir.Items)
            {
                if ((Item.ItemType == FilesystemItemType.Directory) && Item.HardlinkId.HasValue)
                {
                    Fail($"APFS hard link '{Item.Filename}' cannot point at a directory");
                    continue;
                }

                // Hard links: the first name writes the inode, every later name only adds a
                // directory record (same contract as the universal writer).
                if ((Item.ItemType != FilesystemItemType.Directory) && Item.HardlinkId.HasValue)
                {
                    if (Hardlinks.TryGetValue(Item.HardlinkId.Value, out string FirstPath))
                    {
                        HardLink(Item.Filename, FirstPath, Item.User, Item.Group, Item.Mode);
                        continue;
                    }

                    Hardlinks[Item.HardlinkId.Value] = Item.Filename;
                }

                switch (Item.ItemType)
                {
                    case FilesystemItemType.Directory:
                        WalkDirectory(Item as Universal.Items.Dir, Hardlinks);
                        break;
                    case FilesystemItemType.File:
                        File(Item.Filename, (Item as Universal.Items.File).Content,
                            Item.User, Item.Group, Item.Mode);
                        break;
                    case FilesystemItemType.SymLink:
                        SymLink(Item.Filename, (Item as Universal.Items.SymLink).Target,
                            Item.User, Item.Group, Item.Mode);
                        break;
                    case FilesystemItemType.Character:
                    {
                        var C = Item as Universal.Items.Char;
                        Char(Item.Filename, C.Major, C.Minor, Item.User, Item.Group, Item.Mode);
                        break;
                    }
                    case FilesystemItemType.Block:
                    {
                        var B = Item as Universal.Items.Block;
                        Block(Item.Filename, B.Major, B.Minor, Item.User, Item.Group, Item.Mode);
                        break;
                    }
                    case FilesystemItemType.Fifo:
                        Fifo(Item.Filename, Item.User, Item.Group, Item.Mode);
                        break;
                    case FilesystemItemType.Socket:
                        Socket(Item.Filename, Item.User, Item.Group, Item.Mode);
                        break;
                }

                foreach (var X in Item.Xattrs)
                    Xattr(Item.Filename, X.Key, X.Value);
            }
        }

        // ---------------------------------------------------------------- records

        private sealed class Order
        {
            public ulong Id;
            public ulong Type;
            public ulong Number;
            public byte[] Name;

            public static int Compare(Order A, Order B)
            {
                int Res = A.Id.CompareTo(B.Id);
                if (Res != 0)
                    return Res;
                Res = A.Type.CompareTo(B.Type);
                if (Res != 0)
                    return Res;
                Res = A.Number.CompareTo(B.Number);
                if (Res != 0)
                    return Res;
                if ((A.Name == null) || (B.Name == null))
                    return ((A.Name == null) ? 0 : 1) - ((B.Name == null) ? 0 : 1);
                return CompareBytes(A.Name, B.Name);
            }

            private static int CompareBytes(byte[] A, byte[] B)
            {
                int Len = Math.Min(A.Length, B.Length);
                for (int I = 0; I < Len; I++)
                    if (A[I] != B[I])
                        return (A[I] < B[I]) ? -1 : 1;
                return A.Length.CompareTo(B.Length);
            }
        }

        private sealed class Rec
        {
            public Order Order;
            public byte[] Key;
            public byte[] Value;
        }

        private static byte[] U16(ushort Value) => new[] { (byte)Value, (byte)(Value >> 8) };

        private static byte[] U32(uint Value) => new[]
        {
            (byte)Value, (byte)(Value >> 8), (byte)(Value >> 16), (byte)(Value >> 24)
        };

        private static byte[] U64(ulong Value) => new[]
        {
            (byte)Value, (byte)(Value >> 8), (byte)(Value >> 16), (byte)(Value >> 24),
            (byte)(Value >> 32), (byte)(Value >> 40), (byte)(Value >> 48), (byte)(Value >> 56)
        };

        private static void PutU16(byte[] Raw, int Offset, ushort Value)
        {
            Raw[Offset] = (byte)Value;
            Raw[Offset + 1] = (byte)(Value >> 8);
        }

        private static void PutU32(byte[] Raw, int Offset, uint Value)
        {
            Raw[Offset] = (byte)Value;
            Raw[Offset + 1] = (byte)(Value >> 8);
            Raw[Offset + 2] = (byte)(Value >> 16);
            Raw[Offset + 3] = (byte)(Value >> 24);
        }

        private static void PutU64(byte[] Raw, int Offset, ulong Value)
        {
            PutU32(Raw, Offset, (uint)Value);
            PutU32(Raw, Offset + 4, (uint)(Value >> 32));
        }

        private static byte[] Concat(params byte[][] Parts)
        {
            int Len = 0;
            foreach (var Part in Parts)
                Len += Part.Length;

            var Res = new byte[Len];
            int Pos = 0;
            foreach (var Part in Parts)
            {
                Array.Copy(Part, 0, Res, Pos, Part.Length);
                Pos += Part.Length;
            }
            return Res;
        }

        private static uint Crc32C(uint Crc, byte Value)
        {
            Crc ^= Value;
            for (int I = 0; I < 8; I++)
                Crc = ((Crc & 1) != 0) ? (0x82F63B78u ^ (Crc >> 1)) : (Crc >> 1);
            return Crc;
        }

        /// <summary>
        /// Hashed directory key hash.  APFS hashes the NFD form of the name
        /// (without case folding on a case-sensitive volume).
        /// </summary>
        private static uint DentryHash(string Name)
        {
            string Normalized;
            try
            {
                Normalized = Name.Normalize(NormalizationForm.FormD);
            }
            catch
            {
                Normalized = Name;
            }

            uint Crc = 0xFFFFFFFF;
            for (int I = 0; I < Normalized.Length; I++)
            {
                int Code;
                if (char.IsHighSurrogate(Normalized[I]) && (I + 1 < Normalized.Length) &&
                    char.IsLowSurrogate(Normalized[I + 1]))
                {
                    Code = char.ConvertToUtf32(Normalized[I], Normalized[I + 1]);
                    I++;
                }
                else
                    Code = Normalized[I];

                for (int B = 0; B < 4; B++)
                    Crc = Crc32C(Crc, (byte)(Code >> (B * 8)));
            }

            return (Crc & 0x3FFFFF) << 10;
        }

        private static byte[] InodeKey(ulong Ino) => U64((InodeType << 60) | Ino);

        private static byte[] DstreamKey(ulong Ino) => U64((DstreamType << 60) | Ino);

        private static byte[] XattrKey(ulong Ino, string Name)
        {
            var Bytes = Encoding.UTF8.GetBytes(Name);
            var Body = new byte[Bytes.Length + 1];
            Array.Copy(Bytes, Body, Bytes.Length);
            return Concat(U64((XattrType << 60) | Ino), U16((ushort)Body.Length), Body);
        }

        private static byte[] ExtentKey(ulong Ino, long Logical) =>
            Concat(U64((ExtentType << 60) | Ino), U64((ulong)Logical));

        private static byte[] DrecKey(ulong Parent, string Name)
        {
            var Bytes = Encoding.UTF8.GetBytes(Name);
            int Len = Bytes.Length + 1;
            var Key = new byte[12 + Len];
            PutU64(Key, 0, (DirRecType << 60) | Parent);
            PutU32(Key, 8, DentryHash(Name) | (uint)(Len & 0x3FF));
            Array.Copy(Bytes, 0, Key, 12, Bytes.Length);
            return Key;
        }

        private byte[] InodeValue(Node Item, ulong Parent, uint ChildrenOrLinks)
        {
            var Fields = new List<(byte Type, byte Flags, byte[] Data)>();
            var NameBytes = Encoding.UTF8.GetBytes(Item.Name);
            var Name = new byte[NameBytes.Length + 1];
            Array.Copy(NameBytes, Name, NameBytes.Length);
            Fields.Add((4, 0x02, Name));

            if (Item.IsRegular)
            {
                long Alloced = (long)BlockCount(Item) * BlockSize;
                var Stream = new byte[40];
                PutU64(Stream, 0, (ulong)Item.Size);
                PutU64(Stream, 8, (ulong)Alloced);
                PutU64(Stream, 16, 0);
                PutU64(Stream, 24, (ulong)Item.Size);
                PutU64(Stream, 32, 0);
                Fields.Add((8, 0x20, Stream));
            }
            else if (Item.IsDevice)
            {
                Fields.Add((14, 0x00, U32(Item.Rdev)));
            }

            int DataTotal = 0;
            foreach (var F in Fields)
                DataTotal += (F.Data.Length + 7) & ~7;

            var Val = new byte[0x5C + 4 + Fields.Count * 4 + DataTotal];
            ulong Now = BuildTime;
            ulong Created = Now;
            ulong Modified = Now;
            if (Times.TryGetValue(Item.Path, out var T))
            {
                if (NyaFs.Filesystem.Universal.Helper.FsHelper.HasTimestamp(T.Modified))
                    Modified = ToNanos(T.Modified);
                if (NyaFs.Filesystem.Universal.Helper.FsHelper.HasTimestamp(T.Created))
                    Created = ToNanos(T.Created);
            }
            PutU64(Val, 0x00, Parent);
            PutU64(Val, 0x08, Item.Ino);
            PutU64(Val, 0x10, Created);             // create time
            PutU64(Val, 0x18, Modified);            // modification time
            PutU64(Val, 0x20, Modified);            // change time
            PutU64(Val, 0x28, Modified);            // access time
            PutU64(Val, 0x30, 0x8000);              // APFS_INODE_NO_RSRC_FORK
            PutU32(Val, 0x38, ChildrenOrLinks);
            PutU32(Val, 0x3C, 0);                   // default protection class
            PutU32(Val, 0x40, 0);
            PutU32(Val, 0x44, 0);
            PutU32(Val, 0x48, Item.Uid);
            PutU32(Val, 0x4C, Item.Gid);
            PutU16(Val, 0x50, Item.Mode);

            PutU16(Val, 0x5C, (ushort)Fields.Count);
            PutU16(Val, 0x5E, (ushort)DataTotal);

            int DataPos = 0x60 + Fields.Count * 4;
            for (int I = 0; I < Fields.Count; I++)
            {
                int H = 0x60 + I * 4;
                Val[H] = Fields[I].Type;
                Val[H + 1] = Fields[I].Flags;
                PutU16(Val, H + 2, (ushort)Fields[I].Data.Length);
                Array.Copy(Fields[I].Data, 0, Val, DataPos, Fields[I].Data.Length);
                DataPos += (Fields[I].Data.Length + 7) & ~7;
            }

            return Val;
        }

        /// <summary>
        /// A directory record value.  Names of a hard-linked inode carry a
        /// <c>APFS_DREC_EXT_TYPE_SIBLING_ID</c> extended field (one 64-bit sibling link id),
        /// which is what ties the names of one inode together on disk.
        /// </summary>
        private byte[] DrecValue(ulong Child, ushort Type, ulong SiblingId)
        {
            if (SiblingId == 0)
            {
                var Plain = new byte[18];
                PutU64(Plain, 0, Child);
                PutU64(Plain, 8, BuildTime);
                PutU16(Plain, 16, Type);
                return Plain;
            }

            // apfs_drec_val (18 bytes) + xf blob (4 bytes) + one xfield (4 bytes) + id (8 bytes).
            var Val = new byte[34];
            PutU64(Val, 0, Child);
            PutU64(Val, 8, BuildTime);
            PutU16(Val, 16, Type);
            PutU16(Val, 18, 1);                     // xf_num_exts
            PutU16(Val, 20, 8);                     // xf_used_data
            Val[22] = 1;                            // APFS_DREC_EXT_TYPE_SIBLING_ID
            Val[23] = 0;                            // x_flags
            PutU16(Val, 24, 8);                     // x_size
            PutU64(Val, 26, SiblingId);
            return Val;
        }

        private static byte[] XattrValue(ushort Flags, byte[] Data)
        {
            var Val = new byte[4 + Data.Length];
            PutU16(Val, 0, Flags);
            PutU16(Val, 2, (ushort)Data.Length);
            Array.Copy(Data, 0, Val, 4, Data.Length);
            return Val;
        }

        private static byte[] DstreamIdValue() => U32(1);

        private static byte[] FileExtentValue(int Blocks, int Paddr)
        {
            var Val = new byte[24];
            PutU64(Val, 0, (ulong)Blocks * BlockSize);
            PutU64(Val, 8, (ulong)Paddr);
            PutU64(Val, 16, 0);
            return Val;
        }

        private static byte[] PhysExtentValue(int Blocks, ulong Owner)
        {
            var Val = new byte[20];
            PutU64(Val, 0, (1UL << 60) | (ulong)Blocks);
            PutU64(Val, 8, Owner);
            PutU32(Val, 16, 1);
            return Val;
        }

        private static byte[] OmapKey(ulong Oid) => Concat(U64(Oid), U64(Xid));

        private static byte[] OmapValue(int Paddr)
        {
            var Val = new byte[16];
            PutU32(Val, 0, 0);
            PutU32(Val, 4, BlockSize);
            PutU64(Val, 8, (ulong)Paddr);
            return Val;
        }

        private static int BlockCount(Node Item) =>
            (int)((Item.Size + BlockSize - 1) / BlockSize);

        private static int TypeNibble(Node Item) => (Item.Mode >> 12) & 0xF;

        // ------------------------------------------------------------------- plan

        private sealed class TreeNode
        {
            public bool Fixed;
            public int Level;
            public List<Rec> Recs = new List<Rec>();
            public List<TreeNode> Children = new List<TreeNode>();
            public ulong Oid;
            public int Block;
        }

        private sealed class BuildPlan
        {
            public int Blocks;
            public int DescBlocks;
            public int DataBlocks;
            public int Chunks;
            public int Cibs;
            public int Cabs;
            public int IpBmSize;
            public int IpBmapBlocks;
            public int IpBase;
            public ulong IpBlocks;
            public int IpBmapBase;
            public int SpacemanBlocks;
            public int SpacemanBytes;
            public int UsedChunksEnd;
            public int FirstCib;
            public int FirstCab;

            public int CpointEnd;
            public int MainOmap;
            public int MainOmapRoot;

            public int ContentEnd;
            public uint[] Used;
            public int[] ChunkUsed;
            public ulong NextObjId;

            public ulong Timestamp;
        }

        private static bool FitsInlineRecord(int NameBytes, int ValueBytes)
        {
            int Key = 8 + 2 + NameBytes + 1;
            int Val = 4 + ValueBytes;
            return BtreeNodeHeaderSize + BtreeInfoSize + 128 + Key + Val <= BlockSize;
        }

        /// <summary>
        /// Values up to <see cref="MaxInlineXattr"/> bytes are embedded in the
        /// xattr record; anything larger (or too large for one catalog node)
        /// gets a data stream of its own.
        /// </summary>
        private static bool XattrUsesStream(string Name, byte[] Value) =>
            (Value.Length > MaxInlineXattr) ||
            !FitsInlineRecord(Encoding.UTF8.GetByteCount(Name), Value.Length);

        private BuildPlan CreatePlan(out string Error)
        {
            Error = BuildError;
            if (Error != null)
                return null;

            long Size = (RequestedBytes > 0) ? RequestedBytes : MinimumBytes;
            Size = (Size + BlockSize - 1) & ~(long)(BlockSize - 1);
            if (Size < MinimumBytes)
            {
                Error = $"APFS volume is too small (at least {MinimumBytes / 1024} KiB is required)";
                return null;
            }
            if (Size > MaximumBytes)
            {
                Error = $"APFS volume is limited to {MaximumBytes} bytes";
                return null;
            }

            if (!SplitVolumes && (Encoding.UTF8.GetByteCount(Label) > MaxNameBytes))
            {
                Error = $"APFS volume name is longer than {MaxNameBytes} bytes";
                return null;
            }

            if (!SplitVolumes && (Label.IndexOf('\0') >= 0))
            {
                Error = "APFS volume name contains a NUL byte";
                return null;
            }

            if (!ValidateModel(out Error))
                return null;

            BuildTime = NowNanos();

            var P = new BuildPlan
            {
                Blocks = checked((int)(Size / BlockSize)),
                Timestamp = BuildTime
            };

            P.DescBlocks = CpointDescBlocks(P.Blocks);
            P.DataBlocks = CpointDataBlocks(P.Blocks);
            P.CpointEnd = 1 + P.DescBlocks + P.DataBlocks;

            P.MainOmap = P.CpointEnd;
            P.MainOmapRoot = P.MainOmap + 1;

            // Per-volume fixed metadata: volume superblock, volume omap object,
            // omap root node, catalog root, extentref root and snapshot root.
            for (int I = 0; I < Volumes.Count; I++)
            {
                var V = Volumes[I];
                V.Index = I;
                V.VolumeOid = FirstVolumeOid + (ulong)I;
                V.VolumeBlock = P.CpointEnd + 2 + 6 * I;
                V.VolOmap = V.VolumeBlock + 1;
                V.VolOmapRoot = V.VolumeBlock + 2;
                V.CatRoot = V.VolumeBlock + 3;
                V.ExtrefRoot = V.VolumeBlock + 4;
                V.SnapRoot = V.VolumeBlock + 5;
            }

            P.IpBmapBase = P.CpointEnd + 2 + 6 * Volumes.Count + 2;

            P.Chunks = (P.Blocks + BlocksPerChunk - 1) / BlocksPerChunk;
            int ChunksPerCib = (BlockSize - CibHeaderSize) / ChunkInfoSize;
            P.Cibs = (P.Chunks + ChunksPerCib - 1) / ChunksPerCib;
            int CibsPerCab = (BlockSize - CibAddrHeaderSize) / 8;
            P.Cabs = (P.Cibs + CibsPerCab - 1) / CibsPerCab;
            if (P.Cabs == 1)
                P.Cabs = 0;

            P.IpBlocks = (ulong)(P.Chunks + P.Cibs + P.Cabs) * 3;
            P.IpBmSize = (int)((P.IpBlocks + BlocksPerChunk - 1) / BlocksPerChunk);
            P.IpBmapBlocks = 16 * P.IpBmSize;
            P.IpBase = P.IpBmapBase + P.IpBmapBlocks;

            P.SpacemanBlocks = SpacemanBlocksFor(P);
            P.SpacemanBytes = P.SpacemanBlocks * BlockSize;
            int EphemeralBlocks = 1 + P.SpacemanBlocks + 2;
            if (EphemeralBlocks >= P.DataBlocks / 4)
            {
                Error = "APFS space manager does not fit the checkpoint data area";
                return null;
            }

            int ContentBase = checked(P.IpBase + (int)P.IpBlocks);
            if (ContentBase >= P.Blocks)
            {
                Error = "APFS container is too small for its metadata";
                return null;
            }

            // ------------------------------------------------------- volume plans
            int Cursor = ContentBase;
            foreach (var V in Volumes)
                if (!PlanVolume(V, ref Cursor, out Error))
                    return null;

            P.ContentEnd = Cursor;
            if (P.ContentEnd > P.Blocks)
            {
                Error = $"APFS container is too small for the filesystem " +
                        $"({P.ContentEnd - P.Blocks} more block(s) required)";
                return null;
            }

            P.NextObjId = FirstVolumeOid + (ulong)Volumes.Count + 64;
            foreach (var V in Volumes)
                P.NextObjId = Math.Max(P.NextObjId, V.NextObjId);

            // --------------------------------------------------------- used blocks
            P.UsedChunksEnd = (P.ContentEnd + BlocksPerChunk - 1) / BlocksPerChunk;
            if (P.UsedChunksEnd < 1)
                P.UsedChunksEnd = 1;

            P.FirstCib = P.IpBase + P.UsedChunksEnd;
            P.FirstCab = P.FirstCib + P.Cibs;
            if ((long)P.FirstCab + P.Cabs > (long)P.IpBase + (long)P.IpBlocks)
            {
                Error = "APFS space manager layout overflow";
                return null;
            }

            P.Used = new uint[(P.Blocks + 31) / 32];
            MarkUsed(P, 0, 1);
            MarkUsed(P, 1, P.DescBlocks);
            MarkUsed(P, 1 + P.DescBlocks, P.DataBlocks);
            MarkUsed(P, P.MainOmap, 2);
            foreach (var V in Volumes)
                MarkUsed(P, V.VolumeBlock, 6);
            MarkUsed(P, P.IpBmapBase, P.IpBmapBlocks);
            MarkUsed(P, P.IpBase, (int)P.IpBlocks);

            foreach (var V in Volumes)
            {
                foreach (var N in V.Catalog)
                    if (N.Block != V.CatRoot)
                        MarkUsed(P, N.Block, 1);
                foreach (var N in V.Extref)
                    if (N.Block != V.ExtrefRoot)
                        MarkUsed(P, N.Block, 1);
                foreach (var N in V.Omap)
                    if (N.Block != V.VolOmapRoot)
                        MarkUsed(P, N.Block, 1);
            }

            foreach (var V in Volumes)
            {
                var Nodes = CollectNodes(V);
                foreach (var N in Nodes)
                {
                    if (N.IsRegular && (N.Content != null))
                        foreach (var E in N.Extents)
                            MarkUsed(P, E.Paddr, E.Blocks);

                    foreach (var S in N.XattrStreams)
                        foreach (var E in S.Extents)
                            MarkUsed(P, E.Paddr, E.Blocks);
                }
            }

            P.ChunkUsed = new int[P.Chunks];
            for (int I = 0; I < P.UsedChunksEnd; I++)
            {
                int Start = I * BlocksPerChunk;
                int Count = Math.Min(BlocksPerChunk, P.Blocks - Start);
                int UsedInChunk = 0;
                for (int J = 0; J < Count; J++)
                    if (IsUsed(P, Start + J))
                        UsedInChunk++;
                P.ChunkUsed[I] = UsedInChunk;
            }

            Error = null;
            return P;
        }

        private static List<Node> CollectNodes(Volume V)
        {
            var Res = new List<Node> { V.Root, V.Private };
            var Queue = new Queue<Node>();
            Queue.Enqueue(V.Root);
            while (Queue.Count > 0)
            {
                var N = Queue.Dequeue();
                foreach (var C in N.Children)
                {
                    Res.Add(C);
                    Queue.Enqueue(C);
                }
            }

            return Res;
        }

        /// <summary>Plan one volume's catalog/extent trees and data extents.</summary>
        private bool PlanVolume(Volume V, ref int Cursor, out string Error)
        {
            Error = null;

            var Files = new List<Node>();
            var Nodes = new List<Node> { V.Root, V.Private };
            var Queue = new Queue<Node>();
            Queue.Enqueue(V.Root);
            while (Queue.Count > 0)
            {
                var N = Queue.Dequeue();
                foreach (var C in N.Children)
                {
                    Nodes.Add(C);
                    // Extra hard link names share the inode of their target: no data blocks,
                    // no data stream and no inode of their own.
                    if ((C.LinkTarget == null) && C.IsRegular)
                        Files.Add(C);
                    Queue.Enqueue(C);
                }
            }

            // ------------------------------------------------------- file extents
            int TotalDataBlocks = 0;
            foreach (var File in Files)
            {
                int Blocks = BlockCount(File);
                TotalDataBlocks += Blocks;

                File.Extents.Clear();
                int Left = Blocks;
                int Limit = (MaxExtentBlocks > 0) ? MaxExtentBlocks : Blocks;
                long Logical = 0;
                while (Left > 0)
                {
                    int Take = Math.Min(Left, Limit);
                    File.Extents.Add(new Extent { Logical = Logical, Blocks = Take });
                    Logical += (long)Take * BlockSize;
                    Left -= Take;
                }
            }

            // ---------------------------------------------- xattr data streams
            var Streams = new List<XattrStream>();
            ulong NextStreamId = FirstXattrStreamId;
            foreach (var N in Nodes)
            {
                N.XattrStreams.Clear();
                if (N.LinkTarget != null)
                    continue;                   // attributes belong to the shared inode

                foreach (var X in N.Xattrs)
                {
                    if (!XattrUsesStream(X.Key, X.Value))
                        continue;

                    var S = new XattrStream
                    {
                        Name = X.Key,
                        Value = X.Value,
                        Id = NextStreamId++
                    };

                    int Left = S.Blocks;
                    int Limit = (MaxExtentBlocks > 0) ? MaxExtentBlocks : Left;
                    long Logical = 0;
                    while (Left > 0)
                    {
                        int Take = Math.Min(Left, Limit);
                        S.Extents.Add(new Extent { Logical = Logical, Blocks = Take });
                        Logical += (long)Take * BlockSize;
                        Left -= Take;
                    }

                    TotalDataBlocks += S.Blocks;
                    N.XattrStreams.Add(S);
                    Streams.Add(S);
                }
            }

            // -------------------------------------------------- catalog records
            var ExtentRecs = new Dictionary<Extent, Rec>();
            var CatalogRecords = BuildCatalogRecords(V, ExtentRecs);
            var CatalogTree = BuildTree(CatalogRecords, false);

            int ExtentCount = 0;
            foreach (var File in Files)
                ExtentCount += File.Extents.Count;
            foreach (var S in Streams)
                ExtentCount += S.Extents.Count;

            // Temporary trees are used only to learn the node counts.
            var DummyExtents = new List<Rec>();
            for (int I = 0; I < ExtentCount; I++)
                DummyExtents.Add(new Rec
                {
                    Order = new Order { Id = (ulong)(I + 1), Type = 2, Number = 0 },
                    Key = U64((2UL << 60) | (ulong)(I + 1)),
                    Value = PhysExtentValue(1, 16)
                });
            var ExtrefShape = BuildTree(DummyExtents, false);

            int OmapCount = CatalogTree.Count;
            var DummyOmap = new List<Rec>();
            for (int I = 0; I < OmapCount; I++)
                DummyOmap.Add(new Rec
                {
                    Order = new Order { Id = (ulong)(I + 1), Type = 0, Number = Xid },
                    Key = OmapKey((ulong)(I + 1)),
                    Value = OmapValue(1)
                });
            var OmapShape = BuildTree(DummyOmap, true);

            // --------------------------------------------------- block assignment
            AssignTreeBlocks(CatalogTree, V.CatRoot, CatNodeOidBase, true, ref Cursor);
            AssignTreeBlocks(ExtrefShape, V.ExtrefRoot, 0, false, ref Cursor);
            AssignTreeBlocks(OmapShape, V.VolOmapRoot, 0, false, ref Cursor);

            foreach (var File in Files)
                foreach (var E in File.Extents)
                {
                    E.Paddr = Cursor;
                    Cursor += E.Blocks;
                }

            foreach (var S in Streams)
                foreach (var E in S.Extents)
                {
                    E.Paddr = Cursor;
                    Cursor += E.Blocks;
                }

            foreach (var Pair in ExtentRecs)
                Pair.Value.Value = FileExtentValue(Pair.Key.Blocks, Pair.Key.Paddr);

            // Rebuild the extent reference tree with real addresses.
            var RealExtents = new List<Rec>();
            {
                var All = new List<(int Paddr, int Blocks, ulong Owner)>();
                foreach (var File in Files)
                    foreach (var E in File.Extents)
                        All.Add((E.Paddr, E.Blocks, File.Ino));
                foreach (var S in Streams)
                    foreach (var E in S.Extents)
                        All.Add((E.Paddr, E.Blocks, S.Id));
                All.Sort((A, B) => A.Paddr.CompareTo(B.Paddr));
                foreach (var E in All)
                    RealExtents.Add(new Rec
                    {
                        Order = new Order { Id = (ulong)E.Paddr, Type = 2, Number = 0 },
                        Key = U64((2UL << 60) | (ulong)E.Paddr),
                        Value = PhysExtentValue(E.Blocks, E.Owner)
                    });
            }

            var ExtrefTree = BuildTree(RealExtents, false);
            if (ExtrefTree.Count != ExtrefShape.Count)
            {
                Error = "APFS internal layout error (extent tree shape changed)";
                return false;
            }
            CopyAssignments(ExtrefShape, ExtrefTree);

            var OmapRecords = new List<Rec>();
            foreach (var N in CatalogTree)
                OmapRecords.Add(new Rec
                {
                    Order = new Order { Id = N.Oid, Type = 0, Number = Xid },
                    Key = OmapKey(N.Oid),
                    Value = OmapValue(N.Block)
                });
            OmapRecords.Sort((A, B) => Order.Compare(A.Order, B.Order));

            var OmapTree = BuildTree(OmapRecords, true);
            if (OmapTree.Count != OmapShape.Count)
            {
                Error = "APFS internal layout error (object map shape changed)";
                return false;
            }
            CopyAssignments(OmapShape, OmapTree);

            V.Catalog = CatalogTree;
            V.Extref = ExtrefTree;
            V.Omap = OmapTree;

            V.FsAlloc = (ulong)(5 + (CatalogTree.Count - 1) + (ExtrefTree.Count - 1) +
                                (OmapTree.Count - 1) + TotalDataBlocks);

            // --------------------------------------------------------- counts
            ulong MaxOid = CatNodeOidBase + (ulong)CatalogTree.Count;
            if (Streams.Count > 0)
                MaxOid = Math.Max(MaxOid, FirstXattrStreamId + (ulong)Streams.Count);
            V.NextObjId = Math.Max(MaxOid + 1, V.NextIno) + 64;

            foreach (var N in Nodes)
            {
                if (ReferenceEquals(N, V.Root) || ReferenceEquals(N, V.Private))
                    continue;
                if (N.LinkTarget != null)
                    continue;                   // a name, not an inode

                if (N.IsRegular)
                    V.NumFiles++;
                else if (N.IsDirectory)
                    V.NumDirectories++;
                else if (N.IsSymlink)
                    V.NumSymlinks++;
                else
                    V.NumOthers++;
            }

            return true;
        }

        private int SpacemanBlocksFor(BuildPlan P)
        {
            int BmAddrOff = 0x150 + 8 * P.IpBmSize;
            int BmFreeNextOff = BmAddrOff + ((2 * P.IpBmSize + 7) & ~7);
            int CibAddrBase = BmFreeNextOff + P.IpBmapBlocks * 2;
            int EntryCount = (P.Cabs > 1) ? P.Cabs : P.Cibs;
            int Bytes = ((EntryCount * 8 + CibAddrBase + BlockSize - 1) / BlockSize) * BlockSize;
            return Bytes / BlockSize;
        }

        private bool ValidateModel(out string Error)
        {
            Error = null;

            if (SplitVolumes && (Volumes.Count == 0))
            {
                Error = "APFS split-volumes requires at least one directory at the container root";
                return false;
            }

            var SeenLabels = new HashSet<string>(StringComparer.Ordinal);
            foreach (var V in Volumes)
            {
                if (Encoding.UTF8.GetByteCount(V.Label) > MaxVolumeNameBytes)
                {
                    Error = $"APFS volume name '{V.Label}' is longer than {MaxVolumeNameBytes} bytes";
                    return false;
                }
                if (V.Label.IndexOf('\0') >= 0)
                {
                    Error = $"APFS volume name '{V.Label}' contains a NUL byte";
                    return false;
                }
                if (!SeenLabels.Add(V.Label))
                {
                    Error = $"APFS duplicate volume name '{V.Label}'";
                    return false;
                }

                if (!ValidateVolume(V, out Error))
                    return false;
            }

            return true;
        }

        private bool ValidateVolume(Volume V, out string Error)
        {
            Error = null;

            var Seen = new HashSet<string>(StringComparer.Ordinal);
            var All = CollectNodes(V);
            var Inodes = new Dictionary<ulong, Node>();
            foreach (var N in All)
            {
                if (N.LinkTarget != null)
                {
                    if (N.LinkTarget.IsDirectory || (N.LinkTarget.Ino != N.Ino))
                    {
                        Error = $"APFS hard link '{N.Path}' does not point at a file inode";
                        return false;
                    }
                }
                else if (Inodes.ContainsKey(N.Ino))
                {
                    Error = $"APFS inode number {N.Ino} is used by two objects";
                    return false;
                }
                else
                    Inodes[N.Ino] = N;
            }

            foreach (var N in All)
            {
                if (!Seen.Add(N.Path))
                {
                    Error = $"APFS duplicate path '{N.Path}'";
                    return false;
                }

                if ((N.Name.Length == 0) || (N.Name == ".") || (N.Name == "..") ||
                    (N.Name.IndexOf('/') >= 0) || (N.Name.IndexOf('\0') >= 0))
                {
                    Error = $"APFS invalid name '{N.Name}'";
                    return false;
                }
                if (Encoding.UTF8.GetByteCount(N.Name) > MaxNameBytes)
                {
                    Error = $"APFS name '{N.Name}' is longer than {MaxNameBytes} bytes";
                    return false;
                }

                if (N.IsDevice && (N.Rdev == 0xFFFFFFFF))
                {
                    Error = $"APFS device '{N.Path}' has an unsupported major/minor";
                    return false;
                }

                if (N.IsSymlink && (Encoding.UTF8.GetByteCount(N.Link) > MaxInlineXattr))
                {
                    Error = $"APFS symlink '{N.Path}' target is too long";
                    return false;
                }
                if (N.IsSymlink && !FitsInlineRecord(
                        Encoding.UTF8.GetByteCount(SymlinkXattr), N.Link.Length))
                {
                    Error = $"APFS symlink '{N.Path}' target does not fit in a catalog node";
                    return false;
                }

                foreach (var X in N.Xattrs)
                {
                    if ((X.Key.Length == 0) || (X.Key.IndexOf('\0') >= 0) ||
                        (Encoding.UTF8.GetByteCount(X.Key) > MaxXattrNameBytes))
                    {
                        Error = $"APFS extended attribute name '{X.Key}' on '{N.Path}' is invalid";
                        return false;
                    }
                    if (X.Value.Length > MaximumBytes)
                    {
                        Error = $"APFS extended attribute '{X.Key}' on '{N.Path}' is larger " +
                                "than the volume";
                        return false;
                    }
                }
            }

            return true;
        }

        // ------------------------------------------------------------ catalog

        private List<Rec> BuildCatalogRecords(Volume V, Dictionary<Extent, Rec> ExtentRecs)
        {
            var Res = new List<Rec>();

            Res.Add(new Rec
            {
                Order = new Order { Id = V.Root.Ino, Type = InodeType, Number = 0 },
                Key = InodeKey(V.Root.Ino),
                Value = InodeValue(V.Root, 1, (uint)V.Root.Children.Count)
            });

            Res.Add(new Rec
            {
                Order = new Order { Id = V.Private.Ino, Type = InodeType, Number = 0 },
                Key = InodeKey(V.Private.Ino),
                Value = InodeValue(V.Private, 1, 0)
            });

            Res.Add(DrecRecord(1, "private-dir", V.Private));
            Res.Add(DrecRecord(1, "root", V.Root));

            AddXattrs(Res, V.Root, ExtentRecs);
            AddXattrs(Res, V.Private, ExtentRecs);

            foreach (var Child in V.Root.Children)
                Res.Add(DrecRecord(V.Root.Ino, Child.Name, Child));

            foreach (var Child in V.Root.Children)
                AddNodeRecords(Res, Child, V.Root.Ino, ExtentRecs);

            Res.Sort((A, B) => Order.Compare(A.Order, B.Order));
            return Res;
        }

        private void AddNodeRecords(List<Rec> Res, Node Item, ulong Parent, Dictionary<Extent, Rec> ExtentRecs)
        {
            // An extra hard link name owns no records of its own: its directory record was
            // added by the parent and points at the shared inode.
            if (Item.LinkTarget != null)
                return;

            Res.Add(new Rec
            {
                Order = new Order { Id = Item.Ino, Type = InodeType, Number = 0 },
                Key = InodeKey(Item.Ino),
                Value = InodeValue(Item, Parent,
                    Item.IsDirectory ? (uint)Item.Children.Count : (uint)(1 + Item.ExtraNames.Count))
            });

            AddXattrs(Res, Item, ExtentRecs);

            if (!Item.IsDirectory && (Item.SiblingId != 0))
            {
                AddSiblingRecords(Res, Item, Parent, Item.Name, Item.SiblingId);
                foreach (var Link in Item.ExtraNames)
                    AddSiblingRecords(Res, Item, Link.ParentIno, Link.Name, Link.SiblingId);
            }

            if (Item.IsRegular)
            {
                Res.Add(new Rec
                {
                    Order = new Order { Id = Item.Ino, Type = DstreamType, Number = 0 },
                    Key = DstreamKey(Item.Ino),
                    Value = DstreamIdValue()
                });

                foreach (var E in Item.Extents)
                {
                    var Rec = new Rec
                    {
                        Order = new Order
                        {
                            Id = Item.Ino,
                            Type = ExtentType,
                            Number = (ulong)E.Logical
                        },
                        Key = ExtentKey(Item.Ino, E.Logical),
                        Value = FileExtentValue(E.Blocks, E.Paddr)
                    };
                    Res.Add(Rec);
                    ExtentRecs[E] = Rec;
                }
            }

            foreach (var Child in Item.Children)
                Res.Add(DrecRecord(Item.Ino, Child.Name, Child));

            foreach (var Child in Item.Children)
                AddNodeRecords(Res, Child, Item.Ino, ExtentRecs);
        }

        /// <summary>
        /// One sibling link record (inode, sibling id) and the sibling map record
        /// (sibling id -> inode) for a single name of a hard-linked inode.
        /// </summary>
        private void AddSiblingRecords(List<Rec> Res, Node Inode, ulong Parent, string Name,
            ulong SiblingId)
        {
            var NameBytes = Encoding.UTF8.GetBytes(Name);
            var Value = new byte[10 + NameBytes.Length + 1];
            PutU64(Value, 0, Parent);
            PutU16(Value, 8, (ushort)(NameBytes.Length + 1));
            Array.Copy(NameBytes, 0, Value, 10, NameBytes.Length);

            Res.Add(new Rec
            {
                Order = new Order { Id = Inode.Ino, Type = SiblingLinkType, Number = SiblingId },
                Key = Concat(U64((SiblingLinkType << 60) | Inode.Ino), U64(SiblingId)),
                Value = Value
            });

            Res.Add(new Rec
            {
                Order = new Order { Id = SiblingId, Type = SiblingMapType, Number = 0 },
                Key = U64((SiblingMapType << 60) | SiblingId),
                Value = U64(Inode.Ino)
            });
        }

        private Rec DrecRecord(ulong Parent, string Name, Node Child)
        {
            var Key = DrecKey(Parent, Name);
            return new Rec
            {
                Order = new Order
                {
                    Id = Parent,
                    Type = DirRecType,
                    Number = DentryHash(Name),
                    Name = Encoding.UTF8.GetBytes(Name)
                },
                Key = Key,
                Value = DrecValue(Child.Ino, (ushort)TypeNibble(Child), Child.SiblingId)
            };
        }

        private void AddXattrs(List<Rec> Res, Node Item, Dictionary<Extent, Rec> ExtentRecs)
        {
            if (Item.IsSymlink)
                AddXattr(Res, Item, SymlinkXattr, 0x02 | 0x04, Encoding.UTF8.GetBytes(Item.Link));

            foreach (var X in Item.Xattrs)
            {
                var S = FindStream(Item, X.Key);
                if (S == null)
                    AddXattr(Res, Item, X.Key, 0x02, X.Value);
                else
                    AddStreamXattr(Res, Item, X.Key, S);
            }

            foreach (var S in Item.XattrStreams)
                foreach (var E in S.Extents)
                {
                    var Rec = new Rec
                    {
                        Order = new Order
                        {
                            Id = S.Id,
                            Type = ExtentType,
                            Number = (ulong)E.Logical
                        },
                        Key = ExtentKey(S.Id, E.Logical),
                        Value = FileExtentValue(E.Blocks, E.Paddr)
                    };
                    Res.Add(Rec);
                    ExtentRecs[E] = Rec;
                }
        }

        private static XattrStream FindStream(Node Item, string Name)
        {
            foreach (var S in Item.XattrStreams)
                if (S.Name == Name)
                    return S;

            return null;
        }

        private void AddStreamXattr(List<Rec> Res, Node Item, string Name, XattrStream S)
        {
            var Xdata = new byte[48];
            PutU64(Xdata, 0, S.Id);
            PutU64(Xdata, 8, (ulong)S.Value.Length);
            PutU64(Xdata, 16, (ulong)((long)S.Blocks * BlockSize));

            Res.Add(new Rec
            {
                Order = new Order
                {
                    Id = Item.Ino,
                    Type = XattrType,
                    Number = 0,
                    Name = Encoding.UTF8.GetBytes(Name)
                },
                Key = XattrKey(Item.Ino, Name),
                Value = XattrValue(0x01, Xdata)
            });
        }

        private void AddXattr(List<Rec> Res, Node Item, string Name, ushort Flags, byte[] Value)
        {
            Res.Add(new Rec
            {
                Order = new Order
                {
                    Id = Item.Ino,
                    Type = XattrType,
                    Number = 0,
                    Name = Encoding.UTF8.GetBytes(Name)
                },
                Key = XattrKey(Item.Ino, Name),
                Value = XattrValue(Flags, Value)
            });
        }

        // ------------------------------------------------------------- b-trees

        /// <summary>Pack records into a tree; the root is the last node in the list.</summary>
        private static List<TreeNode> BuildTree(List<Rec> Records, bool Fixed)
        {
            var Levels = new List<List<TreeNode>>();
            Levels.Add(PackLevel(Records, 0, Fixed, true));

            while (Levels[Levels.Count - 1].Count > 1)
            {
                var Children = Levels[Levels.Count - 1];
                var Parents = new List<Rec>();
                foreach (var Child in Children)
                    Parents.Add(new Rec
                    {
                        Key = Child.Recs[0].Key,
                        Value = new byte[8]
                    });

                Levels.Add(PackLevel(Parents, Levels.Count, Fixed, false));
            }

            // Wire the children lists (level L children belong to level L+1).
            for (int L = 0; L + 1 < Levels.Count; L++)
            {
                var Children = Levels[L];
                var Parents = Levels[L + 1];
                int Cursor = 0;
                foreach (var Parent in Parents)
                {
                    Parent.Children = new List<TreeNode>();
                    while ((Cursor < Children.Count) &&
                           (Parent.Children.Count < Parent.Recs.Count))
                    {
                        Parent.Children.Add(Children[Cursor]);
                        Cursor++;
                    }
                }
            }

            var Res = new List<TreeNode>();
            for (int L = 0; L < Levels.Count; L++)
                foreach (var N in Levels[L])
                {
                    N.Level = L;
                    Res.Add(N);
                }

            return Res;
        }

        private static List<TreeNode> PackLevel(List<Rec> Records, int Level, bool Fixed, bool Leaf)
        {
            var Res = new List<TreeNode>();
            var Current = new List<Rec>();
            int KeySum = 0;
            int ValSum = 0;

            void Flush()
            {
                if (Current.Count == 0)
                    return;
                Res.Add(new TreeNode
                {
                    Fixed = Fixed,
                    Level = Level,
                    Recs = new List<Rec>(Current)
                });
                Current.Clear();
                KeySum = 0;
                ValSum = 0;
            }

            foreach (var Rec in Records)
            {
                int Count = Current.Count + 1;
                int Toc = Fixed ? FixedTocLen(Leaf) : Math.Max(128, Count * 8);
                bool Fits = BtreeNodeHeaderSize + BtreeInfoSize + Toc + KeySum +
                            Rec.Key.Length + ValSum + Rec.Value.Length <= BlockSize;

                if (!Fits && (Current.Count > 0))
                {
                    Flush();
                    Count = 1;
                    Toc = Fixed ? FixedTocLen(Leaf) : Math.Max(128, Count * 8);
                    Fits = BtreeNodeHeaderSize + BtreeInfoSize + Toc +
                           Rec.Key.Length + Rec.Value.Length <= BlockSize;
                }

                if (Fixed && (Current.Count >= FixedRecordLimit(Leaf)))
                {
                    Flush();
                    Fits = true;
                }

                if (!Fits)
                    throw new InvalidOperationException(
                        "APFS record does not fit in a b-tree node");

                Current.Add(Rec);
                KeySum += Rec.Key.Length;
                ValSum += Rec.Value.Length;
            }

            Flush();

            if (Res.Count == 0)
                Res.Add(new TreeNode
                {
                    Fixed = Fixed,
                    Level = Level,
                    Recs = new List<Rec>()
                });

            return Res;
        }

        private static int FixedTocLen(bool Leaf) => Leaf ? 448 : 576;

        private static int FixedRecordLimit(bool Leaf) => Leaf ? 112 : 144;

        private static void AssignTreeBlocks(List<TreeNode> Nodes, int RootBlock, ulong OidBase,
            bool Virtual, ref int Cursor)
        {
            TreeNode Root = Nodes[Nodes.Count - 1];
            ulong NextOid = OidBase;
            foreach (var N in Nodes)
            {
                if (ReferenceEquals(N, Root))
                {
                    N.Block = RootBlock;
                    N.Oid = Virtual ? CatRootOid : (ulong)RootBlock;
                }
                else
                {
                    N.Block = Cursor++;
                    N.Oid = Virtual ? NextOid++ : (ulong)N.Block;
                }
            }
        }

        private static void CopyAssignments(List<TreeNode> From, List<TreeNode> To)
        {
            for (int I = 0; I < To.Count; I++)
            {
                To[I].Block = From[I].Block;
                To[I].Oid = From[I].Oid;
            }
        }

        private void MarkUsed(BuildPlan P, int Start, int Length)
        {
            for (int I = Start; I < Start + Length; I++)
                P.Used[I >> 5] |= 1u << (I & 31);
        }

        private static bool IsUsed(BuildPlan P, int Block) =>
            (P.Used[Block >> 5] & (1u << (Block & 31))) != 0;

        // ---------------------------------------------------------------- output

        public byte[] GetFilesystemImage()
        {
            var P = CreatePlan(out string Error);
            if (P == null)
                throw new InvalidOperationException(Error ?? "APFS build failed");

            long TotalBytes = (long)P.Blocks * BlockSize;
            if (TotalBytes > int.MaxValue - 64)
                throw new ArgumentOutOfRangeException(nameof(RequestedBytes),
                    "APFS image is too large for a byte array");

            var Img = new byte[TotalBytes];

            // ------------------------------------------------------------ NXSB
            var Nx = new byte[BlockSize];
            Array.Copy(NxMagic, 0, Nx, 0x20, 4);
            ApfsUtil.WriteU32(Nx, 0x24, BlockSize);
            ApfsUtil.WriteU64(Nx, 0x28, (ulong)P.Blocks);
            ApfsUtil.WriteU32(Nx, 0x64, 0);
            ApfsUtil.WriteU32(Nx, 0x68, (uint)P.DescBlocks);
            ApfsUtil.WriteU32(Nx, 0x6C, (uint)P.DataBlocks);
            ApfsUtil.WriteU64(Nx, 0x70, 1);
            ApfsUtil.WriteU64(Nx, 0x78, (ulong)(1 + P.DescBlocks));
            ApfsUtil.WriteU32(Nx, 0x80, 2);
            ApfsUtil.WriteU32(Nx, 0x84, (uint)(1 + P.SpacemanBlocks + 2));
            ApfsUtil.WriteU32(Nx, 0x88, 0);
            ApfsUtil.WriteU32(Nx, 0x8C, 2);
            ApfsUtil.WriteU32(Nx, 0x90, 0);
            ApfsUtil.WriteU32(Nx, 0x94, (uint)(1 + P.SpacemanBlocks + 2));
            ApfsUtil.WriteU64(Nx, 0x98, SpacemanOid);
            ApfsUtil.WriteU64(Nx, 0xA0, (ulong)P.MainOmap);
            ApfsUtil.WriteU64(Nx, 0xA8, ReaperOid);
            // 0xB0 is nx_test_type (must stay zero; apfsck rejects it otherwise).
            // Volumes are enumerated through the non-zero nx_fs_oid[] slots.
            ApfsUtil.WriteU32(Nx, 0xB0, 0);
            ApfsUtil.WriteU32(Nx, 0xB4, MaxVolumes(TotalBytes));
            for (int I = 0; I < Volumes.Count; I++)
                ApfsUtil.WriteU64(Nx, 0xB8 + I * 8, Volumes[I].VolumeOid);
            ApfsUtil.WriteU64(Nx, 0x40, 0x2);       // APFS_NX_INCOMPAT_VERSION2
            ApfsUtil.WriteU64(Nx, 0x30, 0);
            ApfsUtil.WriteU64(Nx, 0x38, 0);
            WriteUuid(Nx, 0x48);
            ApfsUtil.WriteU64(Nx, 0x58, P.NextObjId);
            ApfsUtil.WriteU64(Nx, 0x60, 2);
            ApfsUtil.WriteU32(Nx, 0x64, 0);

            ulong MinBlockCount = (TotalBytes < 128L * 1024 * 1024)
                ? MainFreeQueueNodeLimit((ulong)P.Blocks)
                : 8UL;
            ApfsUtil.WriteU64(Nx, 0x520, (MinBlockCount << 32) | (4UL << 16) | 1);

            WriteObjectHeader(Nx, 0, BlockSize, 1, ObjEphemeral | TypeNxSuperblock, 0);
            Array.Copy(Nx, 0, Img, 0, BlockSize);
            Array.Copy(Nx, 0, Img, 2 * BlockSize, BlockSize);

            // -------------------------------------------------- checkpoint areas
            var Cpm = new byte[BlockSize];
            ApfsUtil.WriteU32(Cpm, 0x20, 1);
            ApfsUtil.WriteU32(Cpm, 0x24, 4);
            WriteCheckpointMapEntry(Cpm, 0x28, ObjEphemeral | TypeNxReaper, 0, BlockSize,
                ReaperOid, (ulong)(1 + P.DescBlocks));
            WriteCheckpointMapEntry(Cpm, 0x50, ObjEphemeral | TypeSpaceman, 0,
                P.SpacemanBytes, SpacemanOid, (ulong)(2 + P.DescBlocks));
            WriteCheckpointMapEntry(Cpm, 0x78, ObjEphemeral | TypeBtree, TypeSpacemanFreeQueue,
                BlockSize, IpFreeQueueOid,
                (ulong)(2 + P.DescBlocks + P.SpacemanBlocks));
            WriteCheckpointMapEntry(Cpm, 0xA0, ObjEphemeral | TypeBtree, TypeSpacemanFreeQueue,
                BlockSize, MainFreeQueueOid,
                (ulong)(3 + P.DescBlocks + P.SpacemanBlocks));
            WriteObjectHeader(Cpm, 0, BlockSize, 1, ObjPhysical | TypeCheckpointMap, 0);
            Blit(Img, 1, Cpm);

            int ReaperBlock = 1 + P.DescBlocks;
            int SpacemanBlock = ReaperBlock + 1;
            int IpQueueBlock = SpacemanBlock + P.SpacemanBlocks;
            int MainQueueBlock = IpQueueBlock + 1;

            // ------------------------------------------------------------ reaper
            var Reaper = new byte[BlockSize];
            ApfsUtil.WriteU64(Reaper, 0x20, 1);
            ApfsUtil.WriteU32(Reaper, 0x40, 1);
            ApfsUtil.WriteU32(Reaper, 0x6C, BlockSize - 0x70);
            WriteObjectHeader(Reaper, 0, BlockSize, ReaperOid, ObjEphemeral | TypeNxReaper, 0);
            Blit(Img, ReaperBlock, Reaper);

            WriteSpaceman(Img, P, SpacemanBlock);
            WriteFreeQueues(Img, P, IpQueueBlock, MainQueueBlock);

            // --------------------------------------------------------- omaps
            var ContainerOmapRecords = new List<Rec>();
            foreach (var V in Volumes)
                ContainerOmapRecords.Add(new Rec
                {
                    Order = new Order { Id = V.VolumeOid, Type = 0, Number = Xid },
                    Key = OmapKey(V.VolumeOid),
                    Value = OmapValue(V.VolumeBlock)
                });
            ContainerOmapRecords.Sort((A, B) => Order.Compare(A.Order, B.Order));

            WriteOmapObject(Img, P.MainOmap, P.MainOmapRoot, true);
            WriteTree(Img, new List<TreeNode>
            {
                new TreeNode
                {
                    Fixed = true,
                    Level = 0,
                    Block = P.MainOmapRoot,
                    Oid = (ulong)P.MainOmapRoot,
                    Recs = ContainerOmapRecords
                }
            }, P.MainOmapRoot, TypeOmap, true, 2);

            // --------------------------------------------------------- volumes
            foreach (var V in Volumes)
            {
                WriteOmapObject(Img, V.VolOmap, V.VolOmapRoot, false);
                WriteTree(Img, V.Omap, V.VolOmapRoot, TypeOmap, true, 2);

                WriteVolume(Img, P, V);

                WriteTree(Img, V.Catalog, V.CatRoot, TypeFsTree, false, 1);
                WriteTree(Img, V.Extref, V.ExtrefRoot, TypeBlockrefTree, false, 2);
                WriteEmptyBtree(Img, (ulong)V.SnapRoot, (ulong)V.SnapRoot, ObjPhysical | TypeBtree,
                    TypeSnapMetaTree, false, 128, 0x50, 0, 0, 0, 0);
            }

            // --------------------------------------------------------- bitmaps
            WriteInternalPoolBitmap(Img, P);
            WriteChunkBitmaps(Img, P);
            WriteChunkInfoBlocks(Img, P);

            // ------------------------------------------------------------ data
            foreach (var V in Volumes)
                WriteFileData(Img, V);

            return Img;
        }

        private void WriteSpaceman(byte[] Img, BuildPlan P, int SpacemanBlock)
        {
            var Sm = new byte[P.SpacemanBytes];
            int BmAddrOff = 0x150 + 8 * P.IpBmSize;
            int BmFreeNextOff = BmAddrOff + ((2 * P.IpBmSize + 7) & ~7);
            int CibAddrBase = BmFreeNextOff + P.IpBmapBlocks * 2;
            int EntryCount = (P.Cabs > 1) ? P.Cabs : P.Cibs;
            int ChunksPerCib = (BlockSize - CibHeaderSize) / ChunkInfoSize;

            ApfsUtil.WriteU32(Sm, 0x20, BlockSize);
            ApfsUtil.WriteU32(Sm, 0x24, BlocksPerChunk);
            ApfsUtil.WriteU32(Sm, 0x28, (uint)ChunksPerCib);
            ApfsUtil.WriteU32(Sm, 0x2C, (uint)((BlockSize - CibAddrHeaderSize) / 8));
            ApfsUtil.WriteU64(Sm, 0x30, (ulong)P.Blocks);
            ApfsUtil.WriteU64(Sm, 0x38, (ulong)P.Chunks);
            ApfsUtil.WriteU32(Sm, 0x40, (uint)P.Cibs);
            ApfsUtil.WriteU32(Sm, 0x44, (uint)P.Cabs);

            int UsedTotal = 0;
            for (int I = 0; I < P.Chunks; I++)
                UsedTotal += P.ChunkUsed[I];
            ApfsUtil.WriteU64(Sm, 0x48, (ulong)(P.Blocks - UsedTotal));
            ApfsUtil.WriteU32(Sm, 0x50, (uint)CibAddrBase);
            ApfsUtil.WriteU32(Sm, 0x80, (uint)(CibAddrBase + EntryCount * 8));

            ApfsUtil.WriteU32(Sm, 0x90, 0);
            ApfsUtil.WriteU32(Sm, 0x94, 16);
            ApfsUtil.WriteU64(Sm, 0x98, P.IpBlocks);
            ApfsUtil.WriteU32(Sm, 0xA0, (uint)P.IpBmSize);
            ApfsUtil.WriteU32(Sm, 0xA4, (uint)P.IpBmapBlocks);
            ApfsUtil.WriteU64(Sm, 0xA8, (ulong)P.IpBmapBase);
            ApfsUtil.WriteU64(Sm, 0xB0, (ulong)P.IpBase);

            ApfsUtil.WriteU64(Sm, 0xC8 + 8, IpFreeQueueOid);
            ApfsUtil.WriteU16(Sm, 0xC8 + 24, IpFreeQueueNodeLimit((ulong)P.Chunks));
            ApfsUtil.WriteU64(Sm, 0xF0 + 8, MainFreeQueueOid);
            ApfsUtil.WriteU16(Sm, 0xF0 + 24, MainFreeQueueNodeLimit((ulong)P.Blocks));

            ApfsUtil.WriteU32(Sm, 0x144, 0x150);
            ApfsUtil.WriteU32(Sm, 0x148, (uint)BmAddrOff);
            ApfsUtil.WriteU32(Sm, 0x14C, (uint)BmFreeNextOff);
            ApfsUtil.WriteU32(Sm, 0x150, 1);
            ApfsUtil.WriteU32(Sm, 0x154, 0);

            for (int I = 0; I < P.IpBmSize; I++)
                ApfsUtil.WriteU16(Sm, BmAddrOff + I * 2, (ushort)I);
            ApfsUtil.WriteU16(Sm, 0x140, (ushort)P.IpBmSize);
            ApfsUtil.WriteU16(Sm, 0x142, (ushort)(P.IpBmapBlocks - 1));

            for (int I = 0; I < P.IpBmSize; I++)
                ApfsUtil.WriteU64(Sm, 0x150 + I * 8, Xid);

            for (int I = 0; I < P.IpBmapBlocks; I++)
            {
                ushort Next = (I < P.IpBmSize) ? (ushort)0xFFFF
                    : ((I == P.IpBmapBlocks - 1) ? (ushort)0xFFFF : (ushort)(I + 1));
                ApfsUtil.WriteU16(Sm, BmFreeNextOff + I * 2, Next);
            }

            int FirstCib = P.FirstCib;
            int FirstCab = P.FirstCab;
            if (P.Cabs == 0)
                for (int I = 0; I < P.Cibs; I++)
                    ApfsUtil.WriteU64(Sm, CibAddrBase + I * 8, (ulong)(FirstCib + I));
            else
                for (int I = 0; I < P.Cabs; I++)
                    ApfsUtil.WriteU64(Sm, CibAddrBase + I * 8, (ulong)(FirstCab + I));

            WriteObjectHeader(Sm, 0, P.SpacemanBytes, SpacemanOid, ObjEphemeral | TypeSpaceman, 0);
            Array.Copy(Sm, 0, Img, SpacemanBlock * BlockSize, P.SpacemanBytes);
        }

        private static void WriteFreeQueues(byte[] Img, BuildPlan P, int IpBlock, int MainBlock)
        {
            WriteEmptyBtree(Img, (ulong)IpBlock, IpFreeQueueOid, ObjEphemeral | TypeBtree,
                TypeSpacemanFreeQueue, true, 576, 0x0C, 16, 8, 16, 8);
            WriteEmptyBtree(Img, (ulong)MainBlock, MainFreeQueueOid, ObjEphemeral | TypeBtree,
                TypeSpacemanFreeQueue, true, 576, 0x0C, 16, 8, 16, 8);
        }

        private static void WriteOmapObject(byte[] Img, int OmapBlock, int RootBlock, bool Manual)
        {
            var Omap = new byte[BlockSize];
            ApfsUtil.WriteU32(Omap, 0x20, Manual ? 1u : 0u);
            ApfsUtil.WriteU32(Omap, 0x24, 0);
            ApfsUtil.WriteU32(Omap, 0x28, ObjPhysical | TypeBtree);
            ApfsUtil.WriteU32(Omap, 0x2C, ObjPhysical | TypeBtree);
            ApfsUtil.WriteU64(Omap, 0x30, (ulong)RootBlock);
            WriteObjectHeader(Omap, 0, BlockSize, (ulong)OmapBlock, ObjPhysical | TypeOmap, 0);
            Blit(Img, OmapBlock, Omap);
        }

        private void WriteVolume(byte[] Img, BuildPlan P, Volume V)
        {
            var Vol = new byte[BlockSize];
            Array.Copy(VolumeMagic, 0, Vol, 0x20, 4);
            ApfsUtil.WriteU32(Vol, 0x24, (uint)V.Index);        // apfs_fs_index
            ApfsUtil.WriteU64(Vol, 0x28, 0x2);       // APFS_FEATURE_HARDLINK_MAP_RECORDS
            ApfsUtil.WriteU64(Vol, 0x30, 0);
            ApfsUtil.WriteU64(Vol, 0x38, 0x8);       // APFS_INCOMPAT_NORMALIZATION_INSENSITIVE
            ApfsUtil.WriteU64(Vol, 0x58, V.FsAlloc);

            ApfsUtil.WriteU16(Vol, 0x60, 5);
            ApfsUtil.WriteU16(Vol, 0x62, 0);
            ApfsUtil.WriteU32(Vol, 0x64, 0);
            ApfsUtil.WriteU32(Vol, 0x68, 6);
            ApfsUtil.WriteU32(Vol, 0x6C, 0);
            ApfsUtil.WriteU16(Vol, 0x70, 1);

            ApfsUtil.WriteU32(Vol, 0x74, ObjVirtual | TypeBtree);
            ApfsUtil.WriteU32(Vol, 0x78, ObjPhysical | TypeBtree);
            ApfsUtil.WriteU32(Vol, 0x7C, ObjPhysical | TypeBtree);
            ApfsUtil.WriteU64(Vol, 0x80, (ulong)V.VolOmap);
            ApfsUtil.WriteU64(Vol, 0x88, CatRootOid);
            ApfsUtil.WriteU64(Vol, 0x90, (ulong)V.ExtrefRoot);
            ApfsUtil.WriteU64(Vol, 0x98, (ulong)V.SnapRoot);
            ApfsUtil.WriteU64(Vol, 0xB0, V.NextObjId);

            ApfsUtil.WriteU64(Vol, 0xB8, V.NumFiles);
            ApfsUtil.WriteU64(Vol, 0xC0, V.NumDirectories);
            ApfsUtil.WriteU64(Vol, 0xC8, V.NumSymlinks);
            ApfsUtil.WriteU64(Vol, 0xD0, V.NumOthers);
            ApfsUtil.WriteU64(Vol, 0xD8, 0);

            WriteUuid(Vol, 0xF0);
            ApfsUtil.WriteU64(Vol, 0x100, (ulong)P.Timestamp);
            ApfsUtil.WriteU64(Vol, 0x108, 1);        // APFS_FS_UNENCRYPTED

            byte[] Formatter = Encoding.ASCII.GetBytes("NyaImageTool APFS");
            Array.Copy(Formatter, 0, Vol, 0x110, Math.Min(Formatter.Length, 32));
            ApfsUtil.WriteU64(Vol, 0x130, (ulong)P.Timestamp);
            ApfsUtil.WriteU64(Vol, 0x138, Xid);

            byte[] Name = Encoding.UTF8.GetBytes(V.Label);
            Array.Copy(Name, 0, Vol, 0x2C0, Math.Min(Name.Length, MaxVolumeNameBytes));
            ApfsUtil.WriteU32(Vol, 0x3C0, 3);
            ApfsUtil.WriteU16(Vol, 0x3C4, 0);

            WriteObjectHeader(Vol, 0, BlockSize, V.VolumeOid, ObjVirtual | TypeFs, 0);
            Blit(Img, V.VolumeBlock, Vol);
        }

        // ------------------------------------------------------------- btree io

        private static void WriteTree(byte[] Img, List<TreeNode> Nodes, int RootBlock,
            uint Subtype, bool Fixed, int PhysicalKind)
        {
            TreeNode Root = Nodes[Nodes.Count - 1];
            ulong KeyCount = 0;
            int LongestKey = 0;
            int LongestVal = 0;

            foreach (var N in Nodes)
                if (N.Level == 0)
                {
                    KeyCount += (ulong)N.Recs.Count;
                    foreach (var R in N.Recs)
                    {
                        LongestKey = Math.Max(LongestKey, R.Key.Length);
                        LongestVal = Math.Max(LongestVal, R.Value.Length);
                    }
                }

            foreach (var N in Nodes)
            {
                var Recs = new List<Rec>();
                if (N.Level == 0)
                    Recs = N.Recs;
                else
                {
                    foreach (var Child in N.Children)
                    {
                        var Val = new byte[8];
                        PutU64(Val, 0, (PhysicalKind == 1) ? Child.Oid : (ulong)Child.Block);
                        Recs.Add(new Rec { Key = Child.Recs[0].Key, Value = Val });
                    }
                }

                bool IsRoot = ReferenceEquals(N, Root);
                uint ObjType = (uint)((PhysicalKind == 1) ? (ObjVirtual | TypeBtree) :
                    (ObjPhysical | TypeBtree));
                if (!IsRoot)
                    ObjType = (uint)((PhysicalKind == 1) ? (ObjVirtual | TypeBtreeNode) :
                        (ObjPhysical | TypeBtreeNode));

                WriteNode(Img, N.Block, N.Oid, ObjType, Subtype, IsRoot, N.Level,
                    Recs, Fixed, (ulong)Nodes.Count, KeyCount, LongestKey, LongestVal);
            }
        }

        private static void WriteNode(byte[] Img, int BlockNo, ulong Oid, uint ObjType,
            uint Subtype, bool IsRoot, int Level, List<Rec> Recs, bool Fixed,
            ulong NodeCount, ulong KeyCount, int LongestKey, int LongestVal)
        {
            var Node = new byte[BlockSize];
            int Count = Recs.Count;
            bool Leaf = (Level == 0);
            int TocLen = Fixed
                ? (Leaf ? FixedTocLen(true) : FixedTocLen(false))
                : Math.Max(128, Count * 8);

            int KeySum = 0;
            int ValSum = 0;
            foreach (var R in Recs)
            {
                KeySum += R.Key.Length;
                ValSum += R.Value.Length;
            }

            int Footer = IsRoot ? BtreeInfoSize : 0;
            int KeyStart = BtreeNodeHeaderSize + TocLen;
            int DataStart = BlockSize - Footer - ValSum;
            int FreeLen = DataStart - (KeyStart + KeySum);
            if (FreeLen < 0)
                throw new InvalidOperationException("APFS b-tree node overflow");

            int Flags = (IsRoot ? BtreeRoot : 0) | (Leaf ? BtreeLeaf : 0) |
                        (Fixed ? BtreeFixed : 0);
            ApfsUtil.WriteU16(Node, 0x20, (ushort)Flags);
            ApfsUtil.WriteU16(Node, 0x22, (ushort)Level);
            ApfsUtil.WriteU32(Node, 0x24, (uint)Count);
            ApfsUtil.WriteU16(Node, 0x28, 0);
            ApfsUtil.WriteU16(Node, 0x2A, (ushort)TocLen);
            ApfsUtil.WriteU16(Node, 0x2C, (ushort)KeySum);
            ApfsUtil.WriteU16(Node, 0x2E, (ushort)FreeLen);
            ApfsUtil.WriteU16(Node, 0x30, 0xFFFF);
            ApfsUtil.WriteU16(Node, 0x32, 0);
            ApfsUtil.WriteU16(Node, 0x34, 0xFFFF);
            ApfsUtil.WriteU16(Node, 0x36, 0);

            int KeyPos = KeyStart;
            int ValPos = DataStart;
            int ValEnd = BlockSize - Footer;
            for (int I = 0; I < Count; I++)
            {
                var R = Recs[I];
                int T = BtreeNodeHeaderSize + I * (Fixed ? 4 : 8);
                ApfsUtil.WriteU16(Node, T, (ushort)(KeyPos - KeyStart));
                if (Fixed)
                {
                    ApfsUtil.WriteU16(Node, T + 2, (ushort)(ValEnd - ValPos));
                }
                else
                {
                    ApfsUtil.WriteU16(Node, T + 2, (ushort)R.Key.Length);
                    ApfsUtil.WriteU16(Node, T + 4, (ushort)(ValEnd - ValPos));
                    ApfsUtil.WriteU16(Node, T + 6, (ushort)R.Value.Length);
                }

                Array.Copy(R.Key, 0, Node, KeyPos, R.Key.Length);
                KeyPos += R.Key.Length;

                Array.Copy(R.Value, 0, Node, ValPos, R.Value.Length);
                ValPos += R.Value.Length;
            }

            if (IsRoot)
            {
                int Info = BlockSize - BtreeInfoSize;
                uint FooterFlags;
                uint KeySize = 0;
                uint ValSize = 0;
                if (Fixed)
                {
                    FooterFlags = 0x10;                     // object map: physical
                    KeySize = 16;
                    ValSize = 16;
                }
                else if (Subtype == TypeBlockrefTree)
                    FooterFlags = 0x50;
                else
                    FooterFlags = 0x40;

                ApfsUtil.WriteU32(Node, Info, FooterFlags);
                ApfsUtil.WriteU32(Node, Info + 4, BlockSize);
                ApfsUtil.WriteU32(Node, Info + 8, KeySize);
                ApfsUtil.WriteU32(Node, Info + 12, ValSize);
                ApfsUtil.WriteU32(Node, Info + 16, (uint)LongestKey);
                ApfsUtil.WriteU32(Node, Info + 20, (uint)LongestVal);
                ApfsUtil.WriteU64(Node, Info + 24, KeyCount);
                ApfsUtil.WriteU64(Node, Info + 32, NodeCount);
            }

            WriteObjectHeader(Node, 0, BlockSize, Oid, ObjType, Subtype);
            Blit(Img, BlockNo, Node);
        }

        private static void WriteEmptyBtree(byte[] Img, ulong Bno, ulong Oid, uint Type,
            uint Subtype, bool Fixed, int TocLen, uint InfoFlags, int KeySize, int ValSize,
            int LongestKey, int LongestVal)
        {
            var Node = new byte[BlockSize];
            ApfsUtil.WriteU16(Node, 0x20,
                (ushort)(BtreeRoot | BtreeLeaf | (Fixed ? BtreeFixed : 0)));
            ApfsUtil.WriteU16(Node, 0x22, 0);
            ApfsUtil.WriteU32(Node, 0x24, 0);
            ApfsUtil.WriteU16(Node, 0x28, 0);
            ApfsUtil.WriteU16(Node, 0x2A, (ushort)TocLen);
            ApfsUtil.WriteU16(Node, 0x2C, 0);
            ApfsUtil.WriteU16(Node, 0x2E,
                (ushort)(BlockSize - BtreeNodeHeaderSize - TocLen - BtreeInfoSize));
            ApfsUtil.WriteU16(Node, 0x30, 0xFFFF);
            ApfsUtil.WriteU16(Node, 0x32, 0);
            ApfsUtil.WriteU16(Node, 0x34, 0xFFFF);
            ApfsUtil.WriteU16(Node, 0x36, 0);

            int Info = BlockSize - BtreeInfoSize;
            ApfsUtil.WriteU32(Node, Info, InfoFlags);
            ApfsUtil.WriteU32(Node, Info + 4, BlockSize);
            ApfsUtil.WriteU32(Node, Info + 8, (uint)KeySize);
            ApfsUtil.WriteU32(Node, Info + 12, (uint)ValSize);
            ApfsUtil.WriteU32(Node, Info + 16, (uint)LongestKey);
            ApfsUtil.WriteU32(Node, Info + 20, (uint)LongestVal);
            ApfsUtil.WriteU64(Node, Info + 24, 0);
            ApfsUtil.WriteU64(Node, Info + 32, 1);

            WriteObjectHeader(Node, 0, BlockSize, Oid, Type, Subtype);
            Blit(Img, checked((int)Bno), Node);
        }

        // --------------------------------------------------------------- layout

        private void WriteInternalPoolBitmap(byte[] Img, BuildPlan P)
        {
            var Bmap = new byte[P.IpBmSize * BlockSize];
            MarkIpBitmap(Bmap, 0, P.UsedChunksEnd);
            MarkIpBitmap(Bmap, P.FirstCib - P.IpBase, P.Cibs);
            if (P.Cabs > 0)
                MarkIpBitmap(Bmap, P.FirstCab - P.IpBase, P.Cabs);
            Array.Copy(Bmap, 0, Img, P.IpBmapBase * BlockSize, Bmap.Length);
        }

        private static void MarkIpBitmap(byte[] Bitmap, int Start, int Length)
        {
            for (int I = Start; I < Start + Length; I++)
                Bitmap[I >> 3] |= (byte)(1 << (I & 7));
        }

        private void WriteChunkBitmaps(byte[] Img, BuildPlan P)
        {
            for (int Chunk = 0; Chunk < P.UsedChunksEnd; Chunk++)
            {
                int Start = Chunk * BlocksPerChunk;
                int Count = Math.Min(BlocksPerChunk, P.Blocks - Start);
                int Base = (P.IpBase + Chunk) * BlockSize;
                for (int I = 0; I < Count; I++)
                    if (IsUsed(P, Start + I))
                        Img[Base + (I >> 3)] |= (byte)(1 << (I & 7));
            }
        }

        private void WriteChunkInfoBlocks(byte[] Img, BuildPlan P)
        {
            int ChunksPerCib = (BlockSize - CibHeaderSize) / ChunkInfoSize;
            int CibsPerCab = (BlockSize - CibAddrHeaderSize) / 8;
            int Chunk = 0;

            for (int CibIndex = 0; CibIndex < P.Cibs; CibIndex++)
            {
                var Cib = new byte[BlockSize];
                ApfsUtil.WriteU32(Cib, 0x20, (uint)CibIndex);
                int Pos = 0x28;
                int Count = 0;
                for (int I = 0; (I < ChunksPerCib) && (Chunk < P.Chunks); I++, Chunk++)
                {
                    long Start = (long)Chunk * BlocksPerChunk;
                    int BlockCount = (int)Math.Min(BlocksPerChunk, P.Blocks - Start);
                    int Used = P.ChunkUsed[Chunk];

                    ApfsUtil.WriteU64(Cib, Pos, Xid);
                    ApfsUtil.WriteU64(Cib, Pos + 8, (ulong)Start);
                    ApfsUtil.WriteU32(Cib, Pos + 16, (uint)BlockCount);
                    ApfsUtil.WriteU32(Cib, Pos + 20, (uint)(BlockCount - Used));
                    if (Chunk < P.UsedChunksEnd)
                        ApfsUtil.WriteU64(Cib, Pos + 24, (ulong)(P.IpBase + Chunk));
                    Pos += ChunkInfoSize;
                    Count++;
                }

                ApfsUtil.WriteU32(Cib, 0x24, (uint)Count);
                WriteObjectHeader(Cib, 0, BlockSize, (ulong)(P.FirstCib + CibIndex),
                    ObjPhysical | TypeSpacemanCib, 0);
                Blit(Img, P.FirstCib + CibIndex, Cib);
            }

            if (P.Cabs > 0)
            {
                int Index = 0;
                for (int CabIndex = 0; CabIndex < P.Cabs; CabIndex++)
                {
                    var Cab = new byte[BlockSize];
                    ApfsUtil.WriteU32(Cab, 0x20, (uint)CabIndex);
                    int I;
                    for (I = 0; (I < CibsPerCab) && (Index < P.Cibs); I++, Index++)
                        ApfsUtil.WriteU64(Cab, 0x28 + I * 8, (ulong)(P.FirstCib + Index));
                    ApfsUtil.WriteU32(Cab, 0x24, (uint)I);
                    WriteObjectHeader(Cab, 0, BlockSize, (ulong)(P.FirstCab + CabIndex),
                        ObjPhysical | 0x06, 0);
                    Blit(Img, P.FirstCab + CabIndex, Cab);
                }
            }
        }

        private void WriteFileData(byte[] Img, Volume V)
        {
            var Queue = new Queue<Node>();
            Queue.Enqueue(V.Root);
            Queue.Enqueue(V.Private);
            while (Queue.Count > 0)
            {
                var N = Queue.Dequeue();
                if (N.IsRegular && (N.Content != null))
                    WriteContent(Img, N.Content, N.Extents);

                foreach (var S in N.XattrStreams)
                    WriteContent(Img, S.Value, S.Extents);

                foreach (var C in N.Children)
                    Queue.Enqueue(C);
            }
        }

        private static void WriteContent(byte[] Img, byte[] Content, List<Extent> Extents)
        {
            foreach (var E in Extents)
            {
                long Left = (long)E.Blocks * BlockSize;
                long Source = E.Logical;
                long Destination = (long)E.Paddr * BlockSize;
                while (Left > 0)
                {
                    int Take = (int)Math.Min(Left, BlockSize);
                    long Available = Math.Max(0,
                        Math.Min(Take, Content.LongLength - Source));
                    if (Available > 0)
                        Array.Copy(Content, Source, Img, Destination, Available);
                    Source += Take;
                    Destination += Take;
                    Left -= Take;
                }
            }
        }

        // -------------------------------------------------------------- helpers

        private static int CpointDescBlocks(int Blocks)
        {
            if (Blocks < 512 * 1024 / 4)
                return 8;
            if (Blocks < 1024 * 1024 / 4)
                return 12;
            if (Blocks < 50 * 1024 * 1024 / 4)
            {
                uint Off512M = (uint)((Blocks - 1024 * 1024 / 4) / (512 * 1024 / 4));
                return 20 + (int)(60 * Off512M / 23);
            }

            return 280;
        }

        private static int CpointDataBlocks(int Blocks)
        {
            if (Blocks < 4545)
                return 52;
            if (Blocks < 13633)
                return 124;
            if (Blocks < 36353)
                return 160 + 36 * ((Blocks - 13633) / 4544);
            if (Blocks < 131777)
                return 308 + 4 * ((Blocks - 36353) / 4544);
            if (Blocks < 262144)
                return 648 + 4 * ((Blocks - 131777) / 4544);
            if (Blocks == 262144)
                return 992;
            if (Blocks < 1048576)
            {
                int Off512M = (Blocks - 262144) / 131072;
                long Base = 261280L + (long)Off512M * 131776L;
                return 1248 + 488 * Off512M + 4 * (int)(((long)Blocks - Base) / 2272);
            }
            if (Blocks < 4063232)
                return 4112 + 256 * ((Blocks - 1048576) / 131072);

            return 27672;
        }

        private static ushort IpFreeQueueNodeLimit(ulong Chunks)
        {
            int Res = (int)(3 * (Chunks + 751) / 1127) - 1;
            if (Res == 2)
                Res = 3;
            return (ushort)Math.Max(Res, 1);
        }

        private static ushort MainFreeQueueNodeLimit(ulong Blocks)
        {
            long Res;
            if (Blocks < 0x40000)
                Res = 1 + (long)(Blocks - 1) / 4544;
            else if (Blocks < 0x100000)
                Res = 116 + ((long)Blocks - 261281) / 2272;
            else
                Res = 512;

            if (Res == 2)
                Res = 3;
            return (ushort)Math.Max(Res, 1);
        }

        private static uint MaxVolumes(long Size)
        {
            uint Res = (uint)((Size + (512L * 1024 * 1024) - 1) / (512L * 1024 * 1024));
            if (Res < 1)
                Res = 1;
            if (Res > 100)
                Res = 100;
            return Res;
        }

        private static void WriteObjectHeader(byte[] Block, int Offset, int Size, ulong Oid,
            uint Type, uint Subtype)
        {
            ApfsUtil.WriteU64(Block, Offset + 8, Oid);
            ApfsUtil.WriteU64(Block, Offset + 16, Xid);
            ApfsUtil.WriteU32(Block, Offset + 24, Type);
            ApfsUtil.WriteU32(Block, Offset + 28, Subtype);
            ApfsUtil.WriteU64(Block, Offset + 0,
                ApfsUtil.Fletcher64(Block, Offset + 8, Size - 8));
        }

        private static void WriteCheckpointMapEntry(byte[] Block, int Offset, uint Type,
            uint Subtype, int Size, ulong Oid, ulong Paddr)
        {
            ApfsUtil.WriteU32(Block, Offset, Type);
            ApfsUtil.WriteU32(Block, Offset + 4, Subtype);
            ApfsUtil.WriteU32(Block, Offset + 8, (uint)Size);
            ApfsUtil.WriteU32(Block, Offset + 12, 0);
            ApfsUtil.WriteU64(Block, Offset + 16, 0);
            ApfsUtil.WriteU64(Block, Offset + 24, Oid);
            ApfsUtil.WriteU64(Block, Offset + 32, Paddr);
        }

        private static void Blit(byte[] Img, int Block, byte[] Data) =>
            Array.Copy(Data, 0, Img, Block * BlockSize, Data.Length);

        private static ulong NowNanos()
        {
            long Ticks = DateTime.UtcNow.Ticks - 621355968000000000L;
            return (ulong)(Ticks * 100);
        }

        private static ulong ToNanos(DateTime Value)
        {
            var Utc = (Value.Kind == DateTimeKind.Unspecified)
                ? DateTime.SpecifyKind(Value, DateTimeKind.Utc)
                : Value.ToUniversalTime();
            long Ticks = Utc.Ticks - 621355968000000000L;
            return (ulong)(Ticks * 100);
        }

        private static void WriteUuid(byte[] Raw, int Offset)
        {
            var Uuid = Guid.NewGuid().ToByteArray();
            Array.Copy(Uuid, 0, Raw, Offset, 16);
        }
    }
}
