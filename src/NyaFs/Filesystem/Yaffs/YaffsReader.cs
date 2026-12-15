using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.Filesystem.Yaffs
{
    /// <summary>
    /// YAFFS version 1 reader for raw NAND dumps. Tags live in the 16-byte spare
    /// area (first 8 data bytes spread over the spare), object headers use the
    /// classic 512-byte layout and there are no block sequence numbers.
    /// </summary>
    public sealed class YaffsReader : IFilesystemReader
    {
        private sealed class Header
        {
            public uint ObjectId;
            public uint ParentId;
            public int ObjectType;
            public uint Serial;
            public int Index;
            public string Name = "";
            public string Alias = "";
            public uint Mode;
            public uint User;
            public uint Group;
            public uint Size;
            public uint Atime;
            public uint Mtime;
            public uint Ctime;
            public uint Rdev;
            public uint EquivId;
            public FilesystemItemType ItemType;
            public bool Deleted;
        }

        private sealed class DataChunk
        {
            public uint ObjectId;
            public uint ChunkId;
            public uint Serial;
            public int Offset;
            public int Length;
            public int Index;
        }

        private sealed class Node
        {
            public Header Header;
            public string Path;
            public readonly List<Node> Children = new List<Node>();
        }

        private static readonly int[][] Candidates =
        {
            new[] { 512, 16 },
            new[] { 2048, 64 },
            new[] { 4096, 128 },
            new[] { 8192, 256 },
            new[] { 16384, 512 }
        };

        private readonly byte[] Data;
        private readonly int PageSize;
        private readonly int OobSize;
        private readonly bool BigEndian;
        private readonly int ChunkSize;
        private readonly Dictionary<uint, Header> Headers = new Dictionary<uint, Header>();
        private readonly Dictionary<uint, Dictionary<uint, DataChunk>> Chunks = new Dictionary<uint, Dictionary<uint, DataChunk>>();
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly Dictionary<uint, Node> NodesById = new Dictionary<uint, Node>();
        private readonly Node Root;

        public long VolumeBytes => Data.Length;

        public YaffsReader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!DetectFormat(this.Data, out PageSize, out OobSize, out BigEndian))
                throw new InvalidOperationException("Not a YAFFS (v1) image");

            ChunkSize = PageSize + OobSize;
            Parse();
            Root = new Node { Header = null, Path = "" };
            Nodes[""] = Root;
            NodesById[1] = Root;
            BuildTree();
        }

        public byte[] Read(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Header == null) || (Node.Header.ItemType == FilesystemItemType.Directory))
                return null;

            return ReadNode(Node.Header);
        }

        public string ReadLink(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Header == null) || (Node.Header.ItemType != FilesystemItemType.SymLink))
                return null;

            return Node.Header.Alias;
        }

        public DeviceInfo ReadDevice(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Header == null) ||
                ((Node.Header.ItemType != FilesystemItemType.Block) && (Node.Header.ItemType != FilesystemItemType.Character)))
                return null;

            uint Major = (Node.Header.Rdev >> 8) & 0xFF;
            uint Minor = Node.Header.Rdev & 0xFF;
            return new DeviceInfo(Major, Minor);
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Header != null && Node.Header.ItemType != FilesystemItemType.Directory))
                return Array.Empty<FilesystemEntry>();

            var Result = new List<FilesystemEntry>();
            var Parent = Normalize(Path);
            foreach (var Child in Node.Children)
            {
                var H = Child.Header;
                var Entry = new FilesystemEntry(
                    H.ItemType,
                    Combine(Parent, H.Name),
                    H.User,
                    H.Group,
                    H.Mode & 0xFFF,
                    (H.ItemType == FilesystemItemType.Directory) ? 0u : H.Size);
                Result.Add(Entry);
            }
            return Result.ToArray();
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            var H = GetHeader(1);
            User = H?.User ?? 0;
            Group = H?.Group ?? 0;
            Mode = (H?.Mode ?? 0x1ED) & 0xFFF;
            return H != null;
        }

        public static bool IsYaffs(byte[] Data) => DetectFormat(Data, out _, out _, out _);

        private void Parse()
        {
            for (int Offset = 0, Index = 0; Offset + ChunkSize <= Data.Length; Offset += ChunkSize, Index++)
            {
                int Oob = Offset + PageSize;
                if (IsAll(Data, Oob, 16, 0xFF))
                    continue;

                var PageStatus = Data[Oob + 4];
                if (PopCount(PageStatus) < 7)
                    continue;

                ReadTags(Data, Oob, PageSize, BigEndian, out uint ObjectId, out uint ChunkId, out uint Serial, out uint NBytes);
                if ((ObjectId == 0) || (ObjectId > 0x3FFFF) || (ChunkId > 0xFFFFF) ||
                    ((ChunkId != 0) && (NBytes > PageSize)))
                    continue;

                if (ChunkId == 0)
                {
                    var H = ParseHeader(Offset, ObjectId, Serial, Index);
                    if (H == null)
                        continue;

                    if (!Headers.TryGetValue(ObjectId, out Header Existing) ||
                        (((Existing.Serial + 1) & 3) == Serial))
                        Headers[ObjectId] = H;
                }
                else
                {
                    if (ChunkId == 0xFFFFF)
                        continue;

                    if (!Chunks.TryGetValue(ObjectId, out Dictionary<uint, DataChunk> Map))
                        Chunks[ObjectId] = Map = new Dictionary<uint, DataChunk>();

                    var C = new DataChunk
                    {
                        ObjectId = ObjectId,
                        ChunkId = ChunkId,
                        Serial = Serial,
                        Offset = Offset,
                        Length = (int)Math.Min(NBytes, (uint)PageSize),
                        Index = Index
                    };

                    if (!Map.TryGetValue(ChunkId, out DataChunk Old) ||
                        (((Old.Serial + 1) & 3) == Serial))
                        Map[ChunkId] = C;
                }
            }
        }

        private Header ParseHeader(int Offset, uint ObjectId, uint Serial, int Index)
        {
            uint Type = ReadU32(Offset);
            if ((Type < 1) || (Type > 5))
                return null;

            string Name = ReadString(Offset + 10, 256);
            if ((Name.Length == 0) && (ObjectId != 1))
                return null;

            uint Mode = ReadU32(Offset + 268);
            uint Size = ReadU32(Offset + 292);

            var H = new Header
            {
                ObjectId = ObjectId,
                ParentId = ReadU32(Offset + 4),
                ObjectType = (int)Type,
                Serial = Serial,
                Index = Index,
                Name = Name,
                Alias = ReadString(Offset + 300, 160),
                Mode = Mode,
                User = ReadU32(Offset + 272),
                Group = ReadU32(Offset + 276),
                Atime = ReadU32(Offset + 280),
                Mtime = ReadU32(Offset + 284),
                Ctime = ReadU32(Offset + 288),
                Size = (Size == 0xFFFFFFFF) ? 0 : Size,
                EquivId = ReadU32(Offset + 296),
                Rdev = ReadU32(Offset + 460)
            };

            H.ItemType = TypeOf(Mode, (int)Type);
            H.Deleted = (H.ParentId == 3) || (H.ParentId == 4);
            return H;
        }

        private void BuildTree()
        {
            var Ordered = new List<Header>(Headers.Values);
            Ordered.Sort((A, B) => A.ObjectId.CompareTo(B.ObjectId));

            foreach (var H in Ordered)
            {
                if (H.Deleted || (H.Name.Length == 0) || (H.ObjectId == 1))
                    continue;

                if ((H.ItemType == FilesystemItemType.HardLink) || (H.ParentId == 0) || (H.ParentId > 0x3FFFF))
                    continue;

                if (H.ParentId == 1)
                {
                    AddNode(Root, H);
                    continue;
                }

                if (!Headers.TryGetValue(H.ParentId, out Header Parent) ||
                    (Parent.ItemType != FilesystemItemType.Directory) || Parent.Deleted)
                    continue;

                if (!NodesById.TryGetValue(H.ParentId, out Node ParentNode))
                    continue;

                AddNode(ParentNode, H);
            }
        }

        private void AddNode(Node Parent, Header H)
        {
            string Path = Combine(Parent.Path, H.Name);
            if (Nodes.ContainsKey(Path))
                return;

            var Node = new Node { Header = H, Path = Path };
            Parent.Children.Add(Node);
            Nodes[Path] = Node;
            NodesById[H.ObjectId] = Node;
        }

        private Node Find(string Path)
        {
            var Normalized = Normalize(Path);
            return Nodes.TryGetValue(Normalized, out Node Result) ? Result : null;
        }

        private Header GetHeader(uint ObjectId) => Headers.TryGetValue(ObjectId, out Header Result) ? Result : null;

        private byte[] ReadNode(Header H)
        {
            uint Stored = 0;
            if (Chunks.TryGetValue(H.ObjectId, out Dictionary<uint, DataChunk> Map))
            {
                foreach (var C in Map.Values)
                {
                    uint End = (C.ChunkId - 1) * (uint)PageSize + (uint)C.Length;
                    if (End > Stored)
                        Stored = End;
                }
            }

            uint Size = (H.Size != 0) ? H.Size : Stored;
            if (Size == 0)
                return Array.Empty<byte>();

            var Result = new byte[(int)Math.Min(Size, (uint)Int32.MaxValue)];
            if (Map == null)
                return Result;

            foreach (var C in Map.Values)
            {
                int Dst = (int)((C.ChunkId - 1) * (uint)PageSize);
                if ((Dst < 0) || (Dst >= Result.Length))
                    continue;

                int Len = Math.Min(C.Length, Result.Length - Dst);
                Array.Copy(Data, C.Offset, Result, Dst, Len);
            }

            return Result;
        }

        private static bool DetectFormat(byte[] Data, out int PageSize, out int OobSize, out bool BigEndian)
        {
            PageSize = 0;
            OobSize = 0;
            BigEndian = false;
            int BestScore = 0;
            int BestPlausible = 0;
            int BestHeaders = 0;

            if (Data == null)
                return false;

            foreach (var Candidate in Candidates)
            {
                int Page = Candidate[0];
                int Oob = Candidate[1];
                int Total = Page + Oob;
                if ((Data.Length < Total * 4) || ((Data.Length % Total) != 0))
                    continue;

                foreach (var Endian in new[] { false, true })
                {
                    int Score = 0;
                    int Plausible = 0;
                    int Headers = 0;
                    int Count = Math.Min(Data.Length / Total, 64);

                    for (int Index = 0; Index < Count; Index++)
                    {
                        int Offset = Index * Total;
                        int OobOffset = Offset + Page;
                        if (IsAll(Data, OobOffset, 16, 0xFF))
                            continue;

                        ReadTags(Data, OobOffset, Page, Endian, out uint ObjectId, out uint ChunkId, out _, out uint NBytes);
                        if ((ObjectId == 0) || (ObjectId > 0x3FFFF) || (ChunkId > 0xFFFFF) ||
                            ((ChunkId != 0) && (NBytes > Page)))
                            continue;

                        Plausible++;
                        Score += 2;

                        if (ChunkId == 0)
                        {
                            uint Type = ReadU32(Data, Offset, Endian);
                            uint Mode = ReadU32(Data, Offset + 268, Endian);
                            int NameLength = 0;
                            while ((NameLength < 256) && (Data[Offset + 10 + NameLength] != 0))
                                NameLength++;

                            if ((Type >= 1) && (Type <= 5) && ((Mode & 0xF000) != 0) &&
                                ((NameLength > 0) || (ObjectId == 1)))
                            {
                                Headers++;
                                Score += 2;
                            }
                        }
                    }

                    if ((Plausible > BestPlausible) ||
                        ((Plausible == BestPlausible) && (Score > BestScore)))
                    {
                        BestScore = Score;
                        BestPlausible = Plausible;
                        BestHeaders = Headers;
                        PageSize = Page;
                        OobSize = Oob;
                        BigEndian = Endian;
                    }
                }
            }

            return (BestPlausible >= 4) && (BestHeaders >= 1);
        }

        private static void ReadTags(byte[] Data, int Oob, int PageSize, bool BigEndian,
            out uint ObjectId, out uint ChunkId, out uint Serial, out uint NBytes)
        {
            var Tags = new byte[8];
            Tags[0] = Data[Oob];
            Tags[1] = Data[Oob + 1];
            Tags[2] = Data[Oob + 2];
            Tags[3] = Data[Oob + 3];
            Tags[4] = Data[Oob + 6];
            Tags[5] = Data[Oob + 7];
            Tags[6] = Data[Oob + 11];
            Tags[7] = Data[Oob + 12];

            uint W0 = ReadU32(Tags, 0, BigEndian);
            uint W1 = ReadU32(Tags, 4, BigEndian);

            ChunkId = W0 & 0xFFFFF;
            Serial = (W0 >> 20) & 0x3;
            uint NBytesLsb = (W0 >> 22) & 0x3FF;
            ObjectId = W1 & 0x3FFFF;
            uint NBytesMsb = (W1 >> 30) & 0x3;

            NBytes = NBytesLsb;
            if (PageSize >= 1024)
                NBytes |= NBytesMsb << 10;
        }

        private static FilesystemItemType TypeOf(uint Mode, int ObjectType)
        {
            switch (Mode & 0xF000)
            {
                case 0x4000: return FilesystemItemType.Directory;
                case 0x8000: return FilesystemItemType.File;
                case 0xA000: return FilesystemItemType.SymLink;
                case 0x2000: return FilesystemItemType.Character;
                case 0x6000: return FilesystemItemType.Block;
                case 0x1000: return FilesystemItemType.Fifo;
                case 0xC000: return FilesystemItemType.Socket;
            }

            switch (ObjectType)
            {
                case 1: return FilesystemItemType.File;
                case 2: return FilesystemItemType.SymLink;
                case 3: return FilesystemItemType.Directory;
                case 4: return FilesystemItemType.HardLink;
                case 5: return FilesystemItemType.Character;
                default: return FilesystemItemType.Unknown;
            }
        }

        private string ReadString(int Offset, int MaxLength)
        {
            int End = Offset;
            int Limit = Offset + MaxLength;
            while ((End < Limit) && (End < Data.Length) && (Data[End] != 0))
                End++;

            return Encoding.UTF8.GetString(Data, Offset, End - Offset);
        }

        private static bool IsAll(byte[] Data, int Offset, int Length, byte Value)
        {
            if (Offset < 0 || (Offset + Length) > Data.Length)
                return false;

            for (int i = 0; i < Length; i++)
                if (Data[Offset + i] != Value)
                    return false;
            return true;
        }

        private static int PopCount(byte Value)
        {
            int Count = 0;
            for (int i = 0; i < 8; i++)
                Count += (Value >> i) & 1;
            return Count;
        }

        private uint ReadU32(int Offset) => ReadU32(Data, Offset, BigEndian);

        private static uint ReadU32(byte[] Data, int Offset, bool BigEndian)
        {
            if (BigEndian)
                return (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);
            return (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
        }

        private static string Normalize(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == ".") || (Path == "/"))
                return "";
            return Path.Replace('\\', '/').Trim('/');
        }

        private static string Combine(string Parent, string Name) =>
            String.IsNullOrEmpty(Parent) ? Name : Parent + "/" + Name;
    }
}
