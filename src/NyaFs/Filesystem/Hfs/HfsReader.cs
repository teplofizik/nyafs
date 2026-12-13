using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.Filesystem.Hfs
{
    /// <summary>
    /// Read-only HFS (classic, Mac OS Standard) reader. Supports the catalog
    /// B-tree, data forks and extents overflow records. Resource forks,
    /// symlinks and POSIX permissions are not represented by HFS.
    /// </summary>
    public sealed class HfsReader : IFilesystemReader
    {
        private const int MdbOffset = 1024;
        private const int MdbSize = 162;
        private const ushort Signature = 0x4244; // "BD"
        private const uint RootCnid = 2;

        private sealed class Extent
        {
            public uint Start;
            public uint Count;
        }

        private sealed class ExtentRecord
        {
            public uint Fabn;
            public readonly List<Extent> Extents = new List<Extent>();
        }

        private sealed class CatalogEntry
        {
            public uint Parent;
            public string Name;
            public uint Cnid;
            public int RecordType;
            public uint Size;
            public uint CreateDate;
            public uint ModDate;
            public List<Extent> Extents;
        }

        private sealed class Node
        {
            public string Path;
            public string Name;
            public uint Cnid;
            public FilesystemItemType Type;
            public uint Size;
            public List<Extent> Extents;
            public readonly List<Node> Children = new List<Node>();
            public DateTime Created;
            public DateTime Modified;
        }

        private readonly byte[] Data;
        private readonly uint AllocationBlockSize;
        private readonly uint AllocationBase;
        private readonly Dictionary<string, List<ExtentRecord>> ExtentsOverflow =
            new Dictionary<string, List<ExtentRecord>>(StringComparer.Ordinal);
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly Dictionary<uint, Node> NodesById = new Dictionary<uint, Node>();
        private readonly Node Root;

        public long VolumeBytes => Data.Length;

        public HfsReader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!IsHfs(this.Data))
                throw new InvalidOperationException("Not an HFS filesystem");

            AllocationBlockSize = ReadBe32(MdbOffset + 20);
            AllocationBase = (uint)ReadBe16(MdbOffset + 28) * 512;

            LoadExtentsOverflow();

            var CatalogExtents = ReadExtentRecord(MdbOffset + 150);
            uint CatalogSize = ReadBe32(MdbOffset + 146);
            AppendOverflow(CatalogExtents, 4, 0, CatalogSize);

            var Catalog = ReadExtentsFile(CatalogExtents, CatalogSize);
            if (Catalog.Length < 512)
                throw new InvalidOperationException("HFS: catalog B-tree is missing");

            Root = new Node
            {
                Path = "",
                Name = "",
                Cnid = RootCnid,
                Type = FilesystemItemType.Directory
            };
            Nodes[""] = Root;
            NodesById[RootCnid] = Root;

            BuildTree(ReadCatalog(Catalog));
        }

        public byte[] Read(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type == FilesystemItemType.Directory))
                return null;

            var Extents = ResolveFork(Node.Cnid, Node.Extents, Node.Size);
            var Result = new byte[Node.Size];
            CopyExtents(Extents, Result, 0, Result.Length);
            return Result;
        }

        public string ReadLink(string Path) => null;

        public DeviceInfo ReadDevice(string Path) => null;

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.Directory))
                return Array.Empty<FilesystemEntry>();

            var Parent = Normalize(Path);
            var Result = new List<FilesystemEntry>();
            foreach (var Child in Node.Children)
            {
                Result.Add(new FilesystemEntry(
                    Child.Type,
                    Combine(Parent, Child.Name),
                    0,
                    0,
                    (Child.Type == FilesystemItemType.Directory) ? 0x1EDu : 0x1A4u,
                    (Child.Type == FilesystemItemType.Directory) ? 0u : Child.Size)
                {
                    Created = Child.Created,
                    Modified = Child.Modified
                });
            }
            return Result.ToArray();
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            User = 0;
            Group = 0;
            Mode = 0x1ED;
            return true;
        }

        public static bool IsHfs(byte[] Data)
        {
            if ((Data == null) || (Data.Length < MdbOffset + MdbSize))
                return false;
            if (ReadBe16(Data, MdbOffset) != Signature)
                return false;

            var Embedded = ReadBe16(Data, MdbOffset + 124);
            if ((Embedded == 0x482B) || (Embedded == 0x4858))
                return false;

            var BlockSize = ReadBe32(Data, MdbOffset + 20);
            var Blocks = ReadBe16(Data, MdbOffset + 18);
            var Start = ReadBe16(Data, MdbOffset + 28);
            var CatalogSize = ReadBe32(Data, MdbOffset + 146);

            if ((BlockSize < 512) || (BlockSize > 65536) || ((BlockSize & (BlockSize - 1)) != 0))
                return false;
            if ((Blocks == 0) || (Start == 0) || (CatalogSize < 512))
                return false;

            var CatalogExtents = ReadExtentRecord(Data, MdbOffset + 150, out var Total);
            return (Total > 0);
        }

        private void BuildTree(List<CatalogEntry> Entries)
        {
            foreach (var Entry in Entries)
            {
                if (Entry.Cnid == RootCnid)
                    continue;
                if (NodesById.ContainsKey(Entry.Cnid))
                    continue;

                var IsDir = Entry.RecordType == 1;
                var Node = new Node
                {
                    Path = "",
                    Name = Entry.Name,
                    Cnid = Entry.Cnid,
                    Type = IsDir ? FilesystemItemType.Directory : FilesystemItemType.File,
                    Size = IsDir ? 0 : Entry.Size,
                    Extents = Entry.Extents,
                    Created = (Entry.CreateDate != 0) ? FromHfsTime(Entry.CreateDate) : DateTime.MinValue,
                    Modified = (Entry.ModDate != 0) ? FromHfsTime(Entry.ModDate) : DateTime.MinValue
                };
                NodesById[Entry.Cnid] = Node;
            }

            foreach (var Entry in Entries)
            {
                if (Entry.Cnid == RootCnid)
                    continue;

                if (!NodesById.TryGetValue(Entry.Cnid, out var Node))
                    continue;

                Node Parent;
                if (Entry.Parent == 1)
                    Parent = Root;
                else if (!NodesById.TryGetValue(Entry.Parent, out Parent))
                    continue;

                Node.Path = Combine(Parent.Path, Node.Name);
                Parent.Children.Add(Node);
                Nodes[Node.Path] = Node;
            }
        }

        private List<CatalogEntry> ReadCatalog(byte[] Catalog)
        {
            var Result = new List<CatalogEntry>();
            int NodeSize = ReadBe16(Catalog, 32);
            if ((NodeSize < 512) || (NodeSize > 65536) || ((NodeSize & (NodeSize - 1)) != 0))
                NodeSize = 512;

            uint NodeCount = ReadBe32(Catalog, 36);
            if ((NodeCount == 0) || ((long)NodeCount * NodeSize > Catalog.Length))
                NodeCount = (uint)(Catalog.Length / NodeSize);

            for (uint N = 0; N < NodeCount; N++)
            {
                int NodeOffset = checked((int)(N * (uint)NodeSize));
                if (NodeOffset + NodeSize > Catalog.Length)
                    break;
                if (Catalog[NodeOffset + 8] != 0xFF)
                    continue;

                int RecordCount = ReadBe16(Catalog, NodeOffset + 10);
                if ((RecordCount < 0) || (RecordCount > (NodeSize - 14) / 2))
                    continue;

                for (int R = 0; R < RecordCount; R++)
                {
                    int OffsetPos = NodeOffset + NodeSize - 2 * (R + 1);
                    int Record = ReadBe16(Catalog, OffsetPos);
                    if ((Record < 14) || (Record >= NodeSize))
                        continue;

                    var Entry = ReadCatalogRecord(Catalog, NodeOffset + Record, NodeOffset + NodeSize);
                    if (Entry != null)
                        Result.Add(Entry);
                }
            }

            return Result;
        }

        private CatalogEntry ReadCatalogRecord(byte[] Catalog, int Record, int NodeEnd)
        {
            if (Record + 7 > NodeEnd)
                return null;

            int KeyLength = Catalog[Record];
            int DataOffset = Record + 1 + KeyLength;
            if ((DataOffset + 1 > NodeEnd) || (KeyLength < 6))
                return null;

            uint Parent = ReadBe32(Catalog, Record + 2);
            int NameLength = Catalog[Record + 6];
            if ((NameLength < 0) || (NameLength > 31) || (Record + 7 + NameLength > NodeEnd))
                return null;

            string Name = DecodeName(Catalog, Record + 7, NameLength);
            int Type = Catalog[DataOffset];

            if (Type == 1)
            {
                if (DataOffset + 18 > NodeEnd)
                    return null;
                return new CatalogEntry
                {
                    Parent = Parent,
                    Name = Name,
                    Cnid = ReadBe32(Catalog, DataOffset + 6),
                    CreateDate = ReadBe32(Catalog, DataOffset + 10),
                    ModDate = ReadBe32(Catalog, DataOffset + 14),
                    RecordType = 1
                };
            }

            if (Type == 2)
            {
                if (DataOffset + 86 > NodeEnd)
                    return null;

                var Extents = new List<Extent>();
                for (int I = 0; I < 3; I++)
                    AddExtent(Extents, Catalog, DataOffset + 74 + I * 4);

                return new CatalogEntry
                {
                    Parent = Parent,
                    Name = Name,
                    Cnid = ReadBe32(Catalog, DataOffset + 20),
                    RecordType = 2,
                    Size = ReadBe32(Catalog, DataOffset + 26),
                    CreateDate = ReadBe32(Catalog, DataOffset + 44),
                    ModDate = ReadBe32(Catalog, DataOffset + 48),
                    Extents = Extents
                };
            }

            return null;
        }

        private void LoadExtentsOverflow()
        {
            uint Size = ReadBe32(MdbOffset + 130);
            if (Size < 512)
                return;

            var First = ReadExtentRecord(MdbOffset + 134);
            var Tree = ReadExtentsFile(First, Size);
            if (Tree.Length < 512)
                return;

            int NodeSize = ReadBe16(Tree, 32);
            if ((NodeSize < 512) || (NodeSize > 65536) || ((NodeSize & (NodeSize - 1)) != 0))
                NodeSize = 512;

            uint NodeCount = ReadBe32(Tree, 36);
            if ((NodeCount == 0) || ((long)NodeCount * NodeSize > Tree.Length))
                NodeCount = (uint)(Tree.Length / NodeSize);

            for (uint N = 0; N < NodeCount; N++)
            {
                int NodeOffset = checked((int)(N * (uint)NodeSize));
                if (NodeOffset + NodeSize > Tree.Length)
                    break;
                if (Tree[NodeOffset + 8] != 0xFF)
                    continue;

                int RecordCount = ReadBe16(Tree, NodeOffset + 10);
                if ((RecordCount < 0) || (RecordCount > (NodeSize - 14) / 2))
                    continue;

                for (int R = 0; R < RecordCount; R++)
                {
                    int OffsetPos = NodeOffset + NodeSize - 2 * (R + 1);
                    int Record = ReadBe16(Tree, OffsetPos);
                    if ((Record < 14) || (Record + 7 > NodeSize))
                        continue;

                    int KeyLength = Tree[NodeOffset + Record];
                    int DataOffset = NodeOffset + Record + 1 + KeyLength;
                    if ((KeyLength < 7) || (DataOffset + 12 > NodeOffset + NodeSize))
                        continue;

                    byte Fork = Tree[NodeOffset + Record + 1];
                    uint Cnid = ReadBe32(Tree, NodeOffset + Record + 2);
                    uint Fabn = ReadBe16(Tree, NodeOffset + Record + 6);
                    var Rec = new ExtentRecord { Fabn = Fabn };
                    for (int I = 0; I < 3; I++)
                        AddExtent(Rec.Extents, Tree, DataOffset + I * 4);

                    var Key = ExtentsKey(Cnid, Fork);
                    if (!ExtentsOverflow.TryGetValue(Key, out var List))
                    {
                        List = new List<ExtentRecord>();
                        ExtentsOverflow[Key] = List;
                    }
                    List.Add(Rec);
                }
            }

            foreach (var List in ExtentsOverflow.Values)
                List.Sort((A, B) => A.Fabn.CompareTo(B.Fabn));
        }

        private List<Extent> ResolveFork(uint Cnid, List<Extent> First, uint Size)
        {
            var Result = new List<Extent>();
            if (First != null)
                Result.AddRange(First);
            AppendOverflow(Result, Cnid, 0, Size);
            return Result;
        }

        private void AppendOverflow(List<Extent> Extents, uint Cnid, byte Fork, uint Size)
        {
            if (!ExtentsOverflow.TryGetValue(ExtentsKey(Cnid, Fork), out var Records))
                return;

            long Covered = ExtentBytes(Extents);
            if (Covered >= Size)
                return;

            foreach (var Rec in Records)
                Extents.AddRange(Rec.Extents);
        }

        private long ExtentBytes(List<Extent> Extents)
        {
            long Result = 0;
            foreach (var E in Extents)
                Result += (long)E.Count * AllocationBlockSize;
            return Result;
        }

        private byte[] ReadExtentsFile(List<Extent> Extents, uint Size)
        {
            if (Size > Int32.MaxValue)
                throw new InvalidOperationException("HFS: file is too large");

            var Result = new byte[(int)Size];
            CopyExtents(Extents, Result, 0, Result.Length);
            return Result;
        }

        private void CopyExtents(List<Extent> Extents, byte[] Output, int Offset, int Count)
        {
            int Written = 0;
            foreach (var E in Extents)
            {
                if (Written >= Count)
                    break;

                long Source = (long)AllocationBase + (long)E.Start * AllocationBlockSize;
                long Length = (long)E.Count * AllocationBlockSize;
                if ((Source < 0) || (Source >= Data.Length) || (Length <= 0))
                    continue;

                int ToCopy = (int)Math.Min(Length, (long)Count - Written);
                ToCopy = (int)Math.Min(ToCopy, Data.Length - Source);
                if (ToCopy <= 0)
                    continue;

                Array.Copy(Data, Source, Output, Offset + Written, ToCopy);
                Written += ToCopy;
            }
        }

        private Node Find(string Path)
        {
            var Key = Normalize(Path);
            return Nodes.TryGetValue(Key, out var Node) ? Node : null;
        }

        private static string ExtentsKey(uint Cnid, byte Fork) => Cnid.ToString() + ":" + Fork.ToString();

        private List<Extent> ReadExtentRecord(long Offset) => ReadExtentRecord(Data, (int)Offset, out _);

        private static List<Extent> ReadExtentRecord(byte[] Data, int Offset, out long Total)
        {
            Total = 0;
            var Result = new List<Extent>();
            for (int I = 0; I < 3; I++)
            {
                uint Start = ReadBe16(Data, Offset + I * 4);
                uint Count = ReadBe16(Data, Offset + I * 4 + 2);
                if (Count != 0)
                {
                    Result.Add(new Extent { Start = Start, Count = Count });
                    Total += Count;
                }
            }
            return Result;
        }

        private static void AddExtent(List<Extent> Extents, byte[] Data, int Offset)
        {
            uint Start = ReadBe16(Data, Offset);
            uint Count = ReadBe16(Data, Offset + 2);
            if (Count != 0)
                Extents.Add(new Extent { Start = Start, Count = Count });
        }

        private static string DecodeName(byte[] Data, int Offset, int Length)
        {
            var Chars = new char[Length];
            for (int I = 0; I < Length; I++)
                Chars[I] = (char)Data[Offset + I];
            return new string(Chars);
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

        private ushort ReadBe16(long Offset) => ReadBe16(Data, Offset);

        private uint ReadBe32(long Offset) => ReadBe32(Data, Offset);
    }
}
