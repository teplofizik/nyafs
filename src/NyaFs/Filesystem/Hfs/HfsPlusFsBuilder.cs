using NyaFs.Filesystem.Universal;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NyaFs.Filesystem.Hfs
{
    /// <summary>
    /// Writes HFS+ (signature "H+") and HFSX (signature "HX", case sensitive)
    /// volumes from scratch: volume headers (primary and alternate), allocation
    /// bitmap file, catalog B-tree, extents overflow B-tree and attributes
    /// B-tree. Existing volumes are never edited.
    ///
    /// Allocation blocks are 4096 bytes. Data forks are allocated as a single
    /// run by default; <c>ExtentChunkBlocks</c> allows tests to force
    /// fragmentation so more than eight extents (and therefore extents overflow
    /// records) are produced.
    /// </summary>
    public sealed class HfsPlusFsBuilder : IFilesystemBuilder, IFilesystemStreamBuilder, IXattrBuilder, IFilesystemTimeBuilder
    {
        private const int BlockSize = 4096;
        private const int NodeSize = 4096;
        private const int AttrNodeSize = 4096;
        private const int ExtentNodeSize = 4096;
        private const int NodeHeaderSize = 14;
        private const int CatalogMaxKey = 516;   // 4 + 2 + 255*2
        private const int ExtentMaxKey = 10;     // fork + pad + fileID + startBlock
        private const int AttrMaxKey = 266;      // pad + fileID + startBlock + len + 127*2
        private const int HeaderRecordSize = 106;
        private const int HeaderUserDataSize = 128;

        private const long MinVolumeBytes = 1L << 20;
        private const long MaxVolumeBytes = 2L << 30;
        private const uint HfsEpochDelta = 2082844800;
        private const uint RootCnid = 2;
        private const uint FirstUserCnid = 16;
        private const uint ClumpSize = 0x10000;

        private const ushort SignatureHfsPlus = 0x482B;
        private const ushort SignatureHfsX = 0x4858;
        private const byte KeyCompareCaseFold = 0xCF;
        private const byte KeyCompareBinary = 0xBC;

        private const int MaxInlineXattrSize = 3700;

        private enum Kind
        {
            Dir,
            File,
            SymLink,
            Char,
            Block,
            Fifo,
            Socket
        }

        private sealed class Extent
        {
            public uint Start;
            public uint Count;
        }

        private sealed class Node
        {
            public string Path;
            public string Name;
            public Kind Kind;
            public byte[] Content = Array.Empty<byte>();
            public uint Major;
            public uint Minor;
            public uint User;
            public uint Group;
            public uint Mode;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();
            public uint Cnid;
            public readonly List<Extent> Extents = new List<Extent>();
            public readonly Dictionary<string, byte[]> Xattrs =
                new Dictionary<string, byte[]>(StringComparer.Ordinal);
            public DateTime Created;
            public DateTime Modified;
        }

        private sealed class TreeRecord
        {
            public byte[] Key;
            public byte[] Data;
        }

        private sealed class BuiltTree
        {
            public byte[] Image;
            public int NodeCount;
        }

        private readonly long RequestedBytes;
        private readonly string VolumeName;
        private readonly bool CaseSensitive;
        private readonly int ExtentChunkBlocks;
        private readonly uint Now;

        private readonly List<Node> Nodes = new List<Node>();
        private readonly Dictionary<string, Node> ByPath = new Dictionary<string, Node>(StringComparer.Ordinal);
        private Node Root;

        private int TotalBlocks;
        private bool[] Used;
        private int NextBlock;

        private int BitmapStart;
        private int BitmapBlocks;
        private int ExtentsStart;
        private int ExtentsBlocks;
        private int CatalogStart;
        private int CatalogBlocks;
        private int AttributesStart;
        private int AttributesBlocks;

        private int CatalogNodeCount;
        private int ExtentsNodeCount;
        private int AttributesNodeCount;

        public HfsPlusFsBuilder(long VolumeBytes, string VolumeName = null,
            bool CaseSensitive = false, int ExtentChunkBlocks = 0)
        {
            if (VolumeBytes < 0)
                throw new ArgumentOutOfRangeException(nameof(VolumeBytes));

            RequestedBytes = VolumeBytes;
            this.VolumeName = String.IsNullOrEmpty(VolumeName) ? "NYAHFSPLUS" : VolumeName;
            this.CaseSensitive = CaseSensitive;
            this.ExtentChunkBlocks = Math.Max(0, ExtentChunkBlocks);
            Now = (uint)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + HfsEpochDelta);
        }

        public void Directory(string Path, uint User, uint Group, uint Mode) =>
            Add(Path, Kind.Dir, null, User, Group, Mode);

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode) =>
            Add(Path, Kind.File, Content ?? Array.Empty<byte>(), User, Group, Mode);

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            Add(Path, Kind.SymLink, Encoding.UTF8.GetBytes(Target ?? ""), User, Group, Mode);

        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            AddDevice(Path, Kind.Char, Major, Minor, User, Group, Mode);

        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            AddDevice(Path, Kind.Block, Major, Minor, User, Group, Mode);

        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Add(Path, Kind.Fifo, null, User, Group, Mode);

        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Add(Path, Kind.Socket, null, User, Group, Mode);

        public void Xattr(string Path, string Name, byte[] Value)
        {
            string Normalized = Normalize(Path);
            if (!ByPath.TryGetValue(Normalized, out var Node))
                throw new InvalidOperationException("HFS+: xattr for unknown path '" + Path + "'");
            if (String.IsNullOrEmpty(Name) || (Name.Length > HfsPlusUnicode.MaxAttrNameLength))
                throw new InvalidOperationException(
                    $"HFS+: xattr name '{Name}' must be 1..{HfsPlusUnicode.MaxAttrNameLength} UTF-16 units");

            if ((Name.IndexOf('/') >= 0) || (Name.IndexOf('\0') >= 0))
                throw new InvalidOperationException("HFS+: invalid character in xattr name '" + Name + "'");

            if ((Value != null) && (Value.Length > MaxInlineXattrSize))
                throw new InvalidOperationException(
                    $"HFS+: xattr '{Name}' is {Value.Length} bytes; inline attributes are limited to " +
                    $"{MaxInlineXattrSize} bytes");

            Node.Xattrs[Name] = Value ?? Array.Empty<byte>();
        }

        public void SetItemTimes(string Path, DateTime Created, DateTime Modified)
        {
            if (ByPath.TryGetValue(Normalize(Path), out var Node))
            {
                Node.Created = Created;
                Node.Modified = Modified;
            }
        }

        /// <summary>Universal timestamp to the HFS 1904 epoch, or <paramref name="Default"/>.</summary>
        private uint HfsTime(DateTime Value, uint Default)
        {
            if (!NyaFs.Filesystem.Universal.Helper.FsHelper.HasTimestamp(Value))
                return Default;

            long Seconds = NyaFs.Filesystem.Universal.Helper.FsHelper.ToUnixSeconds(Value) + HfsEpochDelta;
            if (Seconds < 0)
                return 0;
            if (Seconds > uint.MaxValue)
                return uint.MaxValue;
            return (uint)Seconds;
        }

        private void AddDevice(string Path, Kind Kind, uint Major, uint Minor,
            uint User, uint Group, uint Mode)
        {
            if ((Major > 0xFF) || (Minor > 0xFFFFFF))
                throw new InvalidOperationException(
                    "HFS+: device numbers must fit Darwin dev_t (major <= 255, minor <= 0xFFFFFF)");

            var Node = Add(Path, Kind, null, User, Group, Mode);
            Node.Major = Major;
            Node.Minor = Minor;
        }

        private Node Add(string Path, Kind Kind, byte[] Content, uint User, uint Group, uint Mode)
        {
            string Normalized = Normalize(Path);
            if (ByPath.ContainsKey(Normalized))
                throw new InvalidOperationException("HFS+: duplicate path " + Path);

            string Name = NameOf(Normalized);
            if (Normalized.Length > 0)
            {
                if (!HfsPlusUnicode.IsValidName(Name, out string Error))
                    throw new InvalidOperationException($"HFS+: invalid name '{Name}': {Error}");
            }

            var Node = new Node
            {
                Path = Normalized,
                Name = Name,
                Kind = Kind,
                Content = Content ?? Array.Empty<byte>(),
                User = User,
                Group = Group,
                Mode = Mode & 0xFFF
            };

            if (Normalized.Length == 0)
            {
                if (Kind != Kind.Dir)
                    throw new InvalidOperationException("HFS+: the root element must be a directory");

                Root = Node;
            }
            else
            {
                string ParentPath = ParentOf(Normalized);
                if (!ByPath.TryGetValue(ParentPath, out Node Parent) || (Parent.Kind != Kind.Dir))
                    throw new InvalidOperationException(
                        "HFS+: parent directory does not exist for " + Path);

                Node.Parent = Parent;
                Parent.Children.Add(Node);
            }

            ByPath[Normalized] = Node;
            return Node;
        }

        public byte[] GetFilesystemImage()
        {
            if (Root == null)
                throw new InvalidOperationException("HFS+: root directory is not defined");
            if (!HfsPlusUnicode.IsValidName(VolumeName, out string NameError))
                throw new InvalidOperationException("HFS+: invalid volume name: " + NameError);

            PrepareLayout();

            Nodes.Clear();
            uint NextCnid = FirstUserCnid;
            Assign(Root, ref NextCnid);

            // Size the three metadata B-trees. Record sizes do not depend on the
            // allocated block numbers, so planned runs are enough for the first pass.
            var PlannedExtents = BuildExtentsRecords(false);
            var PlaceholderCatalog = BuildCatalogRecords(false);
            var Attributes = BuildAttributeRecords();

            ExtentsNodeCount = BuildTree(PlannedExtents, ExtentNodeSize, ExtentMaxKey,
                0, false).NodeCount;
            CatalogNodeCount = BuildTree(PlaceholderCatalog, NodeSize, CatalogMaxKey,
                CaseSensitive ? KeyCompareBinary : KeyCompareCaseFold, true).NodeCount;
            AttributesNodeCount = BuildTree(Attributes, AttrNodeSize, AttrMaxKey,
                0, true).NodeCount;

            AllocateMetadata();
            AllocateData(Root);

            var Extents = BuildTree(BuildExtentsRecords(true), ExtentNodeSize, ExtentMaxKey,
                0, false);
            var Catalog = BuildTree(BuildCatalogRecords(true), NodeSize, CatalogMaxKey,
                CaseSensitive ? KeyCompareBinary : KeyCompareCaseFold, true);
            var AttributeTree = BuildTree(BuildAttributeRecords(), AttrNodeSize, AttrMaxKey,
                0, true);

            if ((Extents.NodeCount != ExtentsNodeCount) ||
                (Catalog.NodeCount != CatalogNodeCount) ||
                (AttributeTree.NodeCount != AttributesNodeCount))
                throw new InvalidOperationException("HFS+: non-deterministic B-tree layout");

            int UsedBlocks = CountUsed();
            var Bitmap = BuildBitmap();
            var Image = new byte[(long)TotalBlocks * BlockSize];

            WriteAt(Image, (long)CatalogStart * BlockSize, Catalog.Image);
            WriteAt(Image, (long)ExtentsStart * BlockSize, Extents.Image);
            WriteAt(Image, (long)AttributesStart * BlockSize, AttributeTree.Image);
            WriteAt(Image, (long)BitmapStart * BlockSize,
                Pad(Bitmap, BitmapBlocks * BlockSize));
            WriteData(Image, Root);

            WriteVolumeHeader(Image, 1024, Catalog, Extents, AttributeTree, UsedBlocks);
            WriteVolumeHeader(Image, (long)TotalBlocks * BlockSize - 1024,
                Catalog, Extents, AttributeTree, UsedBlocks);

            return Image;
        }

        public void WriteFilesystemImage(Stream Output)
        {
            var Data = GetFilesystemImage();
            Output.Write(Data, 0, Data.Length);
        }

        private void PrepareLayout()
        {
            if (RequestedBytes < MinVolumeBytes)
                throw new InvalidOperationException(
                    $"HFS+: the volume is too small ({RequestedBytes} bytes, minimum {MinVolumeBytes})");
            if (RequestedBytes > MaxVolumeBytes)
                throw new InvalidOperationException(
                    $"HFS+: the volume is too large ({RequestedBytes} bytes, maximum {MaxVolumeBytes})");

            TotalBlocks = (int)(RequestedBytes / BlockSize);
            if (TotalBlocks < 32)
                throw new InvalidOperationException("HFS+: the volume is too small");
            if ((long)TotalBlocks * BlockSize > Int32.MaxValue)
                throw new InvalidOperationException(
                    "HFS+: images of 2 GiB or more cannot be built in memory");

            Used = new bool[TotalBlocks];
        }

        private void Assign(Node Node, ref uint NextCnid)
        {
            Node.Cnid = (Node == Root) ? RootCnid : NextCnid++;

            Nodes.Add(Node);
            foreach (var Child in Node.Children)
                Assign(Child, ref NextCnid);
        }

        private int BlocksFor(int Bytes) => (Bytes + BlockSize - 1) / BlockSize;

        private int BlocksFor(long Bytes) => (int)((Bytes + BlockSize - 1) / BlockSize);

        private void AllocateMetadata()
        {
            NextBlock = 1;
            MarkUsed(0);
            MarkUsed(TotalBlocks - 1);

            int BitmapBytes = (TotalBlocks + 7) / 8;
            BitmapBlocks = BlocksFor(BitmapBytes);
            BitmapStart = AllocateRaw(BitmapBlocks);

            ExtentsBlocks = BlocksFor(ExtentsNodeCount * (long)ExtentNodeSize);
            ExtentsStart = AllocateRaw(ExtentsBlocks);

            CatalogBlocks = BlocksFor(CatalogNodeCount * (long)NodeSize);
            CatalogStart = AllocateRaw(CatalogBlocks);

            AttributesBlocks = BlocksFor(AttributesNodeCount * (long)AttrNodeSize);
            AttributesStart = AllocateRaw(AttributesBlocks);
        }

        private int AllocateRaw(int Blocks)
        {
            if ((NextBlock + Blocks) > (TotalBlocks - 1))
                throw new InvalidOperationException("HFS+: the volume is too small for the metadata");

            int Start = NextBlock;
            for (int I = 0; I < Blocks; I++)
                MarkUsed(Start + I);
            NextBlock += Blocks;
            return Start;
        }

        private void AllocateData(Node Node)
        {
            int Blocks = BlocksFor(Node.Content.Length);
            if (Blocks > 0)
            {
                int Remaining = Blocks;
                while (Remaining > 0)
                {
                    int Count = (ExtentChunkBlocks > 0) ? Math.Min(ExtentChunkBlocks, Remaining) : Remaining;
                    if ((NextBlock + Count) > (TotalBlocks - 1))
                        throw new InvalidOperationException(
                            "HFS+: the volume is too small for the requested files");

                    int Start = NextBlock;
                    for (int I = 0; I < Count; I++)
                        MarkUsed(Start + I);

                    Node.Extents.Add(new Extent { Start = (uint)Start, Count = (uint)Count });
                    NextBlock += Count;
                    Remaining -= Count;

                    // Leave an unallocated gap so the next run becomes a separate
                    // extent (only when fragmentation was requested).
                    if ((Remaining > 0) && (ExtentChunkBlocks > 0))
                        NextBlock += 1;
                }
            }

            foreach (var Child in Node.Children)
                AllocateData(Child);
        }

        private void MarkUsed(int Block)
        {
            if ((Block < 0) || (Block >= TotalBlocks))
                throw new InvalidOperationException("HFS+: block allocation outside the volume");
            Used[Block] = true;
        }

        private int CountUsed()
        {
            int Count = 0;
            foreach (var Block in Used)
                if (Block)
                    Count++;
            return Count;
        }

        private byte[] BuildBitmap()
        {
            var Bitmap = new byte[(TotalBlocks + 7) / 8];
            for (int I = 0; I < TotalBlocks; I++)
                if (Used[I])
                    Bitmap[I >> 3] |= (byte)(0x80 >> (I & 7));
            return Bitmap;
        }

        private static byte[] Pad(byte[] Data, int Length)
        {
            if (Data.Length >= Length)
                return Data;

            var Result = new byte[Length];
            Array.Copy(Data, Result, Data.Length);
            return Result;
        }

        private void WriteData(byte[] Image, Node Node)
        {
            if ((Node.Content.Length > 0) && (Node.Extents.Count > 0))
            {
                int Written = 0;
                foreach (var Extent in Node.Extents)
                {
                    if (Written >= Node.Content.Length)
                        break;

                    long Offset = (long)Extent.Start * BlockSize;
                    int Chunk = (int)Math.Min((long)Extent.Count * BlockSize,
                        Node.Content.Length - Written);
                    Array.Copy(Node.Content, Written, Image, Offset, Chunk);
                    Written += Chunk;
                }
            }

            foreach (var Child in Node.Children)
                WriteData(Image, Child);
        }

        private static void WriteAt(byte[] Image, long Offset, byte[] Data) =>
            Array.Copy(Data, 0, Image, Offset, Data.Length);

        // ------------------------------------------------------------------
        // Catalog / extents / attributes records
        // ------------------------------------------------------------------

        private List<TreeRecord> BuildCatalogRecords(bool Actual)
        {
            var Records = new List<TreeRecord>();

            Records.Add(new TreeRecord
            {
                Key = CatalogKey(1, VolumeName),
                Data = FolderRecord(Root, Actual)
            });
            Records.Add(new TreeRecord
            {
                Key = CatalogKey(RootCnid, ""),
                Data = ThreadRecord(3, 1, VolumeName)
            });

            foreach (var Node in Nodes)
            {
                if (Node == Root)
                    continue;

                if (Node.Kind == Kind.Dir)
                {
                    Records.Add(new TreeRecord
                    {
                        Key = CatalogKey(Node.Parent.Cnid, Node.Name),
                        Data = FolderRecord(Node, Actual)
                    });
                    Records.Add(new TreeRecord
                    {
                        Key = CatalogKey(Node.Cnid, ""),
                        Data = ThreadRecord(3, Node.Parent.Cnid, Node.Name)
                    });
                }
                else
                {
                    Records.Add(new TreeRecord
                    {
                        Key = CatalogKey(Node.Parent.Cnid, Node.Name),
                        Data = FileRecord(Node, Actual)
                    });
                    Records.Add(new TreeRecord
                    {
                        Key = CatalogKey(Node.Cnid, ""),
                        Data = ThreadRecord(4, Node.Parent.Cnid, Node.Name)
                    });
                }
            }

            Records.Sort(CompareCatalogRecords);
            for (int I = 1; I < Records.Count; I++)
            {
                if (CompareCatalogRecords(Records[I - 1], Records[I]) == 0)
                    throw new InvalidOperationException(
                        "HFS+: duplicate name in one directory: '" +
                        HfsPlusUnicode.Decode(Records[I].Key, 6, ReadBe16(Records[I].Key, 4)) + "'");
            }

            return Records;
        }

        private int CompareCatalogRecords(TreeRecord A, TreeRecord B)
        {
            uint ParentA = ReadBe32(A.Key, 0);
            uint ParentB = ReadBe32(B.Key, 0);
            if (ParentA != ParentB)
                return ParentA.CompareTo(ParentB);

            int LengthA = ReadBe16(A.Key, 4);
            int LengthB = ReadBe16(B.Key, 4);
            string NameA = HfsPlusUnicode.Decode(A.Key, 6, LengthA);
            string NameB = HfsPlusUnicode.Decode(B.Key, 6, LengthB);
            return HfsPlusUnicode.Compare(NameA, NameB, CaseSensitive);
        }

        private byte[] CatalogKey(uint Parent, string Name)
        {
            string Stored = HfsPlusUnicode.Normalize(Name);
            if (Stored.Length > HfsPlusUnicode.MaxNameLength)
                throw new InvalidOperationException("HFS+: name is too long: " + Name);

            var Bytes = HfsPlusUnicode.Encode(Stored);
            var Key = new byte[6 + Bytes.Length];
            PutBe32(Key, 0, Parent);
            PutBe16(Key, 4, (ushort)Stored.Length);
            Array.Copy(Bytes, 0, Key, 6, Bytes.Length);
            return Key;
        }

        private byte[] FolderRecord(Node Node, bool Actual)
        {
            var Record = new byte[88];
            PutBe16(Record, 0, 1);
            // Folders must not carry kHFSThreadExistsMask; only the attributes
            // bit is allowed (fsck.hfsplus rejects it on directory records).
            ushort FolderFlags = 0;
            if (Node.Xattrs.Count > 0)
                FolderFlags |= 0x0004;   // has attributes
            PutBe16(Record, 2, FolderFlags);
            PutBe32(Record, 4, (uint)Node.Children.Count);
            PutBe32(Record, 8, Node.Cnid);
            uint FCreate = HfsTime(Node.Created, Now);
            uint FModify = HfsTime(Node.Modified, Now);
            PutBe32(Record, 12, FCreate);
            PutBe32(Record, 16, FModify);
            PutBe32(Record, 20, FModify);
            PutBe32(Record, 24, FModify);
            PutBe32(Record, 28, 0);
            PutBe32(Record, 32, Node.User);
            PutBe32(Record, 36, Node.Group);
            Record[40] = 0;
            Record[41] = 0;
            PutBe16(Record, 42, (ushort)(0x4000 | (Node.Mode & 0xFFF)));
            PutBe32(Record, 44, 0);
            PutBe32(Record, 80, 0);
            PutBe32(Record, 84, 0);
            return Record;
        }

        private byte[] FileRecord(Node Node, bool Actual)
        {
            var Record = new byte[248];
            ushort Flags = 0x0002; // thread exists
            if (Node.Xattrs.Count > 0)
                Flags |= 0x0004;

            ushort FileMode;
            uint Special = 0;
            switch (Node.Kind)
            {
                case Kind.SymLink: FileMode = 0xA000; break;
                case Kind.Char: FileMode = 0x2000; Special = MakeDevice(Node); break;
                case Kind.Block: FileMode = 0x6000; Special = MakeDevice(Node); break;
                case Kind.Fifo: FileMode = 0x1000; break;
                case Kind.Socket: FileMode = 0xC000; break;
                default: FileMode = 0x8000; break;
            }

            PutBe16(Record, 0, 2);
            PutBe16(Record, 2, Flags);
            PutBe32(Record, 8, Node.Cnid);
            uint FCreate = HfsTime(Node.Created, Now);
            uint FModify = HfsTime(Node.Modified, Now);
            PutBe32(Record, 12, FCreate);
            PutBe32(Record, 16, FModify);
            PutBe32(Record, 20, FModify);
            PutBe32(Record, 24, FModify);
            PutBe32(Record, 28, 0);
            PutBe32(Record, 32, Node.User);
            PutBe32(Record, 36, Node.Group);
            Record[40] = 0;
            Record[41] = 0;
            PutBe16(Record, 42, (ushort)(FileMode | (Node.Mode & 0xFFF)));
            PutBe32(Record, 44, Special);
            PutBe32(Record, 80, 0);
            PutBe32(Record, 84, 0);

            WriteFork(Record, 88, Node, Actual);
            // Resource fork stays empty.
            PutBe32(Record, 168 + 8, 0);
            PutBe32(Record, 168 + 12, 0);

            return Record;
        }

        private static uint MakeDevice(Node Node) =>
            (Node.Major << 24) | (Node.Minor & 0xFFFFFF);

        private static byte[] ThreadRecord(ushort Type, uint Parent, string Name)
        {
            string Stored = HfsPlusUnicode.Normalize(Name);
            var Bytes = HfsPlusUnicode.Encode(Stored);
            var Record = new byte[10 + Bytes.Length];
            PutBe16(Record, 0, Type);
            PutBe16(Record, 2, 0);
            PutBe32(Record, 4, Parent);
            PutBe16(Record, 8, (ushort)Stored.Length);
            Array.Copy(Bytes, 0, Record, 10, Bytes.Length);
            return Record;
        }

        private List<TreeRecord> BuildExtentsRecords(bool Actual)
        {
            var Records = new List<TreeRecord>();

            foreach (var Node in Nodes)
            {
                var Extents = Actual ? Node.Extents : PlanExtents(Node);
                if (Extents.Count <= 8)
                    continue;

                int Logical = 0;
                for (int I = 0; I < Extents.Count; I++)
                {
                    if ((I >= 8) && (((I - 8) % 8) == 0))
                    {
                        var Key = new byte[10];
                        Key[0] = 0; // data fork
                        Key[1] = 0;
                        PutBe32(Key, 2, Node.Cnid);
                        PutBe32(Key, 6, (uint)Logical);
                        var Data = new byte[64];

                        for (int J = 0; J < 8; J++)
                        {
                            int Index = I + J;
                            if (Index < Extents.Count)
                                PutExtent(Data, J * 8, Extents[Index], Actual);
                        }

                        Records.Add(new TreeRecord { Key = Key, Data = Data });
                    }
                    Logical += (int)Extents[I].Count;
                }
            }

            Records.Sort((A, B) =>
            {
                int Fork = A.Key[0].CompareTo(B.Key[0]);
                if (Fork != 0)
                    return Fork;

                uint CnidA = ReadBe32(A.Key, 2);
                uint CnidB = ReadBe32(B.Key, 2);
                if (CnidA != CnidB)
                    return CnidA.CompareTo(CnidB);

                return ReadBe32(A.Key, 6).CompareTo(ReadBe32(B.Key, 6));
            });

            return Records;
        }

        /// <summary>Run layout that does not depend on the actual start blocks.</summary>
        private List<Extent> PlanExtents(Node Node)
        {
            var Result = new List<Extent>();
            int Blocks = BlocksFor(Node.Content.Length);
            int Remaining = Blocks;

            while (Remaining > 0)
            {
                int Count = (ExtentChunkBlocks > 0) ? Math.Min(ExtentChunkBlocks, Remaining) : Remaining;
                Result.Add(new Extent { Start = 0, Count = (uint)Count });
                Remaining -= Count;
            }

            return Result;
        }

        private static void PutExtent(byte[] Data, int Offset, Extent Extent, bool Actual)
        {
            PutBe32(Data, Offset, Actual ? Extent.Start : 0);
            PutBe32(Data, Offset + 4, Extent.Count);
        }

        private List<TreeRecord> BuildAttributeRecords()
        {
            var Records = new List<TreeRecord>();

            foreach (var Node in Nodes)
            {
                foreach (var Xattr in Node.Xattrs)
                {
                    string Name = Xattr.Key;
                    if (Name.Length > HfsPlusUnicode.MaxAttrNameLength)
                        throw new InvalidOperationException("HFS+: xattr name is too long: " + Name);

                    var NameBytes = HfsPlusUnicode.Encode(Name);
                    var Key = new byte[12 + NameBytes.Length];
                    PutBe16(Key, 0, 0);
                    PutBe32(Key, 2, Node.Cnid);
                    PutBe32(Key, 6, 0);
                    PutBe16(Key, 10, (ushort)Name.Length);
                    Array.Copy(NameBytes, 0, Key, 12, NameBytes.Length);

                    var Data = new byte[16 + Xattr.Value.Length];
                    PutBe32(Data, 0, 0x10);
                    PutBe32(Data, 4, 0);
                    PutBe32(Data, 8, 0);
                    PutBe32(Data, 12, (uint)Xattr.Value.Length);
                    Array.Copy(Xattr.Value, 0, Data, 16, Xattr.Value.Length);

                    Records.Add(new TreeRecord { Key = Key, Data = Data });
                }
            }

            Records.Sort((A, B) =>
            {
                uint CnidA = ReadBe32(A.Key, 2);
                uint CnidB = ReadBe32(B.Key, 2);
                if (CnidA != CnidB)
                    return CnidA.CompareTo(CnidB);

                string NameA = HfsPlusUnicode.Decode(A.Key, 12, ReadBe16(A.Key, 10));
                string NameB = HfsPlusUnicode.Decode(B.Key, 12, ReadBe16(B.Key, 10));
                int Compared = HfsPlusUnicode.BinaryCompare(NameA, NameB);
                if (Compared != 0)
                    return Compared;

                return ReadBe32(A.Key, 6).CompareTo(ReadBe32(B.Key, 6));
            });

            return Records;
        }

        private void WriteFork(byte[] Record, int Offset, Node Node, bool Actual)
        {
            long LogicalSize = Node.Content.Length;
            int Blocks = BlocksFor(LogicalSize);

            PutBe64(Record, Offset, (ulong)LogicalSize);
            PutBe32(Record, Offset + 8, ClumpSize);
            PutBe32(Record, Offset + 12, (uint)(Actual ? Blocks : 0));

            for (int I = 0; I < 8; I++)
            {
                if (I < Node.Extents.Count)
                    PutExtent(Record, Offset + 16 + I * 8, Node.Extents[I], Actual);
                else
                {
                    PutBe32(Record, Offset + 16 + I * 8, 0);
                    PutBe32(Record, Offset + 16 + I * 8 + 4, 0);
                }
            }
        }

        // ------------------------------------------------------------------
        // B-tree writer
        // ------------------------------------------------------------------

        private BuiltTree BuildTree(List<TreeRecord> Records, int NodeSize, int MaxKeyLength,
            byte KeyCompareType, bool VariableIndexKeys)
        {
            if (Records.Count == 0)
            {
                // An empty tree is a header node only (depth 0, no root), which is
                // what Linux creates for an empty attributes B-tree.
                var Empty = BuildHeaderNode(NodeSize, 0, 0, 0, 0, 0, MaxKeyLength, 1,
                    KeyCompareType, VariableIndexKeys);
                return new BuiltTree { Image = Empty, NodeCount = 1 };
            }

            var Leaves = PackLeaves(Records, NodeSize);

            var LevelEntries = new List<(byte[] Key, int Child)>();
            for (int I = 0; I < Leaves.Count; I++)
            {
                if (Leaves[I].Count > 0)
                    LevelEntries.Add((Leaves[I][0].Key, 1 + I));
            }

            int NextNode = 1 + Leaves.Count;
            var Levels = new List<List<List<(byte[] Key, int Child)>>>();
            var LevelNodes = new List<List<int>>();

            while (LevelEntries.Count > 1)
            {
                var Groups = PackIndex(LevelEntries, NodeSize, MaxKeyLength, VariableIndexKeys);
                var Numbers = new List<int>();
                var Next = new List<(byte[] Key, int Child)>();

                foreach (var Group in Groups)
                {
                    int Number = NextNode++;
                    Numbers.Add(Number);
                    Next.Add((Group[0].Key, Number));
                }

                Levels.Add(Groups);
                LevelNodes.Add(Numbers);
                LevelEntries = Next;
            }

            int Depth = 1 + Levels.Count;
            int RootNode = (Leaves.Count == 1) ? 1 : LevelNodes[LevelNodes.Count - 1][0];
            int TotalNodes = NextNode;

            int FirstLeaf = (Records.Count > 0) ? 1 : 0;
            int LastLeaf = (Records.Count > 0) ? Leaves.Count : 0;

            var Result = new List<byte[]>(TotalNodes);
            for (int I = 0; I < TotalNodes; I++)
                Result.Add(null);

            Result[0] = BuildHeaderNode(NodeSize, Depth, RootNode, Records.Count,
                FirstLeaf, LastLeaf, MaxKeyLength, TotalNodes, KeyCompareType, VariableIndexKeys);

            for (int I = 0; I < Leaves.Count; I++)
            {
                uint Flink = (uint)((I + 1 < Leaves.Count) ? 2 + I : 0);
                uint Blink = (uint)((I > 0) ? I : 0);
                Result[1 + I] = BuildLeafNode(Leaves[I], NodeSize, Flink, Blink);
            }

            for (int L = 0; L < Levels.Count; L++)
            {
                int Height = L + 2;
                for (int G = 0; G < Levels[L].Count; G++)
                {
                    uint Flink = (uint)((G + 1 < Levels[L].Count) ? LevelNodes[L][G + 1] : 0);
                    uint Blink = (uint)((G > 0) ? LevelNodes[L][G - 1] : 0);
                    Result[LevelNodes[L][G]] = BuildIndexNode(Levels[L][G], NodeSize,
                        MaxKeyLength, VariableIndexKeys, Height, Flink, Blink);
                }
            }

            int Length = 0;
            foreach (var Node in Result)
            {
                if (Node == null)
                    throw new InvalidOperationException("HFS+: incomplete B-tree node layout");
                Length += Node.Length;
            }

            var Image = new byte[Length];
            int Offset = 0;
            foreach (var Node in Result)
            {
                Array.Copy(Node, 0, Image, Offset, Node.Length);
                Offset += Node.Length;
            }

            return new BuiltTree { Image = Image, NodeCount = TotalNodes };
        }

        private static List<List<TreeRecord>> PackLeaves(List<TreeRecord> Records, int NodeSize)
        {
            var Result = new List<List<TreeRecord>>();
            var Current = new List<TreeRecord>();
            int Used = NodeHeaderSize;

            foreach (var Record in Records)
            {
                if (Record.Key.Length > 0xFFFF)
                    throw new InvalidOperationException("HFS+: a B-tree key is too long");

                int Length = 2 + Record.Key.Length + Record.Data.Length;
                Length += (Length & 1);

                if ((Current.Count > 0) &&
                    (Used + Length + 2 * (Current.Count + 2) > NodeSize))
                {
                    Result.Add(Current);
                    Current = new List<TreeRecord>();
                    Used = NodeHeaderSize;
                }

                if (Used + Length + 2 * (Current.Count + 2) > NodeSize)
                    throw new InvalidOperationException("HFS+: a B-tree record does not fit in a node");

                Used += Length;
                Current.Add(Record);
            }

            if (Current.Count > 0)
                Result.Add(Current);
            return Result;
        }

        private static List<List<(byte[] Key, int Child)>> PackIndex(
            List<(byte[] Key, int Child)> Entries, int NodeSize, int MaxKeyLength,
            bool VariableIndexKeys)
        {
            var Result = new List<List<(byte[] Key, int Child)>>();
            var Current = new List<(byte[] Key, int Child)>();
            int Used = NodeHeaderSize;

            foreach (var Entry in Entries)
            {
                int Length = VariableIndexKeys
                    ? (2 + Entry.Key.Length + 4)
                    : (2 + MaxKeyLength + 4);
                Length += (Length & 1);

                if ((Current.Count > 0) &&
                    (Used + Length + 2 * (Current.Count + 2) > NodeSize))
                {
                    Result.Add(Current);
                    Current = new List<(byte[] Key, int Child)>();
                    Used = NodeHeaderSize;
                }

                if (Used + Length + 2 * (Current.Count + 2) > NodeSize)
                    throw new InvalidOperationException("HFS+: a B-tree index record does not fit in a node");

                Used += Length;
                Current.Add(Entry);
            }

            if (Current.Count > 0)
                Result.Add(Current);
            return Result;
        }

        private static byte[] BuildHeaderNode(int NodeSize, int Depth, int RootNode,
            int LeafRecords, int FirstLeaf, int LastLeaf, int MaxKeyLength, int TotalNodes,
            byte KeyCompareType, bool VariableIndexKeys)
        {
            int MapStart = NodeHeaderSize + HeaderRecordSize + HeaderUserDataSize;
            int TableBytes = 2 * (3 + 1);
            int MapCapacity = (NodeSize - MapStart - TableBytes) * 8;
            if (TotalNodes > MapCapacity)
                throw new InvalidOperationException(
                    "HFS+: B-tree needs more nodes than a single map record can describe");

            var Node = new byte[NodeSize];
            Node[8] = 1; // header node
            Node[9] = 0;
            PutBe16(Node, 10, 3);

            int Header = NodeHeaderSize;
            PutBe16(Node, Header + 0, (ushort)Depth);
            PutBe32(Node, Header + 2, (uint)RootNode);
            PutBe32(Node, Header + 6, (uint)LeafRecords);
            PutBe32(Node, Header + 10, (uint)FirstLeaf);
            PutBe32(Node, Header + 14, (uint)LastLeaf);
            PutBe16(Node, Header + 18, (ushort)NodeSize);
            PutBe16(Node, Header + 20, (ushort)MaxKeyLength);
            PutBe32(Node, Header + 22, (uint)TotalNodes);
            PutBe32(Node, Header + 26, 0);
            PutBe16(Node, Header + 30, 0);

            int Clump = NodeSize * 64;
            if (Clump > 0x400000)
                Clump = 0x400000;
            PutBe32(Node, Header + 32, (uint)Clump);
            Node[Header + 36] = 0;
            Node[Header + 37] = KeyCompareType;
            PutBe32(Node, Header + 38, (uint)(0x00000002 | (VariableIndexKeys ? 0x00000004 : 0)));

            for (int I = 0; I < TotalNodes; I++)
                Node[MapStart + (I >> 3)] |= (byte)(0x80 >> (I & 7));

            int FreeStart = MapStart + (NodeSize - MapStart - TableBytes);
            PutBe16(Node, NodeSize - 2, (ushort)NodeHeaderSize);
            PutBe16(Node, NodeSize - 4, (ushort)(NodeHeaderSize + HeaderRecordSize));
            PutBe16(Node, NodeSize - 6, (ushort)MapStart);
            PutBe16(Node, NodeSize - 8, (ushort)FreeStart);
            return Node;
        }

        private static byte[] BuildLeafNode(List<TreeRecord> Records, int NodeSize,
            uint Flink, uint Blink)
        {
            var Node = new byte[NodeSize];
            PutBe32(Node, 0, Flink);
            PutBe32(Node, 4, Blink);
            Node[8] = 0xFF; // leaf
            Node[9] = 1;
            PutBe16(Node, 10, (ushort)Records.Count);

            int Offset = NodeHeaderSize;
            for (int I = 0; I < Records.Count; I++)
            {
                var Record = Records[I];
                PutBe16(Node, Offset, (ushort)Record.Key.Length);
                Array.Copy(Record.Key, 0, Node, Offset + 2, Record.Key.Length);
                Array.Copy(Record.Data, 0, Node, Offset + 2 + Record.Key.Length, Record.Data.Length);
                PutBe16(Node, NodeSize - 2 * (I + 1), (ushort)Offset);

                int Length = 2 + Record.Key.Length + Record.Data.Length;
                Length += (Length & 1);
                Offset += Length;
            }

            PutBe16(Node, NodeSize - 2 * (Records.Count + 1), (ushort)Offset);
            return Node;
        }

        private static byte[] BuildIndexNode(List<(byte[] Key, int Child)> Entries, int NodeSize,
            int MaxKeyLength, bool VariableIndexKeys, int Height, uint Flink, uint Blink)
        {
            var Node = new byte[NodeSize];
            PutBe32(Node, 0, Flink);
            PutBe32(Node, 4, Blink);
            Node[8] = 0;
            Node[9] = (byte)Height;
            PutBe16(Node, 10, (ushort)Entries.Count);

            int Offset = NodeHeaderSize;
            for (int I = 0; I < Entries.Count; I++)
            {
                var Entry = Entries[I];
                int KeyLength = VariableIndexKeys ? Entry.Key.Length : MaxKeyLength;
                PutBe16(Node, Offset, (ushort)KeyLength);
                Array.Copy(Entry.Key, 0, Node, Offset + 2,
                    Math.Min(Entry.Key.Length, MaxKeyLength));
                PutBe32(Node, Offset + 2 + KeyLength, (uint)Entry.Child);
                PutBe16(Node, NodeSize - 2 * (I + 1), (ushort)Offset);

                int Length = 2 + KeyLength + 4;
                Length += (Length & 1);
                Offset += Length;
            }

            PutBe16(Node, NodeSize - 2 * (Entries.Count + 1), (ushort)Offset);
            return Node;
        }

        // ------------------------------------------------------------------
        // Volume header
        // ------------------------------------------------------------------

        private void WriteVolumeHeader(byte[] Image, long Offset, BuiltTree Catalog,
            BuiltTree Extents, BuiltTree Attributes, int UsedBlocks)
        {
            PutBe16(Image, Offset + 0, CaseSensitive ? SignatureHfsX : SignatureHfsPlus);
            PutBe16(Image, Offset + 2, CaseSensitive ? (ushort)5 : (ushort)4);
            PutBe32(Image, Offset + 4, 0x80000100);
            PutBe32(Image, Offset + 8, 0x31302E30); // "10.0", as mkfs.hfsplus
            PutBe32(Image, Offset + 12, 0);
            PutBe32(Image, Offset + 16, Now);
            PutBe32(Image, Offset + 20, Now);
            PutBe32(Image, Offset + 24, 0);
            PutBe32(Image, Offset + 28, Now);

            PutBe32(Image, Offset + 32, (uint)CountNodes(false));
            PutBe32(Image, Offset + 36, (uint)CountNodes(true));

            PutBe32(Image, Offset + 40, BlockSize);
            PutBe32(Image, Offset + 44, (uint)TotalBlocks);
            PutBe32(Image, Offset + 48, (uint)(TotalBlocks - UsedBlocks));
            PutBe32(Image, Offset + 52, (uint)NextBlock);
            PutBe32(Image, Offset + 56, ClumpSize);
            PutBe32(Image, Offset + 60, ClumpSize);
            PutBe32(Image, Offset + 64, NextCnid);
            PutBe32(Image, Offset + 68, 0);
            PutBe64(Image, Offset + 72, 1);

            WriteHeaderFork(Image, Offset + 112, BitmapStart, BitmapBlocks,
                BitmapBlocks * (long)BlockSize);
            WriteHeaderFork(Image, Offset + 192, ExtentsStart, ExtentsBlocks,
                Extents.NodeCount * (long)ExtentNodeSize);
            WriteHeaderFork(Image, Offset + 272, CatalogStart, CatalogBlocks,
                Catalog.NodeCount * (long)NodeSize);
            WriteHeaderFork(Image, Offset + 352, AttributesStart, AttributesBlocks,
                Attributes.NodeCount * (long)AttrNodeSize);
            // Startup file is empty.
        }

        private static void WriteHeaderFork(byte[] Image, long Offset, int Start, int Blocks,
            long LogicalSize)
        {
            PutBe64(Image, Offset, (ulong)LogicalSize);
            PutBe32(Image, Offset + 8, (uint)Math.Min(LogicalSize, 0xFFFFFFFFL));
            PutBe32(Image, Offset + 12, (uint)Blocks);
            PutBe32(Image, Offset + 16, (uint)Start);
            PutBe32(Image, Offset + 20, (uint)Blocks);
        }

        private int CountNodes(bool Directories)
        {
            int Count = 0;
            foreach (var Node in Nodes)
            {
                if (Node == Root)
                    continue;
                if ((Node.Kind == Kind.Dir) == Directories)
                    Count++;
            }
            return Count;
        }

        private uint NextCnid
        {
            get
            {
                uint Max = RootCnid;
                foreach (var Node in Nodes)
                    if (Node.Cnid > Max)
                        Max = Node.Cnid;
                return Max + 1;
            }
        }

        private static string Normalize(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == "/") || (Path == "."))
                return "";

            string Result = Path.Replace('\\', '/').Trim();
            if (Result.StartsWith("/", StringComparison.Ordinal))
                Result = Result.Substring(1);
            return Result.TrimEnd('/');
        }

        private static string ParentOf(string Path)
        {
            int Pos = Path.LastIndexOf('/');
            return (Pos < 0) ? "" : Path.Substring(0, Pos);
        }

        private static string NameOf(string Path)
        {
            int Pos = Path.LastIndexOf('/');
            return (Pos < 0) ? Path : Path.Substring(Pos + 1);
        }

        private static void PutBe16(byte[] Data, long Offset, ushort Value)
        {
            int O = checked((int)Offset);
            Data[O] = (byte)(Value >> 8);
            Data[O + 1] = (byte)Value;
        }

        private static void PutBe32(byte[] Data, long Offset, uint Value)
        {
            int O = checked((int)Offset);
            Data[O] = (byte)(Value >> 24);
            Data[O + 1] = (byte)(Value >> 16);
            Data[O + 2] = (byte)(Value >> 8);
            Data[O + 3] = (byte)Value;
        }

        private static void PutBe64(byte[] Data, long Offset, ulong Value)
        {
            PutBe32(Data, Offset, (uint)(Value >> 32));
            PutBe32(Data, Offset + 4, (uint)Value);
        }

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
    }
}
