using NyaFs.Filesystem.Universal;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NyaFs.Filesystem.Hfs
{
    /// <summary>
    /// Writes HFS (classic, Mac OS Standard) volumes: the MDB in block 2, an
    /// alternate MDB in the last-but-one 512-byte block, the volume bitmap,
    /// a catalog B-tree with folder/file and thread records, and an empty
    /// extents B-tree. Allocation blocks are 512 bytes or larger (sized so the
    /// volume never needs more than 65535 of them, the HFS extent limit), so
    /// every data fork fits in a single extent and no extents overflow records
    /// are needed.
    /// </summary>
    public sealed class HfsFsBuilder : IFilesystemBuilder, IFilesystemStreamBuilder, IFilesystemTimeBuilder
    {
        private const int SectorSize = 512;
        private const int MdbOffset = 1024;
        private const int NodeSize = 512;
        private const int NodeHeaderSize = 14;
        private const int MaxCatalogKey = 37;
        private const int MaxExtentsKey = 7;
        private const int DirectoryRecordSize = 70;
        private const int FileRecordSize = 102;
        private const int ThreadRecordSize = 46;
        private const uint HfsEpochDelta = 2082844800;

        private enum Kind
        {
            Dir,
            File
        }

        private sealed class Node
        {
            public string Path;
            public string Name;
            public Kind Kind;
            public byte[] Content;
            public Node Parent;
            public readonly List<Node> Children = new List<Node>();
            public uint Cnid;
            public long StartBlock;
            public int BlockCount;
            public DateTime Created;
            public DateTime Modified;
        }

        private readonly long VolumeBytes;
        private readonly string VolumeName;
        private readonly uint Now;

        private readonly List<Node> Nodes = new List<Node>();
        private readonly Dictionary<string, Node> ByPath = new Dictionary<string, Node>(StringComparer.Ordinal);
        private Node Root;

        private int AllocationBlockSize;
        private int AllocationBlocks;
        private int VolumeSectors;
        private int AllocationStartSector;
        private int BitmapSectors;

        private int CatalogNodeCount;
        private int CatalogStartBlock;
        private int CatalogBlocks;
        private int ExtentsNodeCount;
        private int ExtentsStartBlock;
        private int ExtentsBlocks;
        private int NextBlock;
        private uint NextCnid;

        private byte[] CatalogImage;
        private byte[] ExtentsImage;
        private byte[] VolumeBitmap;

        public HfsFsBuilder(long VolumeBytes, string VolumeName = null)
        {
            if (VolumeBytes < 0)
                throw new ArgumentOutOfRangeException(nameof(VolumeBytes));

            this.VolumeBytes = VolumeBytes;
            this.VolumeName = String.IsNullOrEmpty(VolumeName) ? "NYAHFS" : VolumeName;
            Now = (uint)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + HfsEpochDelta);
        }

        public void Directory(string Path, uint User, uint Group, uint Mode) =>
            Add(Path, Kind.Dir, null);

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode) =>
            Add(Path, Kind.File, Content ?? Array.Empty<byte>());

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            throw new InvalidOperationException("HFS classic has no symbolic links");

        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            throw new InvalidOperationException("HFS classic has no device nodes");

        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            throw new InvalidOperationException("HFS classic has no device nodes");

        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            throw new InvalidOperationException("HFS classic has no fifos");

        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            throw new InvalidOperationException("HFS classic has no sockets");

        private void Add(string Path, Kind Kind, byte[] Content)
        {
            string Normalized = Normalize(Path);
            if (ByPath.ContainsKey(Normalized))
                throw new InvalidOperationException("HFS: duplicate path " + Path);

            var Node = new Node
            {
                Path = Normalized,
                Name = NameOf(Normalized),
                Kind = Kind,
                Content = Content
            };

            if (Normalized.Length == 0)
            {
                if (Kind != Kind.Dir)
                    throw new InvalidOperationException("HFS: the root element must be a directory");

                Root = Node;
            }
            else
            {
                string ParentPath = ParentOf(Normalized);
                if (!ByPath.TryGetValue(ParentPath, out Node Parent) || (Parent.Kind != Kind.Dir))
                    throw new InvalidOperationException(
                        "HFS: parent directory does not exist for " + Path);

                Node.Parent = Parent;
                Parent.Children.Add(Node);
            }

            ByPath[Normalized] = Node;
        }

        public byte[] GetFilesystemImage()
        {
            if (Root == null)
                throw new InvalidOperationException("HFS: root directory is not defined");

            PrepareLayout();

            Nodes.Clear();
            NextCnid = 16;
            Assign(Root);

            // The catalog node count depends only on the record sizes, so it is
            // known before the forks are allocated.
            CatalogNodeCount = BuildTree(CatalogRecords(false), MaxCatalogKey).Nodes.Count;

            NextBlock = 0;
            CatalogBlocks = BlocksFor(CatalogNodeCount);
            CatalogStartBlock = Allocate(CatalogBlocks);

            AllocateData(Root);

            ExtentsNodeCount = 1;
            ExtentsBlocks = BlocksFor(ExtentsNodeCount);
            ExtentsStartBlock = Allocate(ExtentsBlocks);

            var Extents = BuildTree(new List<Record>(), MaxExtentsKey);
            ExtentsImage = Extents.Image;

            var Catalog = BuildTree(CatalogRecords(true), MaxCatalogKey);
            CatalogImage = Catalog.Image;
            CatalogNodeCount = Catalog.Nodes.Count;

            BuildBitmap();

            var Image = new byte[checked(VolumeSectors * SectorSize)];
            WriteBlob(Image, CatalogStartBlock, CatalogImage);
            WriteBlob(Image, ExtentsStartBlock, ExtentsImage);
            WriteData(Image, Root);
            WriteBitmap(Image);
            WriteMdb(Image, MdbOffset);
            WriteMdb(Image, (VolumeSectors - 2) * SectorSize);

            return Image;
        }

        public void WriteFilesystemImage(Stream Output)
        {
            var Data = GetFilesystemImage();
            Output.Write(Data, 0, Data.Length);
        }

        private int BlocksFor(int NodeCount) =>
            (NodeCount * NodeSize + AllocationBlockSize - 1) / AllocationBlockSize;

        private void PrepareLayout()
        {
            if (VolumeBytes < 8 * SectorSize)
                throw new InvalidOperationException("HFS: the volume is too small");

            VolumeSectors = (int)(VolumeBytes / SectorSize);

            // HFS extents hold 16-bit allocation block numbers.
            long Needed = (VolumeBytes + 65535L * SectorSize - 1) / (65535L * SectorSize);
            AllocationBlockSize = SectorSize;
            while (AllocationBlockSize < Needed * SectorSize)
                AllocationBlockSize *= 2;

            int SectorPerBlock = AllocationBlockSize / SectorSize;

            int Start = 3;
            int Blocks = (int)(((long)(VolumeSectors - 2 - Start) * SectorSize) /
                AllocationBlockSize);
            for (int I = 0; I < 8; I++)
            {
                int BitmapBytes = (Blocks + 7) / 8;
                int BitmapSectorsNow = (BitmapBytes + SectorSize - 1) / SectorSize;
                int NewStart = 3 + BitmapSectorsNow;
                NewStart = ((NewStart + SectorPerBlock - 1) / SectorPerBlock) * SectorPerBlock;
                if (NewStart + 2 >= VolumeSectors)
                    throw new InvalidOperationException("HFS: the volume is too small");

                int NewBlocks = (int)(((long)(VolumeSectors - 2 - NewStart) * SectorSize) /
                    AllocationBlockSize);
                if ((NewStart == Start) && (NewBlocks == Blocks))
                    break;

                Start = NewStart;
                Blocks = NewBlocks;
            }

            if ((Blocks < 1) || (Blocks > 65535))
                throw new InvalidOperationException(
                    "HFS: the volume is too small or too large for the writer");

            AllocationStartSector = Start;
            AllocationBlocks = Blocks;
            BitmapSectors = Start - 3;
        }

        private void Assign(Node Node)
        {
            Node.Cnid = (Node == Root) ? 2 : NextCnid++;

            Nodes.Add(Node);
            foreach (var Child in Node.Children)
                Assign(Child);
        }

        private int Allocate(int BlockCount)
        {
            if (NextBlock + BlockCount > AllocationBlocks)
                throw new InvalidOperationException(
                    "HFS: the volume is too small for the requested files");

            int Start = NextBlock;
            NextBlock += BlockCount;
            return Start;
        }

        private void AllocateData(Node Node)
        {
            if (Node.Kind == Kind.File)
            {
                int Blocks = (Node.Content.Length + AllocationBlockSize - 1) / AllocationBlockSize;
                Node.StartBlock = (Blocks == 0) ? 0 : Allocate(Blocks);
                Node.BlockCount = Blocks;
            }

            foreach (var Child in Node.Children)
                AllocateData(Child);
        }

        private sealed class Record
        {
            public byte[] Key;
            public byte[] Data;
        }

        private sealed class TreeBuild
        {
            public List<byte[]> Nodes = new List<byte[]>();
            public byte[] Image;
            public int Depth;
            public int Root;
            public int LeafCount;
            public int FirstLeaf;
            public int LastLeaf;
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

        private List<Record> CatalogRecords(bool Actual)
        {
            var Result = new List<Record>();

            Result.Add(new Record
            {
                Key = CatalogKey(1, VolumeName),
                Data = DirectoryRecord(Root, 2, (uint)Root.Children.Count)
            });
            Result.Add(new Record
            {
                Key = CatalogKey(2, ""),
                Data = ThreadRecord(3, 1, VolumeName)
            });

            foreach (var Node in Nodes)
            {
                if (Node == Root)
                    continue;

                if (Node.Kind == Kind.Dir)
                {
                    Result.Add(new Record
                    {
                        Key = CatalogKey(Node.Parent.Cnid, Node.Name),
                        Data = DirectoryRecord(Node, Node.Cnid, (uint)Node.Children.Count)
                    });
                    Result.Add(new Record
                    {
                        Key = CatalogKey(Node.Cnid, ""),
                        Data = ThreadRecord(3, Node.Parent.Cnid, Node.Name)
                    });
                }
                else
                {
                    Result.Add(new Record
                    {
                        Key = CatalogKey(Node.Parent.Cnid, Node.Name),
                        Data = FileRecord(Node, Actual)
                    });
                    Result.Add(new Record
                    {
                        Key = CatalogKey(Node.Cnid, ""),
                        Data = ThreadRecord(4, Node.Parent.Cnid, Node.Name)
                    });
                }
            }

            Result.Sort((A, B) => CompareCatalogKeys(A.Key, B.Key));
            for (int I = 1; I < Result.Count; I++)
                if (CompareCatalogKeys(Result[I - 1].Key, Result[I].Key) == 0)
                    throw new InvalidOperationException(
                        "HFS: duplicate catalog key for " + DecodeKeyName(Result[I].Key));

            return Result;
        }

        private static int CompareCatalogKeys(byte[] A, byte[] B)
        {
            uint ParentA = ReadBe32(A, 2);
            uint ParentB = ReadBe32(B, 2);
            if (ParentA != ParentB)
                return ParentA.CompareTo(ParentB);

            int LengthA = A[6];
            int LengthB = B[6];
            var NameA = Encoding.UTF8.GetString(A, 7, LengthA);
            var NameB = Encoding.UTF8.GetString(B, 7, LengthB);
            return CompareNames(NameA, NameB);
        }

        private static string DecodeKeyName(byte[] Key) =>
            Encoding.UTF8.GetString(Key, 7, Key[6]);

        /// <summary>HFS orders names case-insensitively, then by the raw bytes.</summary>
        private static int CompareNames(string A, string B)
        {
            int Length = Math.Min(A.Length, B.Length);
            for (int I = 0; I < Length; I++)
            {
                char CA = char.ToUpperInvariant(A[I]);
                char CB = char.ToUpperInvariant(B[I]);
                if (CA != CB)
                    return CA.CompareTo(CB);
            }

            int Result = A.Length.CompareTo(B.Length);
            return (Result != 0) ? Result : String.CompareOrdinal(A, B);
        }

        private static byte[] CatalogKey(uint Parent, string Name)
        {
            var NameBytes = Encoding.UTF8.GetBytes(Name);
            if (NameBytes.Length > 31)
                throw new InvalidOperationException("HFS: name is too long: " + Name);

            var Key = new byte[7 + NameBytes.Length];
            Key[0] = (byte)(6 + NameBytes.Length);
            PutBe32(Key, 2, Parent);
            Key[6] = (byte)NameBytes.Length;
            Array.Copy(NameBytes, 0, Key, 7, NameBytes.Length);
            return Key;
        }

        private byte[] DirectoryRecord(Node Node, uint Cnid, uint Valence)
        {
            var Record = new byte[DirectoryRecordSize];
            Record[0] = 1;
            PutBe16(Record, 4, (ushort)Valence);
            PutBe32(Record, 6, Cnid);
            PutBe32(Record, 10, HfsTime(Node.Created, Now));
            PutBe32(Record, 14, HfsTime(Node.Modified, Now));
            PutBe32(Record, 18, 0);
            return Record;
        }

        private byte[] FileRecord(Node Node, bool Actual)
        {
            var Record = new byte[FileRecordSize];
            long Start = Actual ? Node.StartBlock : 0;
            int Blocks = Actual ? Node.BlockCount : 0;
            int Physical = Actual ? Blocks * AllocationBlockSize : 0;

            Record[0] = 2;
            PutBe32(Record, 20, Node.Cnid);
            PutBe16(Record, 24, (ushort)((Blocks > 0) ? Start : 0));
            PutBe32(Record, 26, (uint)Node.Content.Length);
            PutBe32(Record, 30, (uint)Physical);
            PutBe32(Record, 44, HfsTime(Node.Created, Now));
            PutBe32(Record, 48, HfsTime(Node.Modified, Now));
            PutBe32(Record, 52, 0);
            if (Blocks > 0)
            {
                PutBe16(Record, 74, (ushort)Start);
                PutBe16(Record, 76, (ushort)Blocks);
            }
            return Record;
        }

        private static byte[] ThreadRecord(byte Type, uint Parent, string Name)
        {
            var Record = new byte[ThreadRecordSize];
            Record[0] = Type;
            PutBe32(Record, 10, Parent);

            var NameBytes = Encoding.UTF8.GetBytes(Name);
            Record[14] = (byte)NameBytes.Length;
            Array.Copy(NameBytes, 0, Record, 15, NameBytes.Length);
            return Record;
        }

        private TreeBuild BuildTree(List<Record> Records, int MaxKeyLength)
        {
            var Leaves = PackLeaves(Records, MaxKeyLength);
            var Result = new TreeBuild
            {
                LeafCount = Records.Count,
                FirstLeaf = (Leaves.Count > 0) ? 1 : 0,
                LastLeaf = Leaves.Count
            };

            var Levels = new List<List<(List<(byte[] Key, int Child)> Entries, int Number)>>();
            var Current = new List<(byte[] Key, int Child)>();
            for (int I = 0; I < Leaves.Count; I++)
                Current.Add((Leaves[I][0].Key, 1 + I));

            int NextNode = 1 + Leaves.Count;
            while (Current.Count > 1)
            {
                var Groups = PackIndex(Current, MaxKeyLength);
                var ThisLevel = new List<(List<(byte[] Key, int Child)>, int)>();
                var Next = new List<(byte[] Key, int Child)>();
                foreach (var Group in Groups)
                {
                    int Number = NextNode++;
                    ThisLevel.Add((Group, Number));
                    Next.Add((Group[0].Key, Number));
                }

                Levels.Add(ThisLevel);
                Current = Next;
            }

            if (Leaves.Count == 1)
            {
                Result.Depth = 1;
                Result.Root = 1;
            }
            else if (Levels.Count > 0)
            {
                Result.Depth = Levels.Count + 1;
                Result.Root = Levels[Levels.Count - 1][Levels[Levels.Count - 1].Count - 1].Number;
            }
            else
            {
                Result.Depth = 0;
                Result.Root = 0;
            }

            int TotalNodes = NextNode;
            Result.Nodes.Add(BuildHeaderNode(Result, MaxKeyLength, TotalNodes));

            for (int I = 0; I < Leaves.Count; I++)
            {
                uint Flink = (uint)((I + 1 < Leaves.Count) ? 2 + I : 0);
                uint Blink = (uint)((I > 0) ? I : 0);
                Result.Nodes.Add(BuildLeafNode(Leaves[I], Flink, Blink));
            }

            for (int L = 0; L < Levels.Count; L++)
            {
                int Height = L + 2;
                for (int G = 0; G < Levels[L].Count; G++)
                {
                    uint Flink = (uint)((G + 1 < Levels[L].Count)
                        ? Levels[L][G + 1].Number : 0);
                    uint Blink = (uint)((G > 0) ? Levels[L][G - 1].Number : 0);
                    Result.Nodes.Add(BuildIndexNode(Levels[L][G].Entries, MaxKeyLength,
                        Height, Flink, Blink));
                }
            }

            var Bytes = new List<byte>();
            foreach (var Node in Result.Nodes)
                Bytes.AddRange(Node);
            Result.Image = Bytes.ToArray();
            return Result;
        }

        private static List<List<Record>> PackLeaves(List<Record> Records, int MaxKeyLength)
        {
            var Result = new List<List<Record>>();
            var Current = new List<Record>();
            int Used = NodeHeaderSize;

            foreach (var Rec in Records)
            {
                if (Rec.Key[0] > MaxKeyLength)
                    throw new InvalidOperationException("HFS: catalog key is too long");

                int Length = 1 + Rec.Key.Length + Rec.Data.Length;
                if ((Length & 1) != 0)
                    Length++;

                if ((Current.Count > 0) &&
                    (Used + Length + 2 * (Current.Count + 1) > NodeSize))
                {
                    Result.Add(Current);
                    Current = new List<Record>();
                    Used = NodeHeaderSize;
                }

                if (Used + Length + 2 * (Current.Count + 1) > NodeSize)
                    throw new InvalidOperationException("HFS: a catalog record does not fit in a node");

                Used += Length;
                Current.Add(Rec);
            }

            if (Current.Count > 0)
                Result.Add(Current);
            return Result;
        }

        private static List<List<(byte[] Key, int Child)>> PackIndex(
            List<(byte[] Key, int Child)> Entries, int MaxKeyLength)
        {
            var Result = new List<List<(byte[] Key, int Child)>>();
            var Current = new List<(byte[] Key, int Child)>();
            int RecordLength = 1 + MaxKeyLength + 4;
            int Used = NodeHeaderSize;

            foreach (var Entry in Entries)
            {
                if ((Current.Count > 0) &&
                    (Used + RecordLength + 2 * (Current.Count + 1) > NodeSize))
                {
                    Result.Add(Current);
                    Current = new List<(byte[] Key, int Child)>();
                    Used = NodeHeaderSize;
                }

                Used += RecordLength;
                Current.Add(Entry);
            }

            if (Current.Count > 0)
                Result.Add(Current);
            return Result;
        }

        private static byte[] BuildHeaderNode(TreeBuild Tree, int MaxKeyLength, int TotalNodes)
        {
            int MapStart = NodeHeaderSize + 106 + 128;
            int MapBytes = NodeSize - MapStart - 6;
            if (TotalNodes > MapBytes * 8)
                throw new InvalidOperationException("HFS: B-tree needs more nodes than one map record");

            var Node = new byte[NodeSize];
            Node[8] = 1;
            PutBe16(Node, 10, 3);

            int Header = NodeHeaderSize;
            PutBe16(Node, Header + 0, (ushort)Tree.Depth);
            PutBe32(Node, Header + 2, (uint)Tree.Root);
            PutBe32(Node, Header + 6, (uint)Tree.LeafCount);
            PutBe32(Node, Header + 10, (uint)Tree.FirstLeaf);
            PutBe32(Node, Header + 14, (uint)Tree.LastLeaf);
            PutBe16(Node, Header + 18, (ushort)NodeSize);
            PutBe16(Node, Header + 20, (ushort)MaxKeyLength);
            PutBe32(Node, Header + 22, (uint)TotalNodes);
            PutBe32(Node, Header + 26, 0);

            for (int I = 0; I < TotalNodes; I++)
                Node[MapStart + (I >> 3)] |= (byte)(0x80 >> (I & 7));

            PutBe16(Node, NodeSize - 2, (ushort)NodeHeaderSize);
            PutBe16(Node, NodeSize - 4, (ushort)(NodeHeaderSize + 106));
            PutBe16(Node, NodeSize - 6, (ushort)MapStart);
            return Node;
        }

        private static byte[] BuildLeafNode(List<Record> Records, uint Flink, uint Blink)
        {
            var Node = new byte[NodeSize];
            PutBe32(Node, 0, Flink);
            PutBe32(Node, 4, Blink);
            Node[8] = 0xFF;
            Node[9] = 1;
            PutBe16(Node, 10, (ushort)Records.Count);

            int Offset = NodeHeaderSize;
            for (int I = 0; I < Records.Count; I++)
            {
                var Rec = Records[I];
                Node[Offset] = (byte)Rec.Key[0];
                Array.Copy(Rec.Key, 1, Node, Offset + 1, Rec.Key.Length - 1);
                Array.Copy(Rec.Data, 0, Node, Offset + Rec.Key.Length, Rec.Data.Length);
                PutBe16(Node, NodeSize - 2 * (I + 1), (ushort)Offset);

                int Length = 1 + Rec.Key.Length + Rec.Data.Length;
                if ((Length & 1) != 0)
                    Length++;
                Offset += Length;
            }

            return Node;
        }

        private static byte[] BuildIndexNode(List<(byte[] Key, int Child)> Entries,
            int MaxKeyLength, int Height, uint Flink, uint Blink)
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
                Node[Offset] = (byte)MaxKeyLength;
                Array.Copy(Entry.Key, 1, Node, Offset + 1, Entry.Key.Length - 1);
                PutBe32(Node, Offset + 1 + MaxKeyLength, (uint)Entry.Child);
                PutBe16(Node, NodeSize - 2 * (I + 1), (ushort)Offset);
                Offset += 1 + MaxKeyLength + 4;
            }

            return Node;
        }

        private void BuildBitmap()
        {
            int Bytes = (AllocationBlocks + 7) / 8;
            VolumeBitmap = new byte[Math.Max(Bytes, BitmapSectors * SectorSize)];
            for (int I = 0; I < NextBlock; I++)
                VolumeBitmap[I >> 3] |= (byte)(0x80 >> (I & 7));
        }

        private void WriteBlob(byte[] Image, int StartBlock, byte[] Blob)
        {
            int Offset = AllocationStartSector * SectorSize + StartBlock * AllocationBlockSize;
            Array.Copy(Blob, 0, Image, Offset, Blob.Length);
        }

        private void WriteData(byte[] Image, Node Node)
        {
            if ((Node.Kind == Kind.File) && (Node.Content.Length > 0))
            {
                int Offset = AllocationStartSector * SectorSize +
                    (int)Node.StartBlock * AllocationBlockSize;
                Array.Copy(Node.Content, 0, Image, Offset, Node.Content.Length);
            }

            foreach (var Child in Node.Children)
                WriteData(Image, Child);
        }

        private void WriteBitmap(byte[] Image)
        {
            Array.Copy(VolumeBitmap, 0, Image, 3 * SectorSize, BitmapSectors * SectorSize);
        }

        private void WriteMdb(byte[] Image, int Offset)
        {
            PutBe16(Image, Offset + 0, 0x4244);
            PutBe32(Image, Offset + 2, Now);
            PutBe32(Image, Offset + 6, Now);
            PutBe16(Image, Offset + 10, 0x0100);
            PutBe16(Image, Offset + 12, (ushort)CountChildren(Root, Kind.File));
            PutBe16(Image, Offset + 14, 3);
            PutBe16(Image, Offset + 16, (ushort)NextBlock);
            PutBe16(Image, Offset + 18, (ushort)AllocationBlocks);
            PutBe32(Image, Offset + 20, (uint)AllocationBlockSize);
            PutBe32(Image, Offset + 24, 2048);
            PutBe16(Image, Offset + 28, (ushort)AllocationStartSector);
            PutBe32(Image, Offset + 30, NextCnid);
            PutBe16(Image, Offset + 34, (ushort)(AllocationBlocks - NextBlock));
            WriteVolumeName(Image, Offset + 36);
            PutBe32(Image, Offset + 64, 0);
            PutBe16(Image, Offset + 68, 0);
            PutBe32(Image, Offset + 70, 0);
            PutBe32(Image, Offset + 74, (uint)(ExtentsNodeCount * NodeSize));
            PutBe32(Image, Offset + 78, (uint)(CatalogNodeCount * NodeSize));
            PutBe16(Image, Offset + 82, (ushort)CountChildren(Root, Kind.Dir));
            PutBe32(Image, Offset + 84, (uint)CountItems(Kind.File));
            PutBe32(Image, Offset + 88, (uint)CountItems(Kind.Dir));
            PutBe16(Image, Offset + 124, 0);
            PutBe32(Image, Offset + 126, 0);
            PutBe32(Image, Offset + 130, (uint)(ExtentsNodeCount * NodeSize));
            PutExtent(Image, Offset + 134, ExtentsStartBlock, ExtentsBlocks);
            PutBe32(Image, Offset + 146, (uint)(CatalogNodeCount * NodeSize));
            PutExtent(Image, Offset + 150, CatalogStartBlock, CatalogBlocks);
        }

        private void WriteVolumeName(byte[] Image, int Offset)
        {
            var Bytes = Encoding.UTF8.GetBytes(VolumeName);
            int Length = Math.Min(Bytes.Length, 27);
            Image[Offset] = (byte)Length;
            Array.Copy(Bytes, 0, Image, Offset + 1, Length);
        }

        private static void PutExtent(byte[] Image, int Offset, long Start, int Count)
        {
            PutBe16(Image, Offset, (ushort)Start);
            PutBe16(Image, Offset + 2, (ushort)Count);
        }

        private static int CountChildren(Node Dir, Kind Kind)
        {
            int Count = 0;
            foreach (var Child in Dir.Children)
                if (Child.Kind == Kind)
                    Count++;
            return Count;
        }

        private int CountItems(Kind Kind)
        {
            int Count = 0;
            foreach (var Node in Nodes)
                if ((Node != Root) && (Node.Kind == Kind))
                    Count++;
            return Count;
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

        private static void PutBe16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)(Value >> 8);
            Data[Offset + 1] = (byte)Value;
        }

        private static void PutBe32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }

        private static ushort ReadBe16(byte[] Data, int Offset) =>
            (ushort)((Data[Offset] << 8) | Data[Offset + 1]);

        private static uint ReadBe32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];
    }
}
