using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFs.Filesystem.Apfs
{
    /// <summary>A decoded APFS catalog key.</summary>
    internal struct ApfsKey
    {
        public ulong ObjectId;
        public int Type;
        public ulong Logical;
        public string Name;
    }

    internal sealed class ApfsInode
    {
        public ulong Id;
        public ulong ParentId;
        public ulong PrivateId;
        public ushort Mode;
        public uint Uid;
        public uint Gid;
        /// <summary>
        /// <c>nchildren_or_nlink</c>: the child count for directories, the hard link
        /// count for every other type.  Directories are never hard linked.
        /// </summary>
        public uint LinkCount;
        public long Size;
        public uint Rdev;
        public bool HasRdev;
        public long CreateTime;
        public long ModTime;

        public bool IsDirectory => (Mode & 0xF000) == 0x4000;
        public bool IsRegular => (Mode & 0xF000) == 0x8000;
        public bool IsSymlink => (Mode & 0xF000) == 0xA000;
        public bool IsCharacter => (Mode & 0xF000) == 0x2000;
        public bool IsBlock => (Mode & 0xF000) == 0x6000;
        public bool IsFifo => (Mode & 0xF000) == 0x1000;
        public bool IsSocket => (Mode & 0xF000) == 0xC000;
    }

    internal sealed class ApfsDirEntry
    {
        public ulong Parent;
        public string Name;
        public ulong Child;
        public ushort Flags;
    }

    internal sealed class ApfsExtent
    {
        public ulong Logical;
        public ulong Length;
        public ulong Paddr;
        public ulong CryptoId;
    }

    internal sealed class ApfsXattr
    {
        public ulong ObjectId;
        public string Name;
        public ushort Flags;
        public byte[] Data;
        public ulong StreamId;
        public long StreamSize;

        public bool IsStream => (Flags & 0x1) != 0;
    }

    /// <summary>
    /// APFS container/volume reader.
    ///
    /// Supports the container superblock and checkpoints, the container and
    /// volume object maps, catalog (fs) trees with inode, directory, file
    /// extent, data stream and extended attribute records, extended attributes
    /// stored as data streams, and symlinks stored in the
    /// <c>com.apple.fs.symlink</c> attribute.
    ///
    /// A container with a single volume is exposed directly, exactly like a
    /// single-volume image.  A container with several volumes is exposed
    /// through a synthetic root directory (mode 0755) that has one directory
    /// per volume; file/directory access below such a directory is routed to
    /// that volume's catalog tree.
    ///
    /// Encryption, snapshots and clones are not provided; they are reported
    /// through <see cref="IsComplete"/> where they affect the loaded data.
    /// </summary>
    public sealed class ApfsReader : IFilesystemReader, IRootFsInfo, IReadCompleteness, IDirectoryIdentity, IRootXattrs
    {
        public const int BlockSize = 4096;
        public const ulong RootInodeNumber = 2;
        public const ulong PrivateDirInodeNumber = 3;

        private const uint NxMagic = 0x4253584E;      // 'NXSB'
        private const uint VolumeMagic = 0x42535041;  // 'APSB'

        private const int ObjHeaderSize = 0x20;
        private const int BtreeNodeHeaderSize = 0x38;
        private const int BtreeInfoSize = 40;

        private const int DirRecType = 9;
        private const int InodeType = 3;
        private const int FileExtentType = 8;
        private const int XattrType = 4;
        private const int DstreamType = 6;

        private const int MaxVolumes = 100;

        private const string SymlinkXattr = "com.apple.fs.symlink";

        private readonly byte[] Data;
        private readonly int VolumeBlockSize;
        private readonly ulong BlockCount;

        private bool Loaded;
        private bool CompleteState = true;
        private ulong ContainerXid = 1;
        private int DeclaredVolumeCount;

        private readonly List<VolumeReader> Volumes = new List<VolumeReader>();

        public bool IsComplete
        {
            get
            {
                EnsureLoaded();
                return CompleteState;
            }
        }

        /// <summary>Number of volumes in the container.</summary>
        public int VolumeCount
        {
            get { EnsureLoaded(); return Volumes.Count; }
        }

        /// <summary>Synthetic directory names of all volumes (one per volume).</summary>
        public string[] VolumeNames
        {
            get
            {
                EnsureLoaded();
                var Res = new string[Volumes.Count];
                for (int I = 0; I < Volumes.Count; I++)
                    Res[I] = Volumes[I].DirName;
                return Res;
            }
        }

        public string VolumeName
        {
            get
            {
                EnsureLoaded();
                return (Volumes.Count > 0) ? Volumes[0].Label : "";
            }
        }

        public int BlockSizeValue => VolumeBlockSize;

        public ulong BlockCountValue => BlockCount;

        public ulong VolumeXidValue
        {
            get { EnsureLoaded(); return ContainerXid; }
        }

        public ulong VolumeOidValue
        {
            get { EnsureLoaded(); return (Volumes.Count > 0) ? Volumes[0].VolumeOid : 0; }
        }

        public ulong RootInode => RootInodeNumber;

        public ulong PrivateDirInode => PrivateDirInodeNumber;

        public int InodeCount
        {
            get
            {
                EnsureLoaded();
                int Res = 0;
                foreach (var V in Volumes)
                    Res += V.Inodes.Count;
                return Res;
            }
        }

        public int DirectoryEntryCount
        {
            get
            {
                EnsureLoaded();
                int Res = 0;
                foreach (var V in Volumes)
                    Res += V.Entries.Count;
                return Res;
            }
        }

        public bool HasPrivateDir
        {
            get
            {
                EnsureLoaded();
                foreach (var V in Volumes)
                    if (V.Inodes.ContainsKey(PrivateDirInodeNumber))
                        return true;
                return false;
            }
        }

        // --------------------------------------------------------------- detect

        /// <summary>Check a buffer for an APFS container superblock.</summary>
        public static bool IsApfs(byte[] Raw)
        {
            if ((Raw == null) || (Raw.Length < ObjHeaderSize + 16))
                return false;

            if (ApfsUtil.ReadU32(Raw, 0x20) != NxMagic)
                return false;

            uint BSize = ApfsUtil.ReadU32(Raw, 0x24);
            ulong BCount = ApfsUtil.ReadU64(Raw, 0x28);
            if ((BSize < 512) || (BSize > 65536) || ((BSize & (BSize - 1)) != 0))
                return false;

            return BCount > 0;
        }

        // ------------------------------------------------------------ construct

        public ApfsReader(byte[] Raw)
        {
            if (Raw == null)
                throw new ArgumentNullException(nameof(Raw));

            Data = Raw;
            if ((Raw.Length < ObjHeaderSize + 8) || (ApfsUtil.ReadU32(Raw, 0x20) != NxMagic))
                throw new InvalidOperationException("APFS container superblock signature is missing");

            VolumeBlockSize = (int)ApfsUtil.ReadU32(Raw, 0x24);
            if ((VolumeBlockSize < 512) || (VolumeBlockSize > 65536) || ((VolumeBlockSize & (VolumeBlockSize - 1)) != 0))
                throw new InvalidOperationException("APFS container has an invalid block size");

            BlockCount = ApfsUtil.ReadU64(Raw, 0x28);
            if (BlockCount == 0)
                throw new InvalidOperationException("APFS container is empty");
        }

        /// <summary>Read the volume label only (used by detection helpers).</summary>
        public static string ReadVolumeLabel(byte[] Raw)
        {
            try
            {
                return new ApfsReader(Raw).VolumeName;
            }
            catch
            {
                return null;
            }
        }

        private bool EnsureLoaded()
        {
            if (Loaded)
                return true;

            Loaded = true;
            if (!LoadContainer())
                return false;

            foreach (var V in Volumes)
                V.LoadCatalog();

            return true;
        }

        private void MarkIncomplete() => CompleteState = false;

        // ------------------------------------------------------------ container

        private bool LoadContainer()
        {
            int Need = Math.Min(Data.Length, Math.Max(VolumeBlockSize, 0x580));
            if (Need < 0x40)
            {
                MarkIncomplete();
                return false;
            }

            ulong BestXid = ApfsUtil.ReadU64(Data, 0x10);
            byte[] Nx = Slice(Data, 0, Need);

            // Look for a more recent checkpoint superblock in the descriptor area.
            uint DescBlocks = ApfsUtil.ReadU32(Data, 0x68);
            ulong DescBase = ApfsUtil.ReadU64(Data, 0x70);
            for (uint I = 0; I < DescBlocks; I++)
            {
                ulong Bno = DescBase + I;
                if (!BlockInRange(Bno))
                    break;

                int Off = BlockOffset(Bno);
                if ((ApfsUtil.ReadU32(Data, Off + 0x20) != NxMagic) ||
                    !ApfsUtil.HasValidChecksum(Data, Off, VolumeBlockSize))
                    continue;

                ulong Xid = ApfsUtil.ReadU64(Data, Off + 0x10);
                if (Xid > BestXid)
                {
                    BestXid = Xid;
                    Nx = Slice(Data, Off, Need);
                }
            }

            ContainerXid = BestXid;

            ulong ContainerOmap = ApfsUtil.ReadU64(Nx, 0xA0);
            Dictionary<ulong, ulong> ContainerMap = ReadOmap(ContainerOmap, ContainerXid, null);

            // Collect the volume ids.  Newer containers keep a count in
            // nx_fs_cnt; the array itself stops at the first unused slot, but
            // tolerate holes the way apfsck does.
            var Oids = new List<ulong>();
            for (int I = 0; I < MaxVolumes; I++)
            {
                ulong Oid = ApfsUtil.ReadU64(Nx, 0xB8 + I * 8);
                Oids.Add(Oid);
                if (Oid != 0)
                    DeclaredVolumeCount++;
            }

            for (int I = 0; I < Oids.Count; I++)
            {
                ulong FsOid = Oids[I];
                if (FsOid == 0)
                    continue;

                ulong VolumeBlock;
                if (!ResolveOid(ContainerMap, FsOid, out VolumeBlock))
                {
                    // Some containers store the volume superblock as a physical object.
                    if (BlockInRange(FsOid) &&
                        IsVolumeBlock(ApfsUtil.ReadU32(Data, BlockOffset(FsOid) + 0x20)))
                        VolumeBlock = FsOid;
                    else
                    {
                        MarkIncomplete();
                        continue;
                    }
                }

                if (!BlockInRange(VolumeBlock))
                {
                    MarkIncomplete();
                    continue;
                }

                int VOff = BlockOffset(VolumeBlock);
                if (!IsVolumeBlock(ApfsUtil.ReadU32(Data, VOff + 0x20)))
                {
                    MarkIncomplete();
                    continue;
                }

                var Volume = new VolumeReader(this, I, FsOid, VolumeBlock, ContainerXid);
                Volumes.Add(Volume);
            }

            if (Volumes.Count == 0)
            {
                MarkIncomplete();
                return false;
            }

            AssignDirectoryNames();
            return true;
        }

        private void AssignDirectoryNames()
        {
            var Used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var V in Volumes)
            {
                string Name = SanitizeDirectoryName(V.Label);
                if ((Name.Length == 0) || Used.Contains(Name))
                {
                    int N = V.Index + 1;
                    do
                    {
                        Name = "volume" + N.ToString();
                        N++;
                    }
                    while (Used.Contains(Name));
                }

                V.DirName = Name;
                Used.Add(Name);
            }
        }

        private static string SanitizeDirectoryName(string Label)
        {
            if (string.IsNullOrEmpty(Label))
                return "";

            var Text = new StringBuilder(Label.Length);
            foreach (char C in Label)
                Text.Append(((C == '/') || (C == '\0')) ? '_' : C);

            string Res = Text.ToString();
            return (Res.Trim().Length == 0) ? "" : Res;
        }

        private static bool IsVolumeBlock(uint Magic) => Magic == VolumeMagic;

        private bool BlockInRange(ulong Bno) =>
            (Bno < BlockCount) && ((Bno + 1) * (ulong)VolumeBlockSize <= (ulong)Data.Length + (ulong)VolumeBlockSize);

        private int BlockOffset(ulong Bno) => checked((int)(Bno * (ulong)VolumeBlockSize));

        private static byte[] Slice(byte[] Src, int Offset, int Length)
        {
            var Res = new byte[Length];
            Array.Copy(Src, Offset, Res, 0, Length);
            return Res;
        }

        // ----------------------------------------------------------------- omap

        /// <summary>Read an object map B-tree into an oid to physical block map.</summary>
        private Dictionary<ulong, ulong> ReadOmap(ulong OmapPaddr, ulong MaxXid, VolumeReader Volume)
        {
            var Res = new Dictionary<ulong, ulong>();
            if (OmapPaddr == 0)
                return Res;

            if (!BlockInRange(OmapPaddr))
            {
                MarkIncomplete();
                return Res;
            }

            int Off = BlockOffset(OmapPaddr);
            if (ApfsUtil.ReadU32(Data, Off + 0x18) != 0x4000000B)
            {
                MarkIncomplete();
                return Res;
            }

            ulong TreeOid = ApfsUtil.ReadU64(Data, Off + 0x30);
            if (TreeOid == 0)
                return Res;

            var Seen = new HashSet<ulong>();
            CollectTree(TreeOid, false, false, Seen, Volume,
                (Key, Val) =>
                {
                    if (Val.Length < 16)
                        return;

                    ulong Oid = ApfsUtil.ReadU64(Key, 0);
                    ulong Xid = (Key.Length >= 16) ? ApfsUtil.ReadU64(Key, 8) : 0;
                    uint Flags = ApfsUtil.ReadU32(Val, 0);
                    if ((Flags & 0x1) != 0)     // OMAP_VAL_DELETED
                        return;

                    if (Xid > MaxXid)
                        return;

                    ulong Paddr = ApfsUtil.ReadU64(Val, 8);
                    Res[Oid] = Paddr;
                });

            return Res;
        }

        private static bool ResolveOid(Dictionary<ulong, ulong> Map, ulong Oid, out ulong Paddr)
        {
            if ((Map != null) && Map.TryGetValue(Oid, out Paddr))
                return true;

            Paddr = 0;
            return false;
        }

        // ---------------------------------------------------------------- btree

        /// <summary>Enumerate all leaf records of a B-tree.</summary>
        private void CollectTree(ulong RootOid, bool VirtualTree, bool Catalog,
            HashSet<ulong> Seen, VolumeReader Volume, Action<byte[], byte[]> OnRecord)
        {
            if (!EnsureRootBlock(RootOid, VirtualTree, Volume, out ulong Root))
                return;

            if (!BlockInRange(Root))
            {
                MarkIncomplete();
                return;
            }

            int Info = BlockOffset(Root) + VolumeBlockSize - BtreeInfoSize;
            int KeySize = (int)ApfsUtil.ReadU32(Data, Info + 8);
            int ValSize = (int)ApfsUtil.ReadU32(Data, Info + 12);
            CollectNode(Root, true, VirtualTree, Catalog, Seen, Volume, OnRecord, 0, KeySize, ValSize);
        }

        private bool EnsureRootBlock(ulong RootOid, bool VirtualTree, VolumeReader Volume, out ulong Paddr)
        {
            Paddr = RootOid;
            if (!VirtualTree)
                return BlockInRange(Paddr);

            Dictionary<ulong, ulong> Map = Volume?.VolumeOmap();
            if ((Map != null) && Map.TryGetValue(RootOid, out ulong Resolved))
            {
                Paddr = Resolved;
                return BlockInRange(Paddr);
            }

            // A few tools store virtual tree roots physically.
            return BlockInRange(Paddr);
        }

        private void CollectNode(ulong Paddr, bool IsRoot, bool VirtualTree, bool Catalog,
            HashSet<ulong> Seen, VolumeReader Volume, Action<byte[], byte[]> OnRecord,
            int Depth, int KeySize, int ValSize)
        {
            if ((Depth > 32) || !Seen.Add(Paddr) || !BlockInRange(Paddr))
            {
                MarkIncomplete();
                return;
            }

            int Off = BlockOffset(Paddr);
            if (!ApfsUtil.HasValidChecksum(Data, Off, VolumeBlockSize))
                MarkIncomplete();

            int Flags = ApfsUtil.ReadU16(Data, Off + 0x20);
            uint NKeys = ApfsUtil.ReadU32(Data, Off + 0x24);
            int Level = ApfsUtil.ReadU16(Data, Off + 0x22);
            int TableLen = ApfsUtil.ReadU16(Data, Off + 0x2A);
            bool Fixed = (Flags & 0x4) != 0;

            if (NKeys > 100000)
            {
                MarkIncomplete();
                return;
            }

            int InfoSize = IsRoot ? BtreeInfoSize : 0;
            int ValEnd = Off + VolumeBlockSize - InfoSize;
            int KeyStart = Off + BtreeNodeHeaderSize + TableLen;

            for (uint I = 0; I < NKeys; I++)
            {
                int KOff, KLen, VOff, VLen;
                if (Fixed)
                {
                    int T = Off + BtreeNodeHeaderSize + (int)I * 4;
                    KOff = ApfsUtil.ReadU16(Data, T);
                    VOff = ApfsUtil.ReadU16(Data, T + 2);
                    KLen = KeySize;
                    VLen = ValSize;
                }
                else
                {
                    int T = Off + BtreeNodeHeaderSize + (int)I * 8;
                    KOff = ApfsUtil.ReadU16(Data, T);
                    KLen = ApfsUtil.ReadU16(Data, T + 2);
                    VOff = ApfsUtil.ReadU16(Data, T + 4);
                    VLen = ApfsUtil.ReadU16(Data, T + 6);
                }

                if ((KOff < 0) || (KLen <= 0) || (KeyStart + KOff + KLen > Off + VolumeBlockSize) ||
                    (VLen < 0) || (ValEnd - VOff < Off) || (ValEnd - VOff + VLen > ValEnd))
                {
                    MarkIncomplete();
                    continue;
                }

                int KPos = KeyStart + KOff;
                int VPos = ValEnd - VOff;
                if (VPos < 0)
                {
                    MarkIncomplete();
                    continue;
                }

                if (Level > 0)
                {
                    if (VLen < 8)
                    {
                        MarkIncomplete();
                        continue;
                    }

                    ulong Child = ApfsUtil.ReadU64(Data, VPos);
                    ulong ChildPaddr = Child;
                    if (VirtualTree && (Volume?.VolumeOmap() is Dictionary<ulong, ulong> Map) &&
                        Map.TryGetValue(Child, out ulong Resolved))
                        ChildPaddr = Resolved;

                    CollectNode(ChildPaddr, false, VirtualTree, Catalog, Seen, Volume, OnRecord,
                        Depth + 1, KeySize, ValSize);
                }
                else
                {
                    byte[] Key = new byte[KLen];
                    byte[] Val = new byte[VLen];
                    Array.Copy(Data, KPos, Key, 0, KLen);
                    Array.Copy(Data, VPos, Val, 0, VLen);
                    OnRecord(Key, Val);
                }
            }
        }

        // ------------------------------------------------------------ path walk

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

        private bool MultiVolume => (DeclaredVolumeCount > 1) || (Volumes.Count > 1);

        /// <summary>
        /// Map a public path to a volume and a volume-relative path.  The
        /// synthetic container root maps to no volume.
        /// </summary>
        private VolumeReader ResolvePath(string Path, out string Relative)
        {
            string Norm = NormPath(Path);
            Relative = Norm;

            if (!MultiVolume)
                return (Volumes.Count > 0) ? Volumes[0] : null;

            if (Norm == "/")
                return null;

            string Rest = Norm.Substring(1);
            int Slash = Rest.IndexOf('/');
            string Head = (Slash < 0) ? Rest : Rest.Substring(0, Slash);

            foreach (var V in Volumes)
                if (string.Equals(V.DirName, Head, StringComparison.Ordinal))
                {
                    Relative = (Slash < 0) ? "/" : Norm.Substring(1 + Head.Length);
                    return V;
                }

            return null;
        }

        // ------------------------------------------------------ IFilesystemReader

        public byte[] Read(string Path)
        {
            if (!EnsureLoaded())
                return null;

            var V = ResolvePath(Path, out string Relative);
            return V?.Read(Relative);
        }

        public string ReadLink(string Path)
        {
            if (!EnsureLoaded())
                return null;

            var V = ResolvePath(Path, out string Relative);
            return V?.ReadLink(Relative);
        }

        public DeviceInfo ReadDevice(string Path)
        {
            if (!EnsureLoaded())
                return null;

            var V = ResolvePath(Path, out string Relative);
            return V?.ReadDevice(Relative);
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            if (!EnsureLoaded())
                return null;

            string Norm = NormPath(Path);
            if (MultiVolume && (Norm == "/"))
                return SyntheticRootEntries();

            var V = ResolvePath(Norm, out string Relative);
            if (V == null)
                return null;

            string Prefix = MultiVolume ? ("/" + V.DirName) : "";
            return V.ReadDir(Relative, Prefix);
        }

        private FilesystemEntry[] SyntheticRootEntries()
        {
            var Res = new List<FilesystemEntry>();
            foreach (var V in Volumes)
            {
                V.GetRootItem(out uint User, out uint Group, out uint Mode);
                if ((Mode & 0xF000) != 0x4000)
                    Mode = 0x1ED;

                var Entry = new FilesystemEntry(FilesystemItemType.Directory,
                    "/" + V.DirName, User, Group, Mode & 0xFFF, 0);

                var RootXattrs = V.GetRootXattrs();
                if (RootXattrs.Count > 0)
                    Entry.Xattrs = RootXattrs;

                Res.Add(Entry);
            }

            return Res.ToArray();
        }

        // ----------------------------------------------------------- optional

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = 0;
            Group = 0;
            Mode = 0;

            if (!EnsureLoaded())
                return false;

            if (MultiVolume)
            {
                Mode = 0x1ED;
                return true;
            }

            if (Volumes.Count == 0)
                return false;

            return Volumes[0].GetRootItem(out User, out Group, out Mode);
        }

        public Dictionary<string, byte[]> GetRootXattrs()
        {
            var Res = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            if (!EnsureLoaded())
                return Res;

            if (MultiVolume || (Volumes.Count == 0))
                return Res;

            return Volumes[0].GetRootXattrs();
        }

        public string GetDirectoryIdentity(string Path)
        {
            if (!EnsureLoaded())
                return null;

            string Norm = NormPath(Path);
            if (MultiVolume && (Norm == "/"))
                return "apfs:container";

            var V = ResolvePath(Norm, out string Relative);
            if (V == null)
                return null;

            ulong Id = V.Resolve(Relative);
            if (Id == 0)
                return null;

            return MultiVolume ? ("apfs:" + V.Index.ToString() + ":" + Id.ToString())
                : ("apfs:" + Id.ToString());
        }

        /// <summary>
        /// Inode identity reported to the universal model.  Hard links keep one inode but
        /// get several directory records, so every name of an inode reports the same id
        /// (and the inode link count).  Inode numbers are per volume, therefore the
        /// volume index is mixed in when the container exposes several volumes.
        /// </summary>
        private ulong InodeIdentity(int VolumeIndex, ulong Ino) =>
            MultiVolume
                ? (((ulong)(uint)(VolumeIndex + 1) << 48) | (Ino & 0x0000FFFFFFFFFFFFUL))
                : Ino;

        // ---------------------------------------------------------- single volume

        /// <summary>APFS volume state: one catalog tree per volume.</summary>
        private sealed class VolumeReader
        {
            private readonly ApfsReader Owner;

            public readonly int Index;
            public readonly ulong VolumeOid;
            public readonly ulong VolumeBlock;
            public readonly ulong Xid;
            public readonly uint Incompat;
            public readonly string Label;
            public readonly ulong RootTreeOid;
            public readonly ulong VolumeOmapOid;
            public readonly bool HashedDirNames;

            public string DirName = "";

            public readonly Dictionary<ulong, ApfsInode> Inodes =
                new Dictionary<ulong, ApfsInode>();
            public readonly List<ApfsDirEntry> Entries = new List<ApfsDirEntry>();
            public readonly Dictionary<ulong, List<ApfsExtent>> Extents =
                new Dictionary<ulong, List<ApfsExtent>>();
            public readonly Dictionary<ulong, List<ApfsXattr>> Xattrs =
                new Dictionary<ulong, List<ApfsXattr>>();
            public readonly Dictionary<string, ulong> PathCache =
                new Dictionary<string, ulong>(StringComparer.Ordinal);

            private Dictionary<ulong, ulong> OmapCache;

            public VolumeReader(ApfsReader Owner, int Index, ulong VolumeOid,
                ulong VolumeBlock, ulong ContainerXid)
            {
                this.Owner = Owner;
                this.Index = Index;
                this.VolumeOid = VolumeOid;
                this.VolumeBlock = VolumeBlock;

                byte[] Data = Owner.Data;
                int Off = Owner.BlockOffset(VolumeBlock);
                Xid = Math.Max(ContainerXid, ApfsUtil.ReadU64(Data, Off + 0x10));
                Incompat = (uint)ApfsUtil.ReadU64(Data, Off + 0x38);
                Label = ApfsUtil.ReadCString(Data, Off + 0x2C0, 256);
                VolumeOmapOid = ApfsUtil.ReadU64(Data, Off + 0x80);
                RootTreeOid = ApfsUtil.ReadU64(Data, Off + 0x88);

                // Hashed directory keys are used by case-insensitive/normalization
                // insensitive volumes; a fully sensitive volume uses fixed names.
                HashedDirNames = (Incompat & 0x9) != 0;

                if (RootTreeOid == 0)
                    Owner.MarkIncomplete();
            }

            public Dictionary<ulong, ulong> VolumeOmap()
            {
                if (OmapCache == null)
                    OmapCache = Owner.ReadOmap(VolumeOmapOid, Xid, null);

                return OmapCache;
            }

            // ---------------------------------------------------------- catalog

            public void LoadCatalog()
            {
                if (RootTreeOid == 0)
                {
                    Owner.MarkIncomplete();
                    return;
                }

                var Seen = new HashSet<ulong>();
                Owner.CollectTree(RootTreeOid, true, true, Seen, this,
                    (Key, Val) =>
                    {
                        if (Key.Length < 8)
                            return;

                        ApfsKey Parsed = ParseKey(Key);
                        switch (Parsed.Type)
                        {
                            case InodeType:
                                ParseInode(Parsed.ObjectId, Val);
                                break;

                            case DirRecType:
                                if (!string.IsNullOrEmpty(Parsed.Name))
                                {
                                    var Entry = new ApfsDirEntry
                                    {
                                        Parent = Parsed.ObjectId,
                                        Name = Parsed.Name,
                                        Child = (Val.Length >= 8) ? ApfsUtil.ReadU64(Val, 0) : 0,
                                        Flags = (Val.Length >= 18) ? ApfsUtil.ReadU16(Val, 16) : (ushort)0
                                    };
                                    Entries.Add(Entry);
                                }
                                break;

                            case FileExtentType:
                                if (Val.Length >= 24)
                                {
                                    var Ext = new ApfsExtent
                                    {
                                        Logical = Parsed.Logical,
                                        Length = ApfsUtil.ReadU64(Val, 0) & 0x0FFFFFFFFFFFFFFFUL,
                                        Paddr = ApfsUtil.ReadU64(Val, 8),
                                        CryptoId = ApfsUtil.ReadU64(Val, 16)
                                    };

                                    if (!Extents.TryGetValue(Parsed.ObjectId, out List<ApfsExtent> List))
                                    {
                                        List = new List<ApfsExtent>();
                                        Extents[Parsed.ObjectId] = List;
                                    }
                                    List.Add(Ext);
                                }
                                break;

                            case DstreamType:
                                // Dstream id records carry a reference count; the
                                // logical size lives in the inode dstream xfield.
                                break;

                            case XattrType:
                                if (!string.IsNullOrEmpty(Parsed.Name))
                                {
                                    ushort Flags = (Val.Length >= 2) ? ApfsUtil.ReadU16(Val, 0) : (ushort)0;
                                    int Len = (Val.Length >= 4) ? ApfsUtil.ReadU16(Val, 2) : 0;
                                    if (Len > Val.Length - 4)
                                        Len = Val.Length - 4;
                                    var X = new ApfsXattr
                                    {
                                        ObjectId = Parsed.ObjectId,
                                        Name = Parsed.Name,
                                        Flags = Flags,
                                        Data = new byte[Len]
                                    };
                                    if (Len > 0)
                                        Array.Copy(Val, 4, X.Data, 0, Len);

                                    if ((Flags & 0x1) != 0)
                                    {
                                        // The value is a dstream: xattr_obj_id
                                        // followed by the 40-byte dstream struct.
                                        if (Len < 48)
                                        {
                                            Owner.MarkIncomplete();
                                            break;
                                        }

                                        X.StreamId = ApfsUtil.ReadU64(Val, 4);
                                        X.StreamSize = (long)Math.Min(
                                            ApfsUtil.ReadU64(Val, 12), (ulong)long.MaxValue);
                                        X.Data = new byte[0];
                                    }

                                    if (!Xattrs.TryGetValue(Parsed.ObjectId, out List<ApfsXattr> List))
                                    {
                                        List = new List<ApfsXattr>();
                                        Xattrs[Parsed.ObjectId] = List;
                                    }
                                    List.Add(X);
                                }
                                break;
                        }
                    });
            }

            private ApfsKey ParseKey(byte[] Key)
            {
                ulong Header = ApfsUtil.ReadU64(Key, 0);
                var Res = new ApfsKey
                {
                    ObjectId = Header & 0x0FFFFFFFFFFFFFFFUL,
                    Type = (int)(Header >> 60)
                };

                switch (Res.Type)
                {
                    case DirRecType:
                        if (HashedDirNames && (Key.Length >= 12))
                        {
                            uint LenHash = ApfsUtil.ReadU32(Key, 8);
                            int Len = (int)(LenHash & 0x3FF);
                            Res.Name = ReadName(Key, 12, Len);
                        }
                        else if (Key.Length >= 10)
                        {
                            int Len = ApfsUtil.ReadU16(Key, 8);
                            Res.Name = ReadName(Key, 10, Len);
                        }
                        break;

                    case FileExtentType:
                        if (Key.Length >= 16)
                            Res.Logical = ApfsUtil.ReadU64(Key, 8);
                        break;

                    case XattrType:
                        if (Key.Length >= 10)
                        {
                            int Len = ApfsUtil.ReadU16(Key, 8);
                            Res.Name = ReadName(Key, 10, Len);
                        }
                        break;
                }

                return Res;
            }

            private static string ReadName(byte[] Key, int Offset, int Length)
            {
                if ((Length <= 0) || (Offset + Length > Key.Length))
                    return null;

                int End = Offset + Length;
                int Nul = Offset;
                while ((Nul < End) && (Key[Nul] != 0))
                    Nul++;

                return Encoding.UTF8.GetString(Key, Offset, Nul - Offset);
            }

            private void ParseInode(ulong Id, byte[] Val)
            {
                if (Val.Length < 0x5C)
                    return;

                var Inode = new ApfsInode
                {
                    Id = Id,
                    ParentId = ApfsUtil.ReadU64(Val, 0x00),
                    PrivateId = ApfsUtil.ReadU64(Val, 0x08),
                    CreateTime = (long)ApfsUtil.ReadU64(Val, 0x10),
                    ModTime = (long)ApfsUtil.ReadU64(Val, 0x18),
                    Uid = ApfsUtil.ReadU32(Val, 0x48),
                    Gid = ApfsUtil.ReadU32(Val, 0x4C),
                    LinkCount = ApfsUtil.ReadU32(Val, 0x38),
                    Mode = ApfsUtil.ReadU16(Val, 0x50)
                };

                // Extended fields: inode values end with the name and other xfields.
                if (Val.Length >= 0x60)
                {
                    int Count = ApfsUtil.ReadU16(Val, 0x5C);
                    int Used = ApfsUtil.ReadU16(Val, 0x5E);
                    int HeaderPos = 0x60;
                    int DataPos = HeaderPos + Count * 4;
                    int DataEnd = Math.Min(Val.Length, DataPos + Used);
                    for (int I = 0; I < Count; I++)
                    {
                        int H = HeaderPos + I * 4;
                        if (H + 4 > Val.Length)
                            break;

                        int Type = Val[H];
                        int Size = ApfsUtil.ReadU16(Val, H + 2);
                        if ((Type == 8) && (DataPos + Size <= Val.Length) && (Size >= 8))
                            Inode.Size = (long)Math.Min(ApfsUtil.ReadU64(Val, DataPos), (ulong)long.MaxValue);
                        else if ((Type == 14) && (DataPos + Size <= Val.Length) && (Size >= 4))
                        {
                            Inode.Rdev = ApfsUtil.ReadU32(Val, DataPos);
                            Inode.HasRdev = true;
                        }

                        DataPos += (Size + 7) & ~7;
                        if (DataPos > DataEnd)
                            break;
                    }
                }

                Inodes[Id] = Inode;
            }

            // --------------------------------------------------------- path walk

            public ulong Resolve(string Path)
            {
                if (string.IsNullOrEmpty(Path) || (Path == "/"))
                    return RootInodeNumber;

                if (PathCache.TryGetValue(Path, out ulong Cached))
                    return Cached;

                string Normalized = Path.TrimEnd('/');
                if (Normalized.Length == 0)
                    return RootInodeNumber;

                ulong Current = RootInodeNumber;
                foreach (string Part in Normalized.Substring(1).Split('/'))
                {
                    if (Part.Length == 0)
                        continue;

                    if (!Inodes.TryGetValue(Current, out ApfsInode Inode) || !Inode.IsDirectory)
                        return 0;

                    ulong Next = FindChild(Current, Part);
                    if (Next == 0)
                        return 0;

                    Current = Next;
                }

                PathCache[Path] = Current;
                return Current;
            }

            private ulong FindChild(ulong Parent, string Name)
            {
                ulong Res = FindChildExact(Parent, Name);
                if ((Res == 0) && (Parent == RootInodeNumber))
                    Res = FindChildExact(1, Name);

                return Res;
            }

            private ulong FindChildExact(ulong Parent, string Name)
            {
                foreach (var Entry in Entries)
                    if ((Entry.Parent == Parent) && (Entry.Name == Name) && (Entry.Child != 0))
                        return Entry.Child;

                return 0;
            }

            // ------------------------------------------------------------ content

            public byte[] Read(string Path)
            {
                ulong Id = Resolve(Path);
                if (Id == 0)
                    return null;

                if (!Inodes.TryGetValue(Id, out ApfsInode Inode) || !Inode.IsRegular)
                    return null;

                return ReadFileData(Id, Inode.Size);
            }

            private byte[] ReadFileData(ulong Id, long Size)
            {
                if (Size < 0)
                {
                    Owner.MarkIncomplete();
                    return null;
                }
                if (Size > int.MaxValue)
                {
                    Owner.MarkIncomplete();
                    return null;
                }

                var Res = new byte[Size];
                if (Size == 0)
                    return Res;

                if (!Extents.TryGetValue(Id, out List<ApfsExtent> List))
                {
                    Owner.MarkIncomplete();
                    return Res;
                }

                List.Sort((A, B) => A.Logical.CompareTo(B.Logical));
                foreach (var Ext in List)
                {
                    if (Ext.Logical >= (ulong)Size)
                        continue;

                    if (Ext.CryptoId != 0)
                    {
                        Owner.MarkIncomplete();
                        continue;
                    }

                    long Logical = (long)Ext.Logical;
                    long Len = (long)Math.Min(Ext.Length, (ulong)(Size - Logical));
                    long Done = 0;
                    while (Done < Len)
                    {
                        ulong Paddr = Ext.Paddr + (ulong)(Done / Owner.VolumeBlockSize);
                        int InBlock = (int)(Done % Owner.VolumeBlockSize);
                        int Chunk = (int)Math.Min(Owner.VolumeBlockSize - InBlock, Len - Done);
                        if (!Owner.BlockInRange(Paddr))
                        {
                            Owner.MarkIncomplete();
                            break;
                        }

                        Array.Copy(Owner.Data, Owner.BlockOffset(Paddr) + InBlock, Res, Logical + Done, Chunk);
                        Done += Chunk;
                    }
                }

                return Res;
            }

            /// <summary>
            /// Resolve an xattr value; stream-backed values are read from the
            /// extents of their data stream.
            /// </summary>
            private byte[] XattrData(ApfsXattr X)
            {
                if (!X.IsStream)
                    return X.Data;

                if ((X.StreamSize < 0) || (X.StreamSize > int.MaxValue))
                {
                    Owner.MarkIncomplete();
                    return null;
                }

                if (X.StreamSize == 0)
                    return new byte[0];

                if (!Extents.ContainsKey(X.StreamId))
                {
                    Owner.MarkIncomplete();
                    return null;
                }

                return ReadFileData(X.StreamId, X.StreamSize);
            }

            public string ReadLink(string Path)
            {
                ulong Id = Resolve(Path);
                if (Id == 0)
                    return null;

                if (!Inodes.TryGetValue(Id, out ApfsInode Inode) || !Inode.IsSymlink)
                    return null;

                if (Xattrs.TryGetValue(Id, out List<ApfsXattr> List))
                    foreach (var X in List)
                        if (X.Name == SymlinkXattr)
                        {
                            var Data = XattrData(X);
                            return (Data == null) ? null : Encoding.UTF8.GetString(Data);
                        }

                Owner.MarkIncomplete();
                return null;
            }

            public DeviceInfo ReadDevice(string Path)
            {
                ulong Id = Resolve(Path);
                if (Id == 0)
                    return null;

                if (!Inodes.TryGetValue(Id, out ApfsInode Inode) || !Inode.HasRdev)
                    return null;

                uint Rdev = Inode.Rdev;
                uint Major = (Rdev >> 24) & 0xFF;
                uint Minor = Rdev & 0xFFFFFF;
                return new DeviceInfo(Major, Minor);
            }

            public FilesystemEntry[] ReadDir(string Path, string Prefix)
            {
                ulong Id = Resolve(Path);
                if (Id == 0)
                    return null;

                if (!Inodes.TryGetValue(Id, out ApfsInode Dir) || !Dir.IsDirectory)
                    return null;

                var Res = new List<FilesystemEntry>();
                var Seen = new HashSet<string>(StringComparer.Ordinal);
                int Count = 0;

                foreach (var Entry in Entries)
                {
                    if (Entry.Parent != Id)
                        continue;

                    AddEntry(Res, Seen, Path, Prefix, Entry);
                    Count++;
                }

                // An empty APFS root exposes the volume's synthetic entries
                // ("root" and "private-dir"), which live under object id 1.
                if ((Count == 0) && (Id == RootInodeNumber) && (Path == "/"))
                    foreach (var Entry in Entries)
                        if (Entry.Parent == 1)
                            AddEntry(Res, Seen, Path, Prefix, Entry);

                return Res.ToArray();
            }

            private void AddEntry(List<FilesystemEntry> Res, HashSet<string> Seen,
                string DirPath, string Prefix, ApfsDirEntry Entry)
            {
                if (!Seen.Add(Entry.Name))
                    return;

                if (!Inodes.TryGetValue(Entry.Child, out ApfsInode Inode))
                {
                    Owner.MarkIncomplete();
                    return;
                }

                FilesystemItemType Type = Universal.Helper.FsHelper.GetFsNodeType(Inode.Mode);
                if (Type == FilesystemItemType.Unknown)
                {
                    Owner.MarkIncomplete();
                    return;
                }

                string ChildPath = (DirPath == "/")
                    ? (Prefix + "/" + Entry.Name)
                    : (Prefix + DirPath.TrimEnd('/') + "/" + Entry.Name);
                uint Size = (uint)Math.Min(Math.Max(Inode.Size, 0), (long)uint.MaxValue);
                var Result = new FilesystemEntry(Type, ChildPath, Inode.Uid, Inode.Gid,
                    (uint)(Inode.Mode & 0xFFF), Size);

                // Hard links: several directory records resolve to one inode.  Directories
                // store their child count in the same field and are never hard linked.
                Result.InodeId = Owner.InodeIdentity(Index, Inode.Id);
                Result.LinkCount = Inode.IsDirectory
                    ? 1u
                    : Math.Max(1u, Inode.LinkCount);

                if (Inode.ModTime != 0)
                    Result.Modified = ApfsUtil.FromNanos(Inode.ModTime);
                if (Inode.CreateTime != 0)
                    Result.Created = ApfsUtil.FromNanos(Inode.CreateTime);

                if (Xattrs.TryGetValue(Inode.Id, out List<ApfsXattr> List))
                {
                    Dictionary<string, byte[]> Reported = null;
                    foreach (var X in List)
                    {
                        if (X.Name == SymlinkXattr)
                            continue;                   // exposed via ReadLink

                        var Value = XattrData(X);
                        if (Value == null)
                            continue;

                        if (Reported == null)
                            Reported = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                        Reported[X.Name] = Value;
                    }

                    if ((Reported != null) && (Reported.Count > 0))
                        Result.Xattrs = Reported;
                }

                Res.Add(Result);
            }

            // ------------------------------------------------------------ root

            public bool GetRootItem(out uint User, out uint Group, out uint Mode)
            {
                User = 0;
                Group = 0;
                Mode = 0x1ED;

                if (!Inodes.TryGetValue(RootInodeNumber, out ApfsInode Inode))
                    return false;

                User = Inode.Uid;
                Group = Inode.Gid;
                Mode = (uint)(Inode.Mode & 0xFFF);
                return true;
            }

            public Dictionary<string, byte[]> GetRootXattrs()
            {
                var Res = new Dictionary<string, byte[]>(StringComparer.Ordinal);

                if (Xattrs.TryGetValue(RootInodeNumber, out List<ApfsXattr> List))
                    foreach (var X in List)
                        if (X.Name != SymlinkXattr)
                        {
                            var Value = XattrData(X);
                            if (Value != null)
                                Res[X.Name] = Value;
                        }

                return Res;
            }
        }
    }

    /// <summary>APFS primitives shared by the reader and builder.</summary>
    internal static class ApfsUtil
    {
        public static ushort ReadU16(byte[] Raw, int Offset) =>
            (ushort)(Raw[Offset] | (Raw[Offset + 1] << 8));

        public static uint ReadU32(byte[] Raw, int Offset) =>
            (uint)(Raw[Offset] | (Raw[Offset + 1] << 8) | (Raw[Offset + 2] << 16) | (Raw[Offset + 3] << 24));

        public static ulong ReadU64(byte[] Raw, int Offset) =>
            ReadU32(Raw, Offset) | ((ulong)ReadU32(Raw, Offset + 4) << 32);

        public static void WriteU16(byte[] Raw, int Offset, ushort Value)
        {
            Raw[Offset] = (byte)Value;
            Raw[Offset + 1] = (byte)(Value >> 8);
        }

        public static void WriteU32(byte[] Raw, int Offset, uint Value)
        {
            Raw[Offset] = (byte)Value;
            Raw[Offset + 1] = (byte)(Value >> 8);
            Raw[Offset + 2] = (byte)(Value >> 16);
            Raw[Offset + 3] = (byte)(Value >> 24);
        }

        public static void WriteU64(byte[] Raw, int Offset, ulong Value)
        {
            WriteU32(Raw, Offset, (uint)Value);
            WriteU32(Raw, Offset + 4, (uint)(Value >> 32));
        }

        public static string ReadCString(byte[] Raw, int Offset, int Max)
        {
            int End = Math.Min(Raw.Length, Offset + Max);
            int Pos = Offset;
            while ((Pos < End) && (Raw[Pos] != 0))
                Pos++;

            return Encoding.UTF8.GetString(Raw, Offset, Pos - Offset);
        }

        /// <summary>Fletcher-64 checksum over a metadata block (without its checksum field).</summary>
        public static ulong Fletcher64(byte[] Raw, int Offset, int Length)
        {
            const ulong Mod = 0xFFFFFFFF;
            ulong Sum1 = 0;
            ulong Sum2 = 0;

            int End = Offset + (Length & ~3);
            for (int Pos = Offset; Pos < End; Pos += 4)
            {
                Sum1 += ReadU32(Raw, Pos);
                Sum2 += Sum1;
            }

            ulong C1 = (Mod - (Sum1 + Sum2) % Mod) & 0xFFFFFFFF;
            ulong C2 = (Mod - (Sum1 + C1) % Mod) & 0xFFFFFFFF;
            return (C2 << 32) | C1;
        }

        /// <summary>Verify the Fletcher-64 checksum of an object block.</summary>
        public static bool HasValidChecksum(byte[] Raw, int Offset, int BlockSize)
        {
            if ((Offset < 0) || (Offset + BlockSize > Raw.Length) || (BlockSize <= 8))
                return false;

            ulong Stored = ReadU64(Raw, Offset);
            return Stored == Fletcher64(Raw, Offset + 8, BlockSize - 8);
        }

        /// <summary>APFS stores timestamps as nanoseconds since 1970 (signed).</summary>
        internal static DateTime FromNanos(long Nanoseconds)
        {
            try
            {
                var Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                return Epoch.AddTicks(Nanoseconds / 100);
            }
            catch (ArgumentOutOfRangeException)
            {
                return DateTime.MinValue;
            }
        }
    }
}
