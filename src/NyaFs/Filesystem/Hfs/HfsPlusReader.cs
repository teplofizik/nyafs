using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.Filesystem.Hfs
{
    /// <summary>
    /// HFS+ / HFSX (Mac OS Extended) reader.
    ///
    /// Supports the volume header, the catalog B-tree (folders, files and thread
    /// records), the extents overflow B-tree (multi-extent forks) and inline
    /// extended attributes from the attributes B-tree. BSD metadata is mapped
    /// to the universal model: POSIX mode, owner/group, symlinks, character and
    /// block devices, fifos and sockets.
    ///
    /// HFS+ compression (decmpfs) and resource forks are not decoded; resource
    /// forks are ignored and compression attributes are reported as raw xattrs.
    /// </summary>
    public sealed class HfsPlusReader : IFilesystemReader, IRootXattrs
    {
        private const int VolumeHeaderOffset = 1024;
        private const ushort SignatureHfsPlus = 0x482B; // "H+"
        private const ushort SignatureHfsX = 0x4858;    // "HX"
        private const uint RootFolderId = 2;

        private const uint FileTypeMask = 0xF000;
        private const uint FileTypeFifo = 0x1000;
        private const uint FileTypeChar = 0x2000;
        private const uint FileTypeDir = 0x4000;
        private const uint FileTypeBlock = 0x6000;
        private const uint FileTypeReg = 0x8000;
        private const uint FileTypeLink = 0xA000;
        private const uint FileTypeSocket = 0xC000;

        // System file CNIDs from TN1150.
        private const uint ExtentsFileId = 3;
        private const uint CatalogFileId = 4;
        private const uint AttributesFileId = 8;

        /// <summary>
        /// Private metadata folder that holds the hard link inode files. The on-disk name is
        /// four U+0000 characters ("\0\0\0\0HFS+ Private Data"): the UTF-8 form of four U+2400
        /// symbols used by the macOS kernel is converted back to U+0000 when the catalog key is
        /// built, and fsck.hfsplus/TSK look for the NUL form.
        /// </summary>
        private const string PrivateDirName = "\0\0\0\0HFS+ Private Data";

        /// <summary>Alternative spelling of the private folder that some tools write.</summary>
        private const string PrivateDirNameAlt = "\u2400\u2400\u2400\u2400HFS+ Private Data";

        /// <summary>Apple private attribute that stores the first CNID of a link chain.</summary>
        private const string FirstLinkXattrName = "com.apple.system.hfs.firstlink";

        private const uint HardLinkFileType = 0x686C6E6B; // 'hlnk'
        private const uint HardLinkCreator = 0x6866732B;  // 'hfs+'

        private sealed class Extent
        {
            public uint Start;
            public uint Count;
        }

        private sealed class Fork
        {
            public ulong LogicalSize;
            public uint ClumpSize;
            public uint TotalBlocks;
            public readonly List<Extent> Extents = new List<Extent>();
        }

        private sealed class Node
        {
            public string Path;
            public string Name;
            public uint Parent;
            public uint Cnid;
            public bool IsFolder;
            public uint Mode;
            public uint User;
            public uint Group;
            public uint Special;
            public Fork Data;
            public readonly List<Node> Children = new List<Node>();
            public Dictionary<string, byte[]> Xattrs;
            public DateTime Created;
            public DateTime Modified;

            /// <summary>Visible "hlnk"/"hfs+" record that only references an inode file.</summary>
            public bool IsLinkRecord;

            /// <summary>CNID of the inode file a link record points at (hl_linkReference).</summary>
            public uint LinkReference;

            /// <summary>Number of names that reference the inode (bsdInfo.special.linkCount).</summary>
            public uint LinkCount = 1;

            /// <summary>Inode file this link record resolves to, when it was found.</summary>
            public Node LinkTarget;
        }

        private sealed class ExtentRecord
        {
            public uint StartBlock;
            public readonly List<Extent> Extents = new List<Extent>();
        }

        private readonly byte[] Data;
        private readonly uint BlockSize;
        private readonly bool CaseSensitive;
        private readonly Dictionary<string, List<ExtentRecord>> Overflow =
            new Dictionary<string, List<ExtentRecord>>(StringComparer.Ordinal);
        private readonly Dictionary<uint, Node> NodesById = new Dictionary<uint, Node>();
        private readonly Dictionary<string, Node> NodesByPath = new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly Dictionary<uint, Dictionary<string, byte[]>> Attributes =
            new Dictionary<uint, Dictionary<string, byte[]>>();

        private Node Root;

        public string VolumeName { get; private set; }

        public bool IsCaseSensitive => CaseSensitive;

        public HfsPlusReader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!IsHfsPlus(this.Data))
                throw new InvalidOperationException("Not an HFS+ filesystem");

            ushort Signature = ReadBe16(VolumeHeaderOffset);
            CaseSensitive = Signature == SignatureHfsX;

            BlockSize = ReadBe32(VolumeHeaderOffset + 40);

            // The extents B-tree itself must fit into its eight inline extents;
            // otherwise it could never be located (the same assumption the kernel
            // makes).
            var ExtentsFork = ReadForkDescriptor(VolumeHeaderOffset + 192);
            LoadExtentsOverflow(ReadForkBytes(ExtentsFork, ExtentsFileId, false));

            var CatalogFork = ReadForkDescriptor(VolumeHeaderOffset + 272);
            var CatalogBytes = ReadForkBytes(CatalogFork, CatalogFileId);
            if (CatalogBytes.Length < 512)
                throw new InvalidOperationException("HFS+: catalog B-tree is missing");

            var AttributesFork = ReadForkDescriptor(VolumeHeaderOffset + 352);
            LoadAttributes(ReadForkBytes(AttributesFork, AttributesFileId));

            BuildTree(CatalogBytes);
        }

        public byte[] Read(string Path)
        {
            var Node = Resolve(Find(Path));
            if ((Node == null) || Node.IsFolder || (Node.Data == null))
                return null;

            return ReadForkBytes(Node.Data, Node.Cnid);
        }

        public string ReadLink(string Path)
        {
            var Node = Resolve(Find(Path));
            if ((Node == null) || ((Node.Mode & FileTypeMask) != FileTypeLink))
                return null;

            var Bytes = ReadForkBytes(Node.Data, Node.Cnid) ?? Array.Empty<byte>();
            return Encoding.UTF8.GetString(Bytes).TrimEnd('\0');
        }

        public DeviceInfo ReadDevice(string Path)
        {
            var Node = Resolve(Find(Path));
            if (Node == null)
                return null;

            uint Type = Node.Mode & FileTypeMask;
            if ((Type != FileTypeChar) && (Type != FileTypeBlock))
                return null;

            DecodeDevice(Node.Special, out uint Major, out uint Minor);
            return new DeviceInfo(Major, Minor);
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || !Node.IsFolder)
                return Array.Empty<FilesystemEntry>();

            var Result = new List<FilesystemEntry>();
            foreach (var Child in Node.Children)
            {
                var Info = Resolve(Child);
                Result.Add(new FilesystemEntry(
                    GetItemType(Info),
                    Combine(Node.Path, Child.Name),
                    Info.User,
                    Info.Group,
                    GetMode(Info),
                    GetSize(Info))
                {
                    Xattrs = FilterXattrs(Info.Xattrs),
                    Created = Info.Created,
                    Modified = Info.Modified,
                    InodeId = Info.Cnid,
                    LinkCount = GetLinkCount(Info)
                });
            }
            return Result.ToArray();
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = Root?.User ?? 0;
            Group = Root?.Group ?? 0;
            Mode = (Root != null) ? GetMode(Root) : 0x1ED;
            return true;
        }

        public Dictionary<string, byte[]> GetRootXattrs()
        {
            if ((Root == null) || (Root.Xattrs == null) || (Root.Xattrs.Count == 0))
                return null;

            return Root.Xattrs;
        }

        public static bool IsHfsPlus(byte[] Data)
        {
            if ((Data == null) || (Data.Length < VolumeHeaderOffset + 512))
                return false;

            ushort Signature = ReadBe16(Data, VolumeHeaderOffset);
            if ((Signature != SignatureHfsPlus) && (Signature != SignatureHfsX))
                return false;

            ushort Version = ReadBe16(Data, VolumeHeaderOffset + 2);
            if ((Version != 4) && (Version != 5))
                return false;

            uint BlockSize = ReadBe32(Data, VolumeHeaderOffset + 40);
            uint TotalBlocks = ReadBe32(Data, VolumeHeaderOffset + 44);
            if ((BlockSize < 512) || (BlockSize > 1024 * 1024) || ((BlockSize & (BlockSize - 1)) != 0))
                return false;
            if ((TotalBlocks == 0) || ((ulong)TotalBlocks * BlockSize > (ulong)Data.Length))
                return false;

            ulong CatalogSize = ReadBe64(Data, VolumeHeaderOffset + 272);
            if ((CatalogSize == 0) || (CatalogSize > (ulong)Data.Length))
                return false;

            uint CatalogBlocks = 0;
            for (int I = 0; I < 8; I++)
                CatalogBlocks += ReadBe32(Data, VolumeHeaderOffset + 272 + 24 + I * 8 + 4);
            if (CatalogBlocks == 0)
                return false;

            return true;
        }

        private void BuildTree(byte[] Catalog)
        {
            Root = new Node
            {
                Path = "",
                Name = "",
                Cnid = RootFolderId,
                IsFolder = true,
                Mode = FileTypeDir | 0x1ED
            };
            NodesById[RootFolderId] = Root;
            NodesByPath[""] = Root;

            var Entries = new List<Node>();

            foreach (var Record in ReadTreeRecords(Catalog))
            {
                int Type = ReadBe16(Catalog, Record.Data);
                if ((Type != 1) && (Type != 2))
                    continue;

                var Node = ParseCatalogNode(Catalog, Record, Type == 1);
                if (Node == null)
                    continue;

                if (Node.Cnid == RootFolderId)
                {
                    Root.Name = Node.Name;
                    Root.Mode = Node.Mode;
                    Root.User = Node.User;
                    Root.Group = Node.Group;
                    VolumeName = Node.Name;
                    continue;
                }

                if (NodesById.ContainsKey(Node.Cnid))
                    continue;

                NodesById[Node.Cnid] = Node;
                Entries.Add(Node);
            }

            // The "HFS+ Private Data" folder and its inode files are not part of the
            // visible namespace: it only holds the files behind hard links.
            Node PrivateDir = FindPrivateDir(Entries);

            foreach (var Entry in Entries)
            {
                if (Entry == PrivateDir)
                    continue;
                if ((PrivateDir != null) && (Entry.Parent == PrivateDir.Cnid))
                    continue;

                if (Entry.Parent == RootFolderId)
                    Attach(Root, Entry);
                else if (NodesById.TryGetValue(Entry.Parent, out var Parent) && Parent.IsFolder)
                    Attach(Parent, Entry);
            }

            if (Attributes.TryGetValue(RootFolderId, out var RootAttrs))
                Root.Xattrs = RootAttrs;

            foreach (var Node in Entries)
            {
                if (Attributes.TryGetValue(Node.Cnid, out var Xattrs))
                    Node.Xattrs = Xattrs;
            }

            ResolveHardLinks(Entries);
        }

        private static Node FindPrivateDir(List<Node> Entries)
        {
            foreach (var Entry in Entries)
                if (Entry.IsFolder && (Entry.Parent == RootFolderId) &&
                    (String.Equals(Entry.Name, PrivateDirName, StringComparison.Ordinal) ||
                     String.Equals(Entry.Name, PrivateDirNameAlt, StringComparison.Ordinal)))
                    return Entry;

            return null;
        }

        /// <summary>
        /// Point every "hlnk"/"hfs+" link record at the inode file it references, so content,
        /// metadata, xattrs and timestamps are served from the single inode.
        /// </summary>
        private void ResolveHardLinks(List<Node> Entries)
        {
            foreach (var Entry in Entries)
            {
                if (Entry.IsFolder || !Entry.IsLinkRecord)
                    continue;

                if (NodesById.TryGetValue(Entry.LinkReference, out var Inode) &&
                    (Inode != Entry) && !Inode.IsFolder && !Inode.IsLinkRecord)
                    Entry.LinkTarget = Inode;
            }
        }

        /// <summary>Follow a hard link record to its inode; other nodes resolve to themselves.</summary>
        private static Node Resolve(Node Node) =>
            ((Node != null) && (Node.LinkTarget != null)) ? Node.LinkTarget : Node;

        private static uint GetLinkCount(Node Node)
        {
            if (Node.IsFolder)
                return 1;

            // An unresolved link record stores the inode CNID in that field, not a count.
            if (Node.IsLinkRecord)
                return 1;

            // The field is shared with the device number, so devices never report a count.
            switch (Node.Mode & FileTypeMask)
            {
                case FileTypeChar:
                case FileTypeBlock:
                    return 1;
                default:
                    return (Node.LinkCount > 0) ? Node.LinkCount : 1;
            }
        }

        /// <summary>Drop Apple private attributes (the hard link chain head) from the model.</summary>
        private static Dictionary<string, byte[]> FilterXattrs(Dictionary<string, byte[]> Xattrs)
        {
            if ((Xattrs == null) || (Xattrs.Count == 0))
                return null;

            Dictionary<string, byte[]> Result = null;
            foreach (var Xattr in Xattrs)
            {
                if (String.Equals(Xattr.Key, FirstLinkXattrName, StringComparison.Ordinal))
                    continue;

                if (Result == null)
                    Result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                Result[Xattr.Key] = Xattr.Value;
            }

            return ((Result != null) && (Result.Count > 0)) ? Result : null;
        }

        private Node ParseCatalogNode(byte[] Catalog, RecordLocation Record, bool IsFolder)
        {
            int Key = Record.Key;
            int KeyLength = ReadBe16(Catalog, Key);
            uint Parent = ReadBe32(Catalog, Key + 2);
            int NameLength = ReadBe16(Catalog, Key + 6);

            if ((KeyLength < 6) || (NameLength <= 0) || (NameLength > HfsPlusUnicode.MaxNameLength))
                return null;
            if ((Key + 8 + 2 * NameLength) > (Key + 2 + KeyLength))
                return null;

            string Name = HfsPlusUnicode.Decode(Catalog, Key + 8, NameLength);

            int DataOffset = Record.Data;
            int Need = IsFolder ? 88 : 248;
            if (DataOffset + Need > Record.NodeEnd)
                return null;

            uint Cnid = ReadBe32(Catalog, DataOffset + 8);
            uint Owner = ReadBe32(Catalog, DataOffset + 32);
            uint Group = ReadBe32(Catalog, DataOffset + 36);
            uint Mode = ReadBe16(Catalog, DataOffset + 42);
            uint Special = ReadBe32(Catalog, DataOffset + 44);

            // HFS+ timestamps are seconds since 1904-01-01 UTC.
            uint CrDate = ReadBe32(Catalog, DataOffset + 12);
            uint MdDate = ReadBe32(Catalog, DataOffset + 16);

            var Node = new Node
            {
                Name = Name,
                Parent = Parent,
                Cnid = Cnid,
                IsFolder = IsFolder,
                User = Owner,
                Group = Group,
                Mode = Mode,
                Special = Special,
                Created = (CrDate != 0) ? FromHfsTime(CrDate) : DateTime.MinValue,
                Modified = (MdDate != 0) ? FromHfsTime(MdDate) : DateTime.MinValue
            };

            if (IsFolder)
            {
                if ((Node.Mode & FileTypeMask) == 0)
                    Node.Mode |= FileTypeDir;
            }
            else
            {
                Node.Data = ReadForkDescriptor(Catalog, DataOffset + 88);
                if ((Node.Mode & FileTypeMask) == 0)
                    Node.Mode |= FileTypeReg;

                // Hard link records are recognised by Finder type/creator; their "special"
                // field is the CNID of the inode file instead of a link count.
                uint FdType = ReadBe32(Catalog, DataOffset + 48);
                uint FdCreator = ReadBe32(Catalog, DataOffset + 52);
                if ((FdType == HardLinkFileType) && (FdCreator == HardLinkCreator))
                {
                    Node.IsLinkRecord = true;
                    Node.LinkReference = Special;
                }
                else
                {
                    Node.LinkCount = (Special > 0) ? Special : 1;
                }
            }

            return Node;
        }

        private void Attach(Node Parent, Node Child)
        {
            Child.Path = Combine(Parent.Path, Child.Name);
            Parent.Children.Add(Child);
            NodesByPath[Child.Path] = Child;
        }

        private Node Find(string Path)
        {
            string Key = Normalize(Path);
            if (NodesByPath.TryGetValue(Key, out var Node))
                return Node;

            // Accept precomposed names as well: HFS+ stores decomposed forms.
            string Decomposed = HfsPlusUnicode.Normalize(Key);
            if (!String.Equals(Decomposed, Key, StringComparison.Ordinal) &&
                NodesByPath.TryGetValue(Decomposed, out Node))
                return Node;

            return null;
        }

        private void LoadExtentsOverflow(byte[] Tree)
        {
            if ((Tree == null) || (Tree.Length < 512))
                return;

            foreach (var Record in ReadTreeRecords(Tree))
            {
                int Key = Record.Key;
                int KeyLength = ReadBe16(Tree, Key);
                if ((KeyLength < 10) || (Record.Data + 64 > Record.NodeEnd))
                    continue;

                byte ForkType = Tree[Key + 2];
                uint Cnid = ReadBe32(Tree, Key + 4);
                uint StartBlock = ReadBe32(Tree, Key + 8);

                var Rec = new ExtentRecord { StartBlock = StartBlock };
                for (int I = 0; I < 8; I++)
                {
                    uint Start = ReadBe32(Tree, Record.Data + I * 8);
                    uint Count = ReadBe32(Tree, Record.Data + I * 8 + 4);
                    if (Count != 0)
                        Rec.Extents.Add(new Extent { Start = Start, Count = Count });
                }

                string MapKey = Cnid.ToString() + ":" + ForkType.ToString();
                if (!Overflow.TryGetValue(MapKey, out var List))
                {
                    List = new List<ExtentRecord>();
                    Overflow[MapKey] = List;
                }
                List.Add(Rec);
            }

            foreach (var List in Overflow.Values)
                List.Sort((A, B) => A.StartBlock.CompareTo(B.StartBlock));
        }

        private void LoadAttributes(byte[] Tree)
        {
            if ((Tree == null) || (Tree.Length < 512))
                return;

            foreach (var Record in ReadTreeRecords(Tree))
            {
                int Key = Record.Key;
                int KeyLength = ReadBe16(Tree, Key);
                if ((KeyLength < 12) || (Record.Data + 16 > Record.NodeEnd))
                    continue;

                uint Cnid = ReadBe32(Tree, Key + 4);
                uint StartBlock = ReadBe32(Tree, Key + 8);
                int NameLength = ReadBe16(Tree, Key + 12);

                if ((StartBlock != 0) || (NameLength <= 0) || (NameLength > HfsPlusUnicode.MaxAttrNameLength))
                    continue;
                if ((Key + 14 + 2 * NameLength) > (Key + 2 + KeyLength))
                    continue;

                uint RecordType = ReadBe32(Tree, Record.Data);
                if (RecordType != 0x10)
                    continue;

                uint Size = ReadBe32(Tree, Record.Data + 12);
                if ((Record.Data + 16 + Size) > Record.NodeEnd)
                    continue;

                string Name = HfsPlusUnicode.Decode(Tree, Key + 14, NameLength);
                var Value = new byte[Size];
                Array.Copy(Tree, Record.Data + 16, Value, 0, (int)Size);

                if (!Attributes.TryGetValue(Cnid, out var Map))
                {
                    Map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                    Attributes[Cnid] = Map;
                }
                Map[Name] = Value;
            }
        }

        private sealed class RecordLocation
        {
            public int Key;
            public int Data;
            public int NodeEnd;
        }

        private IEnumerable<RecordLocation> ReadTreeRecords(byte[] Tree)
        {
            int NodeSize = ReadBe16(Tree, 14 + 18);
            uint NodeCount = ReadBe32(Tree, 14 + 22);
            if ((NodeSize < 512) || (NodeSize > 65536) || ((NodeSize & (NodeSize - 1)) != 0))
                throw new InvalidOperationException("HFS+: invalid B-tree node size");
            if ((NodeCount == 0) || ((long)NodeCount * NodeSize > Tree.Length))
                NodeCount = (uint)(Tree.Length / NodeSize);

            for (uint N = 1; N < NodeCount; N++)
            {
                int NodeOffset = checked((int)(N * (uint)NodeSize));
                if (NodeOffset + NodeSize > Tree.Length)
                    break;

                int Kind = Tree[NodeOffset + 8];
                if (Kind != 0xFF)
                    continue;

                int Count = ReadBe16(Tree, NodeOffset + 10);
                if ((Count < 0) || (Count > (NodeSize - 14) / 2))
                    continue;

                for (int R = 0; R < Count; R++)
                {
                    int Entry = ReadBe16(Tree, NodeOffset + NodeSize - 2 * (R + 1));
                    if ((Entry < 14) || (Entry + 2 > NodeSize))
                        continue;

                    int Key = NodeOffset + Entry;
                    int KeyLength = ReadBe16(Tree, Key);
                    int DataOffset = Key + 2 + KeyLength;

                    if ((KeyLength < 0) || (DataOffset + 2 > NodeOffset + NodeSize))
                        continue;

                    yield return new RecordLocation
                    {
                        Key = Key,
                        Data = DataOffset,
                        NodeEnd = NodeOffset + NodeSize
                    };
                }
            }
        }

        private Fork ReadForkDescriptor(long Offset) => ReadForkDescriptor(Data, checked((int)Offset));

        private static Fork ReadForkDescriptor(byte[] Data, int Offset)
        {
            var Fork = new Fork
            {
                LogicalSize = ReadBe64(Data, Offset),
                ClumpSize = ReadBe32(Data, Offset + 8),
                TotalBlocks = ReadBe32(Data, Offset + 12)
            };

            for (int I = 0; I < 8; I++)
            {
                uint Start = ReadBe32(Data, Offset + 16 + I * 8);
                uint Count = ReadBe32(Data, Offset + 16 + I * 8 + 4);
                if (Count != 0)
                    Fork.Extents.Add(new Extent { Start = Start, Count = Count });
            }

            return Fork;
        }

        private void AppendOverflow(Fork Fork, uint Cnid, byte ForkType)
        {
            if (!Overflow.TryGetValue(Cnid.ToString() + ":" + ForkType.ToString(), out var Records))
                return;

            long Covered = ExtentBytes(Fork.Extents);
            foreach (var Rec in Records)
            {
                if ((Fork.LogicalSize != 0) && (Covered >= (long)Fork.LogicalSize))
                    break;

                Fork.Extents.AddRange(Rec.Extents);
                Covered += ExtentBytes(Rec.Extents);
            }
        }

        private long ExtentBytes(List<Extent> Extents)
        {
            long Result = 0;
            foreach (var Extent in Extents)
                Result += (long)Extent.Count * BlockSize;
            return Result;
        }

        private byte[] ReadForkBytes(Fork Fork, uint Cnid, bool UseOverflow = true)
        {
            if ((Fork == null) || (Fork.LogicalSize == 0))
                return Array.Empty<byte>();

            if (UseOverflow)
                AppendOverflow(Fork, Cnid, 0);

            if (Fork.LogicalSize > Int32.MaxValue)
                throw new InvalidOperationException("HFS+: file is too large");

            var Result = new byte[(int)Fork.LogicalSize];
            long Written = 0;

            foreach (var Extent in Fork.Extents)
            {
                if (Written >= Result.Length)
                    break;

                long Source = (long)Extent.Start * BlockSize;
                long Length = (long)Extent.Count * BlockSize;
                if ((Source < 0) || (Source >= Data.Length) || (Length <= 0))
                    continue;

                int ToCopy = (int)Math.Min(Length, Result.Length - Written);
                ToCopy = (int)Math.Min(ToCopy, Data.Length - Source);
                if (ToCopy <= 0)
                    continue;

                Array.Copy(Data, Source, Result, Written, ToCopy);
                Written += ToCopy;
            }

            return Result;
        }

        private static FilesystemItemType GetItemType(Node Node)
        {
            if (Node.IsFolder)
                return FilesystemItemType.Directory;

            switch (Node.Mode & FileTypeMask)
            {
                case FileTypeLink: return FilesystemItemType.SymLink;
                case FileTypeChar: return FilesystemItemType.Character;
                case FileTypeBlock: return FilesystemItemType.Block;
                case FileTypeFifo: return FilesystemItemType.Fifo;
                case FileTypeSocket: return FilesystemItemType.Socket;
                case FileTypeDir: return FilesystemItemType.Directory;
                default: return FilesystemItemType.File;
            }
        }

        private static uint GetMode(Node Node)
        {
            uint Mode = Node.Mode & 0xFFF;
            if (Mode == 0)
                Mode = Node.IsFolder ? 0x1EDu : 0x1A4u;
            return Mode;
        }

        private static uint GetSize(Node Node)
        {
            if ((Node.Data == null) || (Node.Data.LogicalSize > UInt32.MaxValue))
                return 0;
            return (uint)Node.Data.LogicalSize;
        }

        private static void DecodeDevice(uint Special, out uint Major, out uint Minor)
        {
            if (Special == 0)
            {
                Major = 0;
                Minor = 0;
                return;
            }

            if ((Special >> 24) != 0)
            {
                // Darwin dev_t: major << 24 | minor.
                Major = (Special >> 24) & 0xFF;
                Minor = Special & 0xFFFFFF;
            }
            else
            {
                // Linux new_encode_dev layout, also used by Linux hfsplus.
                Major = (Special & 0xFFF00) >> 8;
                Minor = (Special & 0xFF) | ((Special >> 12) & 0xFFF00);
            }
        }

        private static string Normalize(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == ".") || (Path == "/"))
                return "";
            return Path.Replace('\\', '/').Trim('/');
        }

        private static string Combine(string Parent, string Name) =>
            String.IsNullOrEmpty(Parent) ? Name : Parent + "/" + Name;

        /// <summary>HFS timestamps count seconds from 1904-01-01 UTC.</summary>
        private static DateTime FromHfsTime(uint Seconds) =>
            new DateTime(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(Seconds);

        private static ushort ReadBe16(byte[] Data, long Offset)
        {
            int O = checked((int)Offset);
            return (ushort)((Data[O] << 8) | Data[O + 1]);
        }

        private static uint ReadBe32(byte[] Data, long Offset)
        {
            int O = checked((int)Offset);
            return ((uint)Data[O] << 24) | ((uint)Data[O + 1] << 16) |
                ((uint)Data[O + 2] << 8) | Data[O + 3];
        }

        private static ulong ReadBe64(byte[] Data, long Offset)
        {
            int O = checked((int)Offset);
            ulong High = ReadBe32(Data, O);
            return (High << 32) | ReadBe32(Data, O + 4);
        }

        private ushort ReadBe16(long Offset) => ReadBe16(Data, Offset);

        private uint ReadBe32(long Offset) => ReadBe32(Data, Offset);
    }
}
