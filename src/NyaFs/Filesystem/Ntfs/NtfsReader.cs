using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.Filesystem.Ntfs
{
    /// <summary>
    /// Read-only NTFS reader. Enumerates the MFT, uses FILE_NAME attributes for
    /// the directory tree and reads unnamed DATA attributes (resident and
    /// non-resident runlists). Symbolic links are read from $REPARSE_POINT
    /// (Windows symlink/junction and WSL/LX tags) and from the Interix
    /// "IntxLNK" layout written by ntfs-3g for POSIX symlinks.
    /// </summary>
    public sealed class NtfsReader : IFilesystemReader
    {
        private const uint FileSignature = 0x454C4946; // FILE
        private const uint AttrFileName = 0x30;
        private const uint AttrAttributeList = 0x20;
        private const uint AttrData = 0x80;
        private const uint AttrReparsePoint = 0xC0;
        private const uint AttrStandardInfo = 0x10;
        private const uint AttrEnd = 0xFFFFFFFF;

        /// <summary>IO_REPARSE_TAG_MOUNT_POINT (directory junction).</summary>
        public const uint TagMountPoint = 0xA0000003;

        /// <summary>IO_REPARSE_TAG_SYMLINK (Windows symbolic link).</summary>
        public const uint TagSymlink = 0xA000000C;

        /// <summary>IO_REPARSE_TAG_LX_SYMLINK (WSL/POSIX symbolic link).</summary>
        public const uint TagLxSymlink = 0xA000001D;

        private const uint FileAttributeSystem = 0x4;
        private const int MaxLinkBytes = 8 + 2 * 8192;

        /// <summary>INTX_SYMBOLIC_LINK: "IntxLNK\1" (ntfs-3g POSIX symlink data).</summary>
        private static readonly byte[] InterixSymlinkMagic =
            { (byte)'I', (byte)'n', (byte)'t', (byte)'x', (byte)'L', (byte)'N', (byte)'K', 1 };

        private sealed class Run
        {
            public ulong Lcn;
            public ulong Length;
            public bool Sparse;
        }

        private sealed class Attr
        {
            public uint Type;
            public byte Flags;
            public bool NonResident;
            public byte[] Value;
            public List<Run> Runs;
            public ulong RealSize;
            public ulong InitSize;
            public ushort CompressionUnit;
        }

        private sealed class NameInfo
        {
            public ulong Parent;
            public string Name;
        }

        private sealed class RecordInfo
        {
            public ulong Index;
            public bool InUse;
            public bool Directory;
            public ulong Parent;
            public string Name;
            public string LongName;

            /// <summary>
            /// Target of a symbolic link / junction stored on this record, or <c>null</c>
            /// when the record is not a reparse point/symlink. An empty target is "".
            /// </summary>
            public string LinkTarget;

            /// <summary>
            /// Names of this MFT record that become directory entries (one per FILE_NAME
            /// attribute). Several names mean the record is hard linked; seam of the link.
            /// </summary>
            public readonly List<NameInfo> Names = new List<NameInfo>();
        }

        private sealed class Node
        {
            public string Path;
            public string Name;
            public RecordInfo Info;
            public FilesystemItemType Type;
            public readonly List<Node> Children = new List<Node>();
        }

        private readonly byte[] Data;
        private readonly int BytesPerSector;
        private readonly int SectorsPerCluster;
        private readonly int ClusterSize;
        private readonly int MftRecordSize;
        private readonly ulong MftLcn;
        private readonly ulong MftDataSize;
        private readonly List<Run> MftRuns = new List<Run>();
        private readonly Dictionary<ulong, RecordInfo> Info = new Dictionary<ulong, RecordInfo>();
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<ulong, Node> NodesById = new Dictionary<ulong, Node>();
        private readonly Dictionary<ulong, Node> DirNodes = new Dictionary<ulong, Node>();
        private Node Root;

        public long VolumeBytes => Data.Length;

        public NtfsReader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!IsNtfs(this.Data))
                throw new InvalidOperationException("Not an NTFS image");

            BytesPerSector = ReadLe16(0x0B);
            SectorsPerCluster = Data[0x0D];
            ClusterSize = BytesPerSector * SectorsPerCluster;
            MftLcn = ReadLe64(0x30);

            var RecordClusters = (sbyte)Data[0x40];
            MftRecordSize = (RecordClusters > 0) ? RecordClusters * ClusterSize : (1 << -RecordClusters);

            var Mft = ReadRecordAt(MftLcn * (ulong)ClusterSize);
            var MftData = FindAttributeInRecord(Mft, AttrData, true);
            if (MftData == null)
                throw new InvalidOperationException("NTFS: no $MFT data attribute");
            if (MftData.NonResident)
            {
                MftRuns = MftData.Runs;
                MftDataSize = MftData.RealSize;
            }
            else
            {
                if (MftData.Value == null)
                    throw new InvalidOperationException("NTFS: empty $MFT");
                MftRuns = null;
                MftDataSize = (ulong)MftData.Value.Length;
            }

            LoadRecords();
            Root = NodesById.TryGetValue(5, out Node R) ? R : null;
            if (Root == null)
                throw new InvalidOperationException("NTFS: no root record");
        }

        public byte[] Read(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type == FilesystemItemType.Directory) || (Node.Info == null) ||
                (Node.Type == FilesystemItemType.SymLink))
                return null;

            var Record = ReadRecord(Node.Info.Index);
            var DataAttr = FindAttribute(Node.Info.Index, Record, AttrData, true);
            return DataAttr == null ? Array.Empty<byte>() : ReadAttr(DataAttr);
        }

        /// <summary>
        /// Target of a symbolic link or junction, or <c>null</c> for any other entry.
        /// Directory junctions keep their directory type but still report a target.
        /// </summary>
        public string ReadLink(string Path) => Find(Path)?.Info?.LinkTarget;

        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.Directory))
                return Array.Empty<FilesystemEntry>();

            var Result = new List<FilesystemEntry>();
            var Parent = Normalize(Path);
            foreach (var Child in Node.Children)
            {
                var Record = ReadRecord(Child.Info.Index);
                bool IsLink = Child.Info.LinkTarget != null;
                var Size = 0UL;
                if ((Child.Type != FilesystemItemType.Directory) && !IsLink)
                {
                    var Attr = FindAttribute(Child.Info.Index, Record, AttrData, true);
                    if (Attr != null)
                        Size = Attr.NonResident ? Attr.RealSize : (ulong)(Attr.Value?.Length ?? 0);
                }

                // The reparse point itself is not user data: a link always has size 0.
                var Entry = new FilesystemEntry(
                    Child.Type,
                    Combine(Parent, Child.Name),
                    0,
                    0,
                    (Child.Type == FilesystemItemType.Directory) ? 0x1EDu
                        : (Child.Type == FilesystemItemType.SymLink) ? 0x1FFu : 0x1A4u,
                    (uint)Math.Min(Size, UInt32.MaxValue));

                var Si = FindAttribute(Child.Info.Index, Record, AttrStandardInfo, true);
                if ((Si?.Value != null) && (Si.Value.Length >= 0x18))
                {
                    long Created = (long)ReadLe64(Si.Value, 0x00);
                    long Modified = (long)ReadLe64(Si.Value, 0x08);
                    Entry.Modified = FromFileTime(Modified);
                    Entry.Created = FromFileTime(Created);
                }

                // NTFS has no link count field: the number of visible FILE_NAME attributes of the
                // record is the number of names pointing at it. Directories can never be linked.
                Entry.InodeId = Child.Info.Index;
                if ((Child.Type != FilesystemItemType.Directory) && (Child.Info.Names != null) &&
                    (Child.Info.Names.Count > 1))
                    Entry.LinkCount = (uint)Child.Info.Names.Count;

                Result.Add(Entry);
            }
            return Result.ToArray();
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = 0;
            Group = 0;
            Mode = 0x1ED;
            return Root != null;
        }

        public static bool IsNtfs(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 512))
                return false;
            if ((Data[3] != (byte)'N') || (Data[4] != (byte)'T') || (Data[5] != (byte)'F') ||
                (Data[6] != (byte)'S') || (Data[7] != (byte)' ') || (Data[8] != (byte)' ') ||
                (Data[9] != (byte)' ') || (Data[10] != (byte)' '))
                return false;

            int Bps = Data[0x0B] | (Data[0x0C] << 8);
            int Spc = Data[0x0D];
            if ((Bps != 512) && (Bps != 1024) && (Bps != 2048) && (Bps != 4096))
                return false;
            if ((Spc == 0) || ((Spc & (Spc - 1)) != 0))
                return false;
            if (ReadLe64(Data, 0x30) == 0)
                return false;
            if ((Data[0x1FE] != 0x55) || (Data[0x1FF] != 0xAA))
                return false;
            return true;
        }

        private void LoadRecords()
        {
            ulong Count = MftDataSize / (ulong)MftRecordSize;
            var Candidates = new List<RecordInfo>();

            for (ulong I = 0; (I < Count) && (I < 1000000); I++)
            {
                var Record = ReadRecord(I);
                if (Record == null)
                    continue;

                ushort Flags = ReadLe16(Record, 0x16);
                if ((Flags & 1) == 0)
                    continue;

                var InfoItem = new RecordInfo
                {
                    Index = I,
                    InUse = true,
                    Directory = (Flags & 2) != 0,
                    LinkTarget = ReadLinkTarget(I, Record)
                };

                var Names = ReadFileNames(I, Record);
                if (Names.Count == 0)
                    continue;

                // Namespace 2 is the DOS 8.3 alias of another FILE_NAME attribute stored on
                // the same record. It is not a second directory entry and must not inflate the
                // link count. A record with only DOS names (broken vendor images) keeps them.
                var Visible = Names.FindAll(N => N.Namespace != 2);
                if (Visible.Count == 0)
                    Visible = Names;

                foreach (var N in Visible)
                {
                    if (InfoItem.Names.Exists(X => (X.Parent == N.Parent) &&
                        String.Equals(X.Name, N.Name, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    InfoItem.Names.Add(new NameInfo { Parent = N.Parent, Name = N.Name });
                }

                if (InfoItem.Names.Count == 0)
                    continue;

                int PreferredIndex = Visible.FindIndex(N =>
                    (N.Namespace == 1) || (N.Namespace == 3) || (N.Namespace == 0));
                var Preferred = PreferredIndex >= 0 ? Visible[PreferredIndex] : Visible[0];

                InfoItem.Name = Preferred.Name;
                InfoItem.Parent = Preferred.Parent;
                var LongName = Visible.Find(N => N.Namespace == 1);
                InfoItem.LongName = LongName.Name ?? Preferred.Name;
                Info[I] = InfoItem;
                Candidates.Add(InfoItem);
            }

            Root = CreateNode(5, "");
            Root.Name = "";
            Root.Type = FilesystemItemType.Directory;
            Nodes[""] = Root;
            NodesById[5] = Root;
            DirNodes[5] = Root;

            // Directories are never hard linked, but a record may still be listed before its
            // parent; attaching every directory first gives files a complete parent chain.
            foreach (var C in Candidates)
                if (C.Directory && (C.Index != 5))
                    AttachDirectory(C.Index, new HashSet<ulong>());

            foreach (var C in Candidates)
            {
                if ((C.Index == 5) || C.Directory)
                    continue;

                foreach (var N in C.Names)
                    AttachName(C, N);
            }
        }

        /// <summary>
        /// Attaches one directory record (all of its names) to its parent and returns the first
        /// attached node. A malformed parent cycle ends the recursion instead of looping.
        /// </summary>
        private Node AttachDirectory(ulong Index, HashSet<ulong> Visiting)
        {
            if (Index == 5)
                return Root;
            if (DirNodes.TryGetValue(Index, out Node Existing))
                return Existing;
            if (!Info.TryGetValue(Index, out RecordInfo C) || !C.Directory)
                return null;
            if (!Visiting.Add(Index))
                return null;

            try
            {
                foreach (var N in C.Names)
                {
                    if ((N.Name.Length == 0) || N.Name.StartsWith("$", StringComparison.Ordinal))
                        continue;

                    var ParentNode = AttachDirectory(N.Parent, Visiting);
                    if ((ParentNode == null) || (ParentNode.Type != FilesystemItemType.Directory))
                        continue;

                    string Path = Combine(ParentNode.Path, N.Name);
                    if (Nodes.ContainsKey(Path))
                        continue;

                    var Node = CreateNode(Index, Path);
                    Node.Name = N.Name;
                    Node.Type = FilesystemItemType.Directory;
                    ParentNode.Children.Add(Node);
                    Nodes[Path] = Node;
                    if (!NodesById.ContainsKey(Index))
                        NodesById[Index] = Node;
                    if (!DirNodes.ContainsKey(Index))
                        DirNodes[Index] = Node;
                }

                return DirNodes.TryGetValue(Index, out Node Result) ? Result : null;
            }
            finally
            {
                Visiting.Remove(Index);
            }
        }

        /// <summary>
        /// Adds one directory entry for a file record. Every FILE_NAME attribute of the record
        /// becomes its own entry, so hard linked names resolve to the same MFT record.
        /// </summary>
        private void AttachName(RecordInfo C, NameInfo N)
        {
            if ((N.Name.Length == 0) || N.Name.StartsWith("$", StringComparison.Ordinal))
                return;

            Node ParentNode;
            if (N.Parent == 5)
                ParentNode = Root;
            else
                ParentNode = DirNodes.TryGetValue(N.Parent, out Node D) ? D : null;

            if ((ParentNode == null) || (ParentNode.Type != FilesystemItemType.Directory))
                return;

            string Path = Combine(ParentNode.Path, N.Name);
            if (Nodes.ContainsKey(Path))
                return;

            var Node = CreateNode(C.Index, Path);
            Node.Name = N.Name;
            Node.Type = (C.LinkTarget != null) ? FilesystemItemType.SymLink
                : FilesystemItemType.File;
            ParentNode.Children.Add(Node);
            Nodes[Path] = Node;
            if (!NodesById.ContainsKey(C.Index))
                NodesById[C.Index] = Node;
        }

        private Node CreateNode(ulong Index, string Path) =>
            new Node { Path = Path, Info = Info.TryGetValue(Index, out RecordInfo I) ? I : new RecordInfo { Index = Index, Directory = true } };

        private Node Find(string Path)
        {
            var Normalized = Normalize(Path);
            return Nodes.TryGetValue(Normalized, out Node Result) ? Result : null;
        }

        private List<(ulong Parent, string Name, int Namespace)> ReadFileNames(ulong Index,
            byte[] Record)
        {
            var Result = new List<(ulong, string, int)>();
            CollectFileNames(Record, Result);

            // FILE_NAME attributes of a linked record can live in extension records.
            var Chain = AttributeRecords(Index, Record);
            if (Chain != null)
                foreach (var Extension in Chain)
                    CollectFileNames(Extension, Result);

            return Result;
        }

        private void CollectFileNames(byte[] Record, List<(ulong Parent, string Name, int Namespace)> Result)
        {
            int Pos = ReadLe16(Record, 0x14);
            int End = (int)Math.Min((ulong)Record.Length, ReadLe32(Record, 0x18));

            while ((Pos + 16 <= End) && (Pos + 16 <= Record.Length))
            {
                uint Type = ReadLe32(Record, Pos);
                if (Type == AttrEnd)
                    break;
                int Length = (int)ReadLe32(Record, Pos + 4);
                if ((Length < 16) || (Pos + Length > Record.Length))
                    break;

                if ((Type == AttrFileName) && (Record[Pos + 8] == 0))
                {
                    int ValueLength = (int)ReadLe32(Record, Pos + 0x10);
                    int ValueOffset = ReadLe16(Record, Pos + 0x14);
                    if ((ValueLength >= 0x42) && (Pos + ValueOffset + ValueLength <= Record.Length))
                    {
                        int V = Pos + ValueOffset;
                        ulong Parent = ReadLe64(Record, V) & 0x0000FFFFFFFFFFFFUL;
                        int NameLen = Record[V + 0x40];
                        int Namespace = Record[V + 0x41];
                        if ((NameLen > 0) && (V + 0x42 + NameLen * 2 <= Record.Length))
                        {
                            string Name = Encoding.Unicode.GetString(Record, V + 0x42, NameLen * 2);
                            Result.Add((Parent, Name, Namespace));
                        }
                    }
                }

                Pos += Length;
            }
        }

        /// <summary>
        /// Reads the link target of a record: a supported $REPARSE_POINT value, or the
        /// "IntxLNK" unnamed DATA blob that ntfs-3g writes for POSIX symbolic links.
        /// Returns <c>null</c> when the record is not a symbolic link/junction.
        /// </summary>
        private string ReadLinkTarget(ulong Index, byte[] Record)
        {
            var Reparse = FindAttribute(Index, Record, AttrReparsePoint, true);
            if (Reparse != null)
            {
                var Value = ReadAttr(Reparse);
                string Target = ParseReparseData(Value);
                if (Target != null)
                    return Target;

                // A reparse point with an unknown tag is still not a regular file with user
                // data; only the supported link tags are exposed as links.
                return null;
            }

            return ReadInterixLink(Index, Record);
        }

        private static string ParseReparseData(byte[] Value)
        {
            if ((Value == null) || (Value.Length < 8))
                return null;

            uint Tag = ReadLe32(Value, 0);
            int DataLength = ReadLe16(Value, 4);
            if (DataLength == 0)
                return null;

            switch (Tag)
            {
                case TagMountPoint:
                    {
                        // REPARSE_DATA_BUFFER + subst/print offsets (no flags): 16-byte prefix.
                        if (Value.Length < 16)
                            return null;
                        return PreferPrint(Value, 16,
                            ReadLe16(Value, 8), ReadLe16(Value, 10),
                            ReadLe16(Value, 12), ReadLe16(Value, 14));
                    }

                case TagSymlink:
                    {
                        // REPARSE_DATA_BUFFER + subst/print offsets + flags: 20-byte prefix.
                        if (Value.Length < 20)
                            return null;
                        return PreferPrint(Value, 20,
                            ReadLe16(Value, 8), ReadLe16(Value, 10),
                            ReadLe16(Value, 12), ReadLe16(Value, 14));
                    }

                case TagLxSymlink:
                    {
                        // u32 version (2 currently) + UTF-8 target.
                        if (Value.Length < 12)
                            return null;
                        int Length = Math.Min(DataLength - 4, Value.Length - 12);
                        if (Length < 0)
                            return null;
                        return Encoding.UTF8.GetString(Value, 12, Length).TrimEnd('\0');
                    }

                default:
                    return null;
            }
        }

        /// <summary>
        /// The print name is what the link was created from and is used for display; fall
        /// back to the substitute name (NT object prefix stripped) when it is absent.
        /// </summary>
        private static string PreferPrint(byte[] Value, int PathOffset,
            int SubstituteOffset, int SubstituteLength, int PrintOffset, int PrintLength)
        {
            string Print = ReadUtf16(Value, PathOffset + PrintOffset, PrintLength);
            if (!String.IsNullOrEmpty(Print))
                return Print;

            string Substitute = ReadUtf16(Value, PathOffset + SubstituteOffset, SubstituteLength);
            if (String.IsNullOrEmpty(Substitute))
                return Substitute ?? "";

            const string NtPrefix = @"\??\";
            return Substitute.StartsWith(NtPrefix, StringComparison.Ordinal)
                ? Substitute.Substring(NtPrefix.Length)
                : Substitute;
        }

        private static string ReadUtf16(byte[] Value, int Offset, int Length)
        {
            if ((Length <= 0) || (Offset < 0) || ((Offset & 1) != 0))
                return "";
            if ((Offset + Length) > Value.Length)
                return "";

            return Encoding.Unicode.GetString(Value, Offset, Length);
        }

        /// <summary>
        /// ntfs-3g stores POSIX symlinks as a SYSTEM file whose unnamed DATA starts with
        /// "IntxLNK\1" followed by the UTF-16LE target. Normal files never carry the SYSTEM
        /// attribute, so the magic alone identifies the entry.
        /// </summary>
        private string ReadInterixLink(ulong Index, byte[] Record)
        {
            var Info = FindAttribute(Index, Record, AttrStandardInfo, true);
            if ((Info?.Value == null) || (Info.Value.Length < 0x24))
                return null;
            if ((ReadLe32(Info.Value, 0x20) & FileAttributeSystem) == 0)
                return null;

            var Data = FindAttribute(Index, Record, AttrData, true);
            if (Data == null)
                return null;

            ulong Size = Data.NonResident ? Data.RealSize : (ulong)(Data.Value?.Length ?? 0);
            if ((Size < (ulong)InterixSymlinkMagic.Length) || (Size > (ulong)MaxLinkBytes))
                return null;

            var Content = ReadAttr(Data);
            if (Content.Length < InterixSymlinkMagic.Length)
                return null;
            for (int I = 0; I < InterixSymlinkMagic.Length; I++)
                if (Content[I] != InterixSymlinkMagic[I])
                    return null;

            int Count = Content.Length - InterixSymlinkMagic.Length;
            if ((Count & 1) != 0)
                Count--;
            return Encoding.Unicode.GetString(Content, InterixSymlinkMagic.Length, Count)
                .TrimEnd('\0');
        }

        private byte[] ReadRecord(ulong Index)
        {
            ulong Offset = Index * (ulong)MftRecordSize;
            if (Offset + (ulong)MftRecordSize > MftDataSize)
                return null;
            var Buffer = new byte[MftRecordSize];
            if (!ReadMft(Offset, Buffer, Buffer.Length))
                return null;
            if (!ApplyFixup(Buffer))
                return null;
            if (ReadLe32(Buffer, 0) != FileSignature)
                return null;
            return Buffer;
        }

        private byte[] ReadRecordAt(ulong Offset)
        {
            var Buffer = new byte[MftRecordSize];
            if ((Offset + (ulong)MftRecordSize > (ulong)Data.Length))
                return null;
            Array.Copy(Data, (long)Offset, Buffer, 0, Buffer.Length);
            ApplyFixup(Buffer);
            return Buffer;
        }

        private bool ReadMft(ulong Offset, byte[] Buffer, int Length)
        {
            if (MftRuns == null)
                return false;

            int Done = 0;
            ulong Position = Offset;
            ulong ClusterBytes = (ulong)ClusterSize;
            while (Done < Length)
            {
                Run Found = null;
                ulong Vcn = 0;
                ulong Cluster = Position / ClusterBytes;
                foreach (var R in MftRuns)
                {
                    if (R.Sparse)
                    {
                        Vcn += R.Length;
                        continue;
                    }

                    if ((Cluster >= Vcn) && (Cluster < Vcn + R.Length))
                    {
                        Found = R;
                        break;
                    }

                    Vcn += R.Length;
                }

                if (Found == null)
                    break;

                ulong InCluster = Position % ClusterBytes;
                ulong RunEnd = Vcn + Found.Length;
                ulong Remaining = RunEnd > Cluster ? (RunEnd - Cluster) * ClusterBytes - InCluster : 0;
                int Copy = (int)Math.Min((ulong)(Length - Done), Remaining);
                if (Copy <= 0)
                    break;

                long Src = (long)((Found.Lcn + (Cluster - Vcn)) * ClusterBytes + InCluster);
                if ((Src < 0) || (Src + Copy > Data.Length))
                    break;
                Array.Copy(Data, Src, Buffer, Done, Copy);
                Done += Copy;
                Position += (ulong)Copy;
            }

            return Done == Length;
        }

        private bool ApplyFixup(byte[] Record)
        {
            if (Record.Length < 48)
                return false;
            int UsaOffset = ReadLe16(Record, 0x04);
            int UsaCount = ReadLe16(Record, 0x06);
            if ((UsaCount < 1) || (UsaOffset + UsaCount * 2 > Record.Length))
                return false;
            ushort Usa = ReadLe16(Record, UsaOffset);
            for (int I = 1; I < UsaCount; I++)
            {
                int End = I * BytesPerSector;
                if (End > Record.Length)
                    return false;
                if ((End >= 2) && (ReadLe16(Record, End - 2) == Usa))
                {
                    ushort Value = ReadLe16(Record, UsaOffset + I * 2);
                    Record[End - 2] = (byte)Value;
                    Record[End - 1] = (byte)(Value >> 8);
                }
            }
            return true;
        }

        /// <summary>
        /// Finds an attribute of a record, following its $ATTRIBUTE_LIST: ntfs-3g moves
        /// large attributes (a long symlink DATA, for example) into an extension MFT record.
        /// </summary>
        private Attr FindAttribute(ulong Index, byte[] Record, uint Type, bool Unnamed)
        {
            var Found = FindAttributeInRecord(Record, Type, Unnamed);
            if (Found != null)
                return Found;

            var Chain = AttributeRecords(Index, Record);
            if (Chain == null)
                return null;

            foreach (var Extension in Chain)
            {
                Found = FindAttributeInRecord(Extension, Type, Unnamed);
                if (Found != null)
                    return Found;
            }
            return null;
        }

        /// <summary>
        /// Reads the extension records named by an $ATTRIBUTE_LIST, or <c>null</c> when the
        /// record has none.
        /// </summary>
        private List<byte[]> AttributeRecords(ulong Index, byte[] Record)
        {
            var List = FindAttributeInRecord(Record, AttrAttributeList, true);
            if (List == null)
                return null;

            var Value = ReadAttr(List);
            var Result = new List<byte[]>();
            var Seen = new HashSet<ulong> { Index };
            int Pos = 0;
            while (Pos + 0x1A <= Value.Length)
            {
                int Length = ReadLe16(Value, Pos + 0x04);
                if ((Length < 0x1A) || (Pos + Length > Value.Length))
                    break;

                ulong Ref = ReadLe64(Value, Pos + 0x10) & 0x0000FFFFFFFFFFFFUL;
                Pos += Length;
                if ((Ref == Index) || !Seen.Add(Ref))
                    continue;

                var Extension = ReadRecord(Ref);
                if (Extension != null)
                    Result.Add(Extension);
            }
            return Result;
        }

        private Attr FindAttributeInRecord(byte[] Record, uint Type, bool Unnamed)
        {
            if (Record == null)
                return null;
            int Pos = ReadLe16(Record, 0x14);
            int End = (int)Math.Min((ulong)Record.Length, ReadLe32(Record, 0x18));

            while ((Pos + 16 <= End) && (Pos + 16 <= Record.Length))
            {
                uint AType = ReadLe32(Record, Pos);
                if (AType == AttrEnd)
                    break;
                int Length = (int)ReadLe32(Record, Pos + 4);
                if ((Length < 16) || (Pos + Length > Record.Length))
                    break;

                if (AType == Type)
                {
                    int NameLength = Record[Pos + 9];
                    if (!Unnamed || (NameLength == 0))
                    {
                        bool NonResident = Record[Pos + 8] != 0;
                        var A = new Attr { Type = AType, NonResident = NonResident, Flags = Record[Pos + 0x0C] };
                        if (!NonResident)
                        {
                            int ValueLength = (int)ReadLe32(Record, Pos + 0x10);
                            int ValueOffset = ReadLe16(Record, Pos + 0x14);
                            if ((ValueLength >= 0) && (Pos + ValueOffset + ValueLength <= Record.Length))
                            {
                                A.Value = new byte[ValueLength];
                                Array.Copy(Record, Pos + ValueOffset, A.Value, 0, ValueLength);
                            }
                            A.RealSize = (ulong)(A.Value?.Length ?? 0);
                            A.InitSize = A.RealSize;
                        }
                        else
                        {
                            int RunOffset = ReadLe16(Record, Pos + 0x20);
                            A.RealSize = ReadLe64(Record, Pos + 0x30);
                            A.InitSize = ReadLe64(Record, Pos + 0x38);
                            if (Length >= 0x24)
                                A.CompressionUnit = ReadLe16(Record, Pos + 0x22);
                            if (RunOffset > 0 && Pos + RunOffset < Pos + Length)
                                A.Runs = ParseRuns(Record, Pos + RunOffset, Pos + Length);
                        }
                        return A;
                    }
                }

                Pos += Length;
            }

            return null;
        }

        private static List<Run> ParseRuns(byte[] Record, int Offset, int End)
        {
            var Result = new List<Run>();
            long Lcn = 0;
            int Pos = Offset;
            while (Pos < End)
            {
                byte Header = Record[Pos++];
                if (Header == 0)
                    break;

                int LengthSize = Header & 0x0F;
                int OffsetSize = (Header >> 4) & 0x0F;
                if ((LengthSize == 0) || (LengthSize > 8) || (OffsetSize > 8) || (Pos + LengthSize + OffsetSize > End))
                    break;

                ulong Length = 0;
                for (int I = 0; I < LengthSize; I++)
                    Length |= (ulong)Record[Pos++] << (I * 8);

                bool Sparse = OffsetSize == 0;
                if (!Sparse)
                {
                    long Delta = 0;
                    for (int I = 0; I < OffsetSize; I++)
                        Delta |= (long)Record[Pos++] << (I * 8);
                    int Shift = 64 - OffsetSize * 8;
                    Delta = (Delta << Shift) >> Shift;
                    Lcn += Delta;
                }

                if (Length > 0)
                    Result.Add(new Run { Lcn = Sparse ? 0 : (ulong)Lcn, Length = Length, Sparse = Sparse });
            }
            return Result;
        }

        private byte[] ReadAttr(Attr A)
        {
            if (!A.NonResident)
                return A.Value ?? Array.Empty<byte>();

            // Bit 0 of the attribute flags marks a compressed non-resident attribute.
            // Compression unit 0 means there are no compression units (plain data).
            if (((A.Flags & 0x0001) != 0) && (A.CompressionUnit > 0) && (A.CompressionUnit <= 16))
                return ReadCompressedAttr(A);

            return ReadNonResidentAttr(A);
        }

        private byte[] ReadNonResidentAttr(Attr A)
        {
            int Size = (int)Math.Min(A.RealSize, (ulong)Int32.MaxValue);
            if (Size == 0)
                return Array.Empty<byte>();

            var Result = new byte[Size];
            ulong ClusterBytes = (ulong)ClusterSize;
            ulong Max = Math.Min((ulong)Size, A.InitSize);

            ulong Vcn = 0;
            foreach (var R in A.Runs)
            {
                if (R.Sparse)
                {
                    Vcn += R.Length;
                    continue;
                }

                for (ulong I = 0; I < R.Length; I++)
                {
                    ulong Logical = (Vcn + I) * ClusterBytes;
                    if (Logical >= Max)
                        break;

                    long Src = (long)((R.Lcn + I) * ClusterBytes);
                    if ((Src < 0) || (Src >= Data.Length))
                        continue;

                    int Copy = (int)Math.Min(ClusterBytes, Math.Min(Max - Logical, (ulong)Size - Logical));
                    Copy = (int)Math.Min(Copy, Data.Length - Src);
                    if (Copy > 0)
                        Array.Copy(Data, Src, Result, (int)Logical, Copy);
                }

                Vcn += R.Length;
            }

            return Result;
        }

        private const ulong MaxCompressedUnitBytes = 64UL << 20;

        /// <summary>
        /// Reads a compressed non-resident attribute. The runlist is grouped into compression
        /// units of (1 &lt;&lt; compression_unit) clusters:
        ///  * a unit with every cluster allocated is stored raw and copied verbatim;
        ///  * a unit with a sparse tail holds LZNT1 chunks in its allocated prefix; the
        ///    decompressed data is zero-filled up to the unit end (and throughout sparse units);
        ///  * a unit with no allocated clusters is all zeros.
        /// Allocated clusters are a prefix of the unit even when adjacent runs merge across
        /// unit boundaries, so runs are tracked per cluster rather than per run.
        /// </summary>
        private byte[] ReadCompressedAttr(Attr A)
        {
            int Size = (int)Math.Min(A.RealSize, (ulong)Int32.MaxValue);
            if (Size == 0)
                return Array.Empty<byte>();

            var Result = new byte[Size];
            ulong Max = Math.Min((ulong)Size, A.InitSize);
            if (Max == 0)
                return Result;

            int UnitExp = A.CompressionUnit;
            ulong UnitClusters = 1UL << UnitExp;
            ulong ClusterBytes = (ulong)ClusterSize;
            ulong UnitBytes = UnitClusters * ClusterBytes;
            if (UnitBytes == 0)
                return ReadNonResidentAttr(A);

            ulong Units = ((ulong)Size + UnitBytes - 1) / UnitBytes;
            var ClusterLcns = new long[(int)UnitClusters];

            int RunIndex = 0;
            ulong RunOffset = 0;

            ulong UnitStart = 0;
            for (ulong Unit = 0; Unit < Units; Unit++, UnitStart += UnitBytes)
            {
                if (UnitStart >= Max)
                    break;

                bool AllAllocated = true;
                bool SparseSeen = false;
                int AllocatedPrefix = 0;
                for (ulong C = 0; C < UnitClusters; C++)
                {
                    while ((RunIndex < A.Runs.Count) && (RunOffset >= A.Runs[RunIndex].Length))
                    {
                        RunIndex++;
                        RunOffset = 0;
                    }

                    bool Allocated = false;
                    long Lcn = 0;
                    if (RunIndex < A.Runs.Count)
                    {
                        var Run = A.Runs[RunIndex];
                        if (!Run.Sparse)
                        {
                            Allocated = true;
                            Lcn = (long)(Run.Lcn + RunOffset);
                        }
                        RunOffset++;
                    }

                    if (Allocated)
                    {
                        ClusterLcns[C] = Lcn;
                        if (!SparseSeen)
                            AllocatedPrefix++;
                    }
                    else
                    {
                        ClusterLcns[C] = -1;
                        AllAllocated = false;
                        SparseSeen = true;
                    }
                }

                if (AllAllocated)
                {
                    for (ulong C = 0; C < UnitClusters; C++)
                    {
                        ulong Logical = UnitStart + C * ClusterBytes;
                        if (Logical >= Max)
                            break;

                        long Src = ClusterLcns[C] * (long)ClusterBytes;
                        if ((Src < 0) || (Src >= Data.Length))
                            continue;

                        int Copy = (int)Math.Min(ClusterBytes, Math.Min(Max - Logical, (ulong)Size - Logical));
                        Copy = (int)Math.Min(Copy, Data.Length - Src);
                        if (Copy > 0)
                            Array.Copy(Data, Src, Result, (int)Logical, Copy);
                    }
                }
                else if (AllocatedPrefix > 0)
                {
                    ulong InputBytes = (ulong)AllocatedPrefix * ClusterBytes;
                    if (InputBytes > MaxCompressedUnitBytes)
                        continue;

                    var Input = new byte[(int)InputBytes];
                    for (int C = 0; C < AllocatedPrefix; C++)
                    {
                        long Src = ClusterLcns[C] * (long)ClusterBytes;
                        if ((Src < 0) || (Src >= Data.Length))
                            continue;
                        int Copy = (int)Math.Min(ClusterBytes, (ulong)(Data.Length - Src));
                        if (Copy > 0)
                            Array.Copy(Data, Src, Input, C * ClusterSize, Copy);
                    }

                    int UnitLimit = (int)Math.Min(UnitBytes, (ulong)Size - UnitStart);
                    int WriteLimit = (int)Math.Min((ulong)UnitLimit, Max - UnitStart);
                    NtfsLznt1.DecompressUnit(Input, Input.Length, Result,
                        (int)UnitStart, UnitLimit, WriteLimit);
                }
            }

            return Result;
        }

        private uint ReadLe32(int Offset) => ReadLe32(Data, Offset);

        private ulong ReadLe64(int Offset) => ReadLe64(Data, Offset);

        private ushort ReadLe16(int Offset) => ReadLe16(Data, Offset);

        private static uint ReadLe32(byte[] Data, int Offset) =>
            (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));

        private static ulong ReadLe64(byte[] Data, int Offset) =>
            ((ulong)ReadLe32(Data, Offset)) | ((ulong)ReadLe32(Data, Offset + 4) << 32);

        private static ushort ReadLe16(byte[] Data, int Offset) =>
            (ushort)(Data[Offset] | (Data[Offset + 1] << 8));

        private static string Normalize(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == ".") || (Path == "/"))
                return "";
            return Path.Replace('\\', '/').Trim('/');
        }

        private static string Combine(string Parent, string Name) =>
            String.IsNullOrEmpty(Parent) ? Name : Parent + "/" + Name;

        /// <summary>Filetime to UTC, or <see cref="DateTime.MinValue"/> for an invalid value.</summary>
        private static DateTime FromFileTime(long Value)
        {
            if (Value <= 0)
                return DateTime.MinValue;

            try
            {
                return DateTime.FromFileTimeUtc(Value);
            }
            catch (ArgumentOutOfRangeException)
            {
                return DateTime.MinValue;
            }
        }
    }
}
