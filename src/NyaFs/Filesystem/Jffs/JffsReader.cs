using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.Filesystem.Jffs
{
    /// <summary>
    /// JFFS version 1 (Axis "Journalling Flash File System") reader for raw MTD
    /// images. Nodes are 60-byte raw inodes followed by the name and uncompressed
    /// data, in the endianness of the host that formatted the flash.
    /// </summary>
    public sealed class JffsReader : IFilesystemReader
    {
        private const uint MAGIC = 0x34383931; // "1984"
        private const int HeaderSize = 60;
        private const int MaxNameLength = 254;

        private sealed class RawNode
        {
            public uint Ino;
            public uint Pino;
            public uint Version;
            public uint Mode;
            public ushort Uid;
            public ushort Gid;
            public uint Atime;
            public uint Mtime;
            public uint Ctime;
            public uint Offset;
            public uint Dsize;
            public uint Rsize;
            public byte Nsize;
            public byte Nlink;
            public byte Flags;
            public byte Accurate;
            public uint Dchksum;
            public ushort Nchksum;
            public ushort Chksum;
            public string Name;
            public int DataOffset;
            public int Index;
        }

        private sealed class Inode
        {
            public uint Ino;
            public uint Pino;
            public uint Mode;
            public uint Uid;
            public uint Gid;
            public uint Atime;
            public uint Mtime;
            public uint Ctime;
            public byte Nlink;
            public string Name;
            public bool Deleted;
            public FilesystemItemType Type;
            public byte[] Content;
        }

        private sealed class Node
        {
            public string Path;
            public string Name;
            public Inode Inode;
            public FilesystemItemType Type;
            public readonly List<Node> Children = new List<Node>();
        }

        private readonly byte[] Data;
        private readonly bool BigEndian;
        private readonly Dictionary<uint, List<RawNode>> NodesByIno = new Dictionary<uint, List<RawNode>>();
        private readonly Dictionary<uint, Inode> Inodes = new Dictionary<uint, Inode>();
        private readonly Dictionary<string, Node> Nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
        private readonly Dictionary<uint, Node> NodesById = new Dictionary<uint, Node>();
        private readonly Node Root;

        public long VolumeBytes => Data.Length;

        public JffsReader(byte[] Data)
        {
            this.Data = Data ?? throw new ArgumentNullException(nameof(Data));
            if (!Detect(this.Data, out BigEndian))
                throw new InvalidOperationException("Not a JFFS (v1) image");

            Parse();
            BuildInodes();

            Root = new Node
            {
                Path = "",
                Name = "",
                Type = FilesystemItemType.Directory,
                Inode = GetInode(1)
            };
            Nodes[""] = Root;
            NodesById[1] = Root;
            BuildTree();
        }

        public byte[] Read(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type == FilesystemItemType.Directory))
                return null;

            return Node.Inode?.Content ?? Array.Empty<byte>();
        }

        public string ReadLink(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.SymLink))
                return null;

            return Encoding.UTF8.GetString(Node.Inode?.Content ?? Array.Empty<byte>());
        }

        public DeviceInfo ReadDevice(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || ((Node.Type != FilesystemItemType.Block) && (Node.Type != FilesystemItemType.Character)))
                return null;

            return null;
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Node = Find(Path);
            if ((Node == null) || (Node.Type != FilesystemItemType.Directory))
                return Array.Empty<FilesystemEntry>();

            var Result = new List<FilesystemEntry>();
            var Parent = Normalize(Path);
            foreach (var Child in Node.Children)
            {
                var H = Child.Inode;
                var Entry = new FilesystemEntry(
                    Child.Type,
                    Combine(Parent, Child.Name),
                    H?.Uid ?? 0,
                    H?.Gid ?? 0,
                    (H?.Mode ?? 0) & 0xFFF,
                    (Child.Type == FilesystemItemType.Directory) ? 0u : (uint)(H?.Content?.Length ?? 0));
                Result.Add(Entry);
            }
            return Result.ToArray();
        }

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            var H = GetInode(1);
            User = H?.Uid ?? 0;
            Group = H?.Gid ?? 0;
            Mode = (H?.Mode ?? 0x1ED) & 0xFFF;
            return H != null;
        }

        public static bool IsJffs(byte[] Data) => Detect(Data, out _);

        /// <summary>Check whether a valid JFFS (v1) raw inode starts at Offset.</summary>
        public static bool IsJffsAt(byte[] Data, int Offset) =>
            TryParseNode(Data, Offset, false, out _, out _) ||
            TryParseNode(Data, Offset, true, out _, out _);

        private void Parse()
        {
            var Index = 0;
            for (int Offset = 0; Offset + HeaderSize <= Data.Length;)
            {
                if ((ReadU32(Offset) != MAGIC) ||
                    !TryParseNode(Data, Offset, BigEndian, out RawNode N, out int Next))
                {
                    Offset += 4;
                    continue;
                }

                N.Index = Index++;
                if (N.Accurate != 0)
                {
                    if (!NodesByIno.TryGetValue(N.Ino, out List<RawNode> List))
                        NodesByIno[N.Ino] = List = new List<RawNode>();
                    List.Add(N);
                }

                Offset = Next;
            }
        }

        private void BuildInodes()
        {
            foreach (var Pair in NodesByIno)
            {
                var List = Pair.Value;
                List.Sort(CompareNodes);

                var Last = List[List.Count - 1];
                var Ino = new Inode
                {
                    Ino = Pair.Key,
                    Pino = Last.Pino,
                    Mode = Last.Mode,
                    Uid = Last.Uid,
                    Gid = Last.Gid,
                    Atime = Last.Atime,
                    Mtime = Last.Mtime,
                    Ctime = Last.Ctime,
                    Nlink = Last.Nlink,
                    Name = LatestName(List),
                    Deleted = List.Exists(N => IsDeleted(N)),
                    Content = BuildContent(List)
                };
                Ino.Type = TypeOf(Ino);

                Inodes[Pair.Key] = Ino;
            }
        }

        private byte[] BuildContent(List<RawNode> List)
        {
            var Result = new List<byte>();

            foreach (var N in List)
            {
                if (N.Accurate == 0)
                    continue;

                long Offset = N.Offset;
                if ((Offset > Int32.MaxValue) || (N.Dsize > Int32.MaxValue) || (N.Rsize > Int32.MaxValue))
                    continue;

                if (Offset > Result.Count)
                    Result.AddRange(new byte[Offset - Result.Count]);

                int Remove = (int)N.Rsize;
                if (Remove > 0)
                {
                    int Start = (int)Math.Min(Offset, Result.Count);
                    int Count = Math.Min(Remove, Result.Count - Start);
                    if (Count > 0)
                        Result.RemoveRange(Start, Count);
                }

                if (Offset > Result.Count)
                    Result.AddRange(new byte[Offset - Result.Count]);

                if (N.Dsize > 0)
                {
                    var Chunk = new byte[(int)N.Dsize];
                    Array.Copy(Data, N.DataOffset, Chunk, 0, Chunk.Length);
                    Result.InsertRange((int)Offset, Chunk);
                }
            }

            return Result.ToArray();
        }

        private void BuildTree()
        {
            var Visiting = new HashSet<uint>();
            foreach (var Ino in Inodes.Keys)
                Attach(Ino, Visiting);
        }

        private Node Attach(uint Ino, HashSet<uint> Visiting)
        {
            if (NodesById.TryGetValue(Ino, out Node Existing))
                return Existing;

            if (!Inodes.TryGetValue(Ino, out Inode H) || (Ino == 1) || !Visiting.Add(Ino))
                return null;

            try
            {
                if (H.Deleted || (H.Name.Length == 0))
                    return null;

                Node Parent;
                if ((H.Pino == 1) || (H.Pino == 0))
                    Parent = Root;
                else
                    Parent = Attach(H.Pino, Visiting);

                if ((Parent == null) || (Parent.Type != FilesystemItemType.Directory))
                    return null;

                string Path = Combine(Parent.Path, H.Name);
                if (Nodes.ContainsKey(Path))
                    return null;

                var Node = new Node
                {
                    Path = Path,
                    Name = H.Name,
                    Inode = H,
                    Type = H.Type
                };

                Parent.Children.Add(Node);
                Nodes[Path] = Node;
                NodesById[Ino] = Node;
                return Node;
            }
            finally
            {
                Visiting.Remove(Ino);
            }
        }

        private Node Find(string Path)
        {
            var Normalized = Normalize(Path);
            return Nodes.TryGetValue(Normalized, out Node Result) ? Result : null;
        }

        private Inode GetInode(uint Ino) => Inodes.TryGetValue(Ino, out Inode Result) ? Result : null;

        private string LatestName(List<RawNode> List)
        {
            string Result = "";
            foreach (var N in List)
                if (N.Nsize > 0)
                    Result = N.Name;
            return Result;
        }

        private static int CompareNodes(RawNode A, RawNode B)
        {
            var AV = VersionKey(A.Version);
            var BV = VersionKey(B.Version);
            if (AV != BV)
                return AV.CompareTo(BV);
            return A.Index.CompareTo(B.Index);
        }

        private static uint VersionKey(uint Version) => (Version == 0) ? UInt32.MaxValue : Version;

        private bool IsDeleted(RawNode N) =>
            BigEndian ? (N.Flags & 0x01) != 0 : (N.Flags & 0x80) != 0;

        private static FilesystemItemType TypeOf(Inode H)
        {
            switch (H.Mode & 0xF000)
            {
                case 0x4000: return FilesystemItemType.Directory;
                case 0x8000: return FilesystemItemType.File;
                case 0xA000: return FilesystemItemType.SymLink;
                case 0x2000: return FilesystemItemType.Character;
                case 0x6000: return FilesystemItemType.Block;
                case 0x1000: return FilesystemItemType.Fifo;
                case 0xC000: return FilesystemItemType.Socket;
                default: return (H.Ino == 1) ? FilesystemItemType.Directory : FilesystemItemType.File;
            }
        }

        private static bool Detect(byte[] Data, out bool BigEndian)
        {
            BigEndian = false;
            if ((Data == null) || (Data.Length < HeaderSize))
                return false;

            var Limit = Math.Min(Data.Length, 0x100000);
            foreach (var Endian in new[] { false, true })
            {
                for (int Offset = 0; Offset + HeaderSize <= Limit; Offset += 4)
                {
                    if ((ReadU32(Data, Offset, Endian) == MAGIC) &&
                        TryParseNode(Data, Offset, Endian, out _, out _))
                    {
                        BigEndian = Endian;
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool TryParseNode(byte[] Data, int Offset, bool BigEndian, out RawNode Node, out int Next)
        {
            Node = null;
            Next = Offset + 4;

            if ((Offset < 0) || (Offset + HeaderSize > Data.Length))
                return false;
            if (ReadU32(Data, Offset, BigEndian) != MAGIC)
                return false;

            uint Ino = ReadU32(Data, Offset + 4, BigEndian);
            uint Pino = ReadU32(Data, Offset + 8, BigEndian);
            uint Version = ReadU32(Data, Offset + 12, BigEndian);
            uint Mode = ReadU32(Data, Offset + 16, BigEndian);
            ushort Uid = ReadU16(Data, Offset + 20, BigEndian);
            ushort Gid = ReadU16(Data, Offset + 22, BigEndian);
            uint Atime = ReadU32(Data, Offset + 24, BigEndian);
            uint Mtime = ReadU32(Data, Offset + 28, BigEndian);
            uint Ctime = ReadU32(Data, Offset + 32, BigEndian);
            uint DataOffset = ReadU32(Data, Offset + 36, BigEndian);
            uint Dsize = ReadU32(Data, Offset + 40, BigEndian);
            uint Rsize = ReadU32(Data, Offset + 44, BigEndian);
            byte Nsize = Data[Offset + 48];
            byte Nlink = Data[Offset + 49];
            byte Flags = Data[Offset + 50];
            byte Accurate = Data[Offset + 51];
            uint Dchksum = ReadU32(Data, Offset + 52, BigEndian);
            ushort Nchksum = ReadU16(Data, Offset + 56, BigEndian);
            ushort Chksum = ReadU16(Data, Offset + 58, BigEndian);

            if ((Nsize > MaxNameLength) || (Dsize > Int32.MaxValue))
                return false;

            var NameOffset = Offset + HeaderSize;
            var DataStart = NameOffset + Align(Nsize, 4);
            long DataEnd = (long)DataStart + Dsize;
            if (DataEnd > Data.Length)
                return false;

            if ((SumHeader(Data, Offset) & 0xFFFF) != Chksum)
                return false;

            if ((Sum(Data, NameOffset, Nsize) & 0xFFFF) != Nchksum)
                return false;

            if (Sum(Data, DataStart, (int)Dsize) != Dchksum)
                return false;

            Node = new RawNode
            {
                Ino = Ino,
                Pino = Pino,
                Version = Version,
                Mode = Mode,
                Uid = Uid,
                Gid = Gid,
                Atime = Atime,
                Mtime = Mtime,
                Ctime = Ctime,
                Offset = DataOffset,
                Dsize = Dsize,
                Rsize = Rsize,
                Nsize = Nsize,
                Nlink = Nlink,
                Flags = Flags,
                Accurate = Accurate,
                Dchksum = Dchksum,
                Nchksum = Nchksum,
                Chksum = Chksum,
                Name = Encoding.UTF8.GetString(Data, NameOffset, Nsize),
                DataOffset = DataStart
            };

            long End = (long)DataStart + Align((int)Dsize, 4);
            Next = (End >= Data.Length) ? Data.Length : (int)Math.Max(Offset + 4, End);
            return true;
        }

        private static uint SumHeader(byte[] Data, int Offset)
        {
            uint Sum = 0;
            for (int i = 0; i < HeaderSize; i++)
            {
                byte Value = ((i == 51) || (i == 58) || (i == 59)) ? (byte)0 : Data[Offset + i];
                Sum += Value;
            }
            return Sum;
        }

        private static uint Sum(byte[] Data, int Offset, int Length)
        {
            uint Sum = 0;
            for (int i = 0; i < Length; i++)
                Sum += Data[Offset + i];
            return Sum;
        }

        private uint ReadU16(int Offset) => ReadU16(Data, Offset, BigEndian);

        private uint ReadU32(int Offset) => ReadU32(Data, Offset, BigEndian);

        private static ushort ReadU16(byte[] Data, int Offset, bool BigEndian)
        {
            if (BigEndian)
                return (ushort)((Data[Offset] << 8) | Data[Offset + 1]);
            return (ushort)(Data[Offset] | (Data[Offset + 1] << 8));
        }

        private static uint ReadU32(byte[] Data, int Offset, bool BigEndian)
        {
            if (BigEndian)
                return (uint)((Data[Offset] << 24) | (Data[Offset + 1] << 16) | (Data[Offset + 2] << 8) | Data[Offset + 3]);
            return (uint)(Data[Offset] | (Data[Offset + 1] << 8) | (Data[Offset + 2] << 16) | (Data[Offset + 3] << 24));
        }

        private static int Align(int Value, int Alignment) => (Value + Alignment - 1) / Alignment * Alignment;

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
