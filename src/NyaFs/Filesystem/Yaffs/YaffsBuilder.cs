using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NyaFs.Filesystem.Yaffs
{
    /// <summary>
    /// Basic YAFFS version 1 writer. Emits classic 512-byte chunks with tags in
    /// the 16-byte spare area (YAFFS1 layout, serial 0) and no garbage collection.
    /// </summary>
    public sealed class YaffsBuilder : IFilesystemBuilder, IFilesystemStreamBuilder
    {
        private sealed class Node
        {
            public string Path;
            public string Name;
            public FilesystemItemType Type;
            public uint User;
            public uint Group;
            public uint Mode;
            public byte[] Content;
            public string Target;
            public uint Major;
            public uint Minor;
            public uint ParentId;
            public uint ObjectId;
            public readonly List<Node> Children = new List<Node>();
        }

        private static readonly byte[] ColumnParityTable =
        {
            0x00, 0x55, 0x59, 0x0C, 0x65, 0x30, 0x3C, 0x69, 0x69, 0x3C, 0x30, 0x65, 0x0C, 0x59, 0x55, 0x00,
            0x95, 0xC0, 0xCC, 0x99, 0xF0, 0xA5, 0xA9, 0xFC, 0xFC, 0xA9, 0xA5, 0xF0, 0x99, 0xCC, 0xC0, 0x95,
            0x99, 0xCC, 0xC0, 0x95, 0xFC, 0xA9, 0xA5, 0xF0, 0xF0, 0xA5, 0xA9, 0xFC, 0x95, 0xC0, 0xCC, 0x99,
            0x0C, 0x59, 0x55, 0x00, 0x69, 0x3C, 0x30, 0x65, 0x65, 0x30, 0x3C, 0x69, 0x00, 0x55, 0x59, 0x0C,
            0xA5, 0xF0, 0xFC, 0xA9, 0xC0, 0x95, 0x99, 0xCC, 0xCC, 0x99, 0x95, 0xC0, 0xA9, 0xFC, 0xF0, 0xA5,
            0x30, 0x65, 0x69, 0x3C, 0x55, 0x00, 0x0C, 0x59, 0x59, 0x0C, 0x00, 0x55, 0x3C, 0x69, 0x65, 0x30,
            0x3C, 0x69, 0x65, 0x30, 0x59, 0x0C, 0x00, 0x55, 0x55, 0x00, 0x0C, 0x59, 0x30, 0x65, 0x69, 0x3C,
            0xA9, 0xFC, 0xF0, 0xA5, 0xCC, 0x99, 0x95, 0xC0, 0xC0, 0x95, 0x99, 0xCC, 0xA5, 0xF0, 0xFC, 0xA9,
            0xA9, 0xFC, 0xF0, 0xA5, 0xCC, 0x99, 0x95, 0xC0, 0xC0, 0x95, 0x99, 0xCC, 0xA5, 0xF0, 0xFC, 0xA9,
            0x3C, 0x69, 0x65, 0x30, 0x59, 0x0C, 0x00, 0x55, 0x55, 0x00, 0x0C, 0x59, 0x30, 0x65, 0x69, 0x3C,
            0x30, 0x65, 0x69, 0x3C, 0x55, 0x00, 0x0C, 0x59, 0x59, 0x0C, 0x00, 0x55, 0x3C, 0x69, 0x65, 0x30,
            0xA5, 0xF0, 0xFC, 0xA9, 0xC0, 0x95, 0x99, 0xCC, 0xCC, 0x99, 0x95, 0xC0, 0xA9, 0xFC, 0xF0, 0xA5,
            0x0C, 0x59, 0x55, 0x00, 0x69, 0x3C, 0x30, 0x65, 0x65, 0x30, 0x3C, 0x69, 0x00, 0x55, 0x59, 0x0C,
            0x99, 0xCC, 0xC0, 0x95, 0xFC, 0xA9, 0xA5, 0xF0, 0xF0, 0xA5, 0xA9, 0xFC, 0x95, 0xC0, 0xCC, 0x99,
            0x95, 0xC0, 0xCC, 0x99, 0xF0, 0xA5, 0xA9, 0xFC, 0xFC, 0xA9, 0xA5, 0xF0, 0x99, 0xCC, 0xC0, 0x95,
            0x00, 0x55, 0x59, 0x0C, 0x65, 0x30, 0x3C, 0x69, 0x69, 0x3C, 0x30, 0x65, 0x0C, 0x59, 0x55, 0x00
        };

        private readonly int PageSize;
        private readonly int OobSize;
        private readonly List<Node> Nodes = new List<Node>();
        private readonly Node Root;
        private uint NextObjectId = 0x100;
        private Stream ImageStream;

        public YaffsBuilder(int PageSize = 512, int OobSize = 16)
        {
            this.PageSize = (PageSize >= 512) ? PageSize : 512;
            this.OobSize = (OobSize >= 16) ? OobSize : 16;
            Root = new Node
            {
                Path = "/",
                Name = "",
                Type = FilesystemItemType.Directory,
                Mode = 0x1ED,
                ObjectId = 1,
                ParentId = 1
            };
            Nodes.Add(Root);
        }

        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Add(Path, FilesystemItemType.Block, User, Group, Mode, null, null, Major, Minor);

        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            Add(Path, FilesystemItemType.Character, User, Group, Mode, null, null, Major, Minor);

        public void Directory(string Path, uint User, uint Group, uint Mode) =>
            Add(Path, FilesystemItemType.Directory, User, Group, Mode, null, null, 0, 0);

        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode) =>
            Add(Path, FilesystemItemType.File, User, Group, Mode, Content ?? Array.Empty<byte>(), null, 0, 0);

        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            Add(Path, FilesystemItemType.Fifo, User, Group, Mode, null, null, 0, 0);

        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            Add(Path, FilesystemItemType.Socket, User, Group, Mode, null, null, 0, 0);

        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            Add(Path, FilesystemItemType.SymLink, User, Group, Mode, null, Target ?? "", 0, 0);

        private void Add(string Path, FilesystemItemType Type, uint User, uint Group, uint Mode,
            byte[] Content, string Target, uint Major, uint Minor)
        {
            string Normalized = Normalize(Path);
            if (Normalized == "/")
            {
                Root.User = User;
                Root.Group = Group;
                Root.Mode = Mode & 0xFFF;
                return;
            }

            Node Parent = Find(ParentOf(Normalized));
            if ((Parent == null) || (Parent.Type != FilesystemItemType.Directory))
                throw new InvalidOperationException($"YAFFS: parent of {Normalized} is not a directory");

            string Name = NameOf(Normalized);
            if (Parent.Children.Exists(N => N.Name == Name))
                throw new InvalidOperationException($"YAFFS: entry {Normalized} already exists");

            var Node = new Node
            {
                Path = Normalized,
                Name = Name,
                Type = Type,
                User = User,
                Group = Group,
                Mode = Mode & 0xFFF,
                Content = Content,
                Target = Target,
                Major = Major,
                Minor = Minor,
                ParentId = Parent.ObjectId,
                ObjectId = NextObjectId++
            };

            Parent.Children.Add(Node);
            Nodes.Add(Node);
        }

        private Node Find(string Path)
        {
            string Normalized = Normalize(Path);
            foreach (var N in Nodes)
                if (N.Path == Normalized)
                    return N;
            return null;
        }

        public byte[] GetFilesystemImage()
        {
            using (var Stream = new MemoryStream())
            {
                WriteFilesystemImage(Stream);
                return Stream.ToArray();
            }
        }

        public void WriteFilesystemImage(Stream Output)
        {
            if (Output == null) throw new ArgumentNullException(nameof(Output));

            ImageStream = Output;
            try
            {
                WriteObjectHeader(Root);

                foreach (var N in Nodes)
                {
                    if (N == Root)
                        continue;

                    WriteObjectHeader(N);
                    if (N.Type == FilesystemItemType.File)
                        WriteFileData(N);
                }
            }
            finally
            {
                ImageStream = null;
            }
        }

        private void WriteFileData(Node N)
        {
            int Chunk = 1;
            int Source = 0;
            while (Source < N.Content.Length)
            {
                int Length = Math.Min(PageSize, N.Content.Length - Source);
                var Data = new byte[PageSize];
                for (int i = 0; i < Data.Length; i++)
                    Data[i] = 0xFF;
                Array.Copy(N.Content, Source, Data, 0, Length);
                WriteChunk(Data, N.ObjectId, (uint)Chunk, Length);
                Source += Length;
                Chunk++;
            }
        }

        private void WriteObjectHeader(Node N)
        {
            var Data = new byte[PageSize];
            for (int i = 0; i < Data.Length; i++)
                Data[i] = 0xFF;

            uint Now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            WriteU32(Data, 0, (uint)ObjectType(N.Type));
            WriteU32(Data, 4, N.ParentId);
            WriteString(Data, 10, 256, N.Name);
            WriteU32(Data, 268, ModeValue(N));
            WriteU32(Data, 272, N.User);
            WriteU32(Data, 276, N.Group);
            WriteU32(Data, 280, Now);
            WriteU32(Data, 284, Now);
            WriteU32(Data, 288, Now);
            if (N.Type == FilesystemItemType.File)
                WriteU32(Data, 292, (uint)(N.Content?.Length ?? 0));
            WriteString(Data, 300, 160, N.Target ?? "");
            WriteU32(Data, 460, EncodeRdev(N));

            WriteChunk(Data, N.ObjectId, 0, 0xFFFF);
        }

        private void WriteChunk(byte[] Data, uint ObjectId, uint ChunkId, int NBytes)
        {
            ImageStream.Write(Data, 0, Data.Length);

            var Tags = new byte[8];
            uint W0 = (ChunkId & 0xFFFFF) | (((uint)NBytes & 0x3FF) << 22);
            uint NBytesMsb = (PageSize >= 1024) ? (((uint)NBytes >> 10) & 0x3) : 3;
            uint W1 = (ObjectId & 0x3FFFF) | (NBytesMsb << 30);
            WriteU32(Tags, 0, W0);
            WriteU32(Tags, 4, W1);
            uint Ecc = TagsEcc(Tags);
            WriteU32(Tags, 4, (W1 & ~(0xFFFu << 18)) | ((Ecc & 0xFFF) << 18));

            var Spare = new byte[16];
            for (int i = 0; i < Spare.Length; i++)
                Spare[i] = 0xFF;

            Spare[0] = Tags[0];
            Spare[1] = Tags[1];
            Spare[2] = Tags[2];
            Spare[3] = Tags[3];
            Spare[6] = Tags[4];
            Spare[7] = Tags[5];
            Spare[11] = Tags[6];
            Spare[12] = Tags[7];

            if (Data.Length >= 512)
            {
                DataEcc(Data, 0, Spare, 8);
                DataEcc(Data, 256, Spare, 13);
            }

            ImageStream.Write(Spare, 0, OobSize);

            if (OobSize > Spare.Length)
            {
                var Fill = new byte[OobSize - Spare.Length];
                for (int i = 0; i < Fill.Length; i++)
                    Fill[i] = 0xFF;
                ImageStream.Write(Fill, 0, Fill.Length);
            }
        }

        private uint ModeValue(Node N)
        {
            uint Type = N.Type switch
            {
                FilesystemItemType.Directory => 0x4000,
                FilesystemItemType.SymLink => 0xA000,
                FilesystemItemType.Block => 0x6000,
                FilesystemItemType.Character => 0x2000,
                FilesystemItemType.Fifo => 0x1000,
                FilesystemItemType.Socket => 0xC000,
                _ => 0x8000
            };
            return Type | (N.Mode & 0xFFF);
        }

        private static int ObjectType(FilesystemItemType Type) => Type switch
        {
            FilesystemItemType.File => 1,
            FilesystemItemType.SymLink => 2,
            FilesystemItemType.Directory => 3,
            FilesystemItemType.HardLink => 4,
            _ => 5
        };

        private uint EncodeRdev(Node N)
        {
            if ((N.Type != FilesystemItemType.Block) && (N.Type != FilesystemItemType.Character))
                return 0xFFFFFFFF;

            return ((N.Major & 0xFF) << 8) | (N.Minor & 0xFF);
        }

        private static uint TagsEcc(byte[] Tags)
        {
            uint Ecc = 0;
            uint Bit = 0;
            for (int i = 0; i < 8; i++)
            {
                for (int j = 1; j <= 0x80; j <<= 1)
                {
                    Bit++;
                    if ((Tags[i] & j) != 0)
                        Ecc ^= Bit;
                }
            }
            return Ecc;
        }

        private static void DataEcc(byte[] Data, int Offset, byte[] Spare, int EccOffset)
        {
            byte ColParity = 0;
            byte LineParity = 0;
            byte LineParityPrime = 0;

            for (int i = 0; i < 256; i++)
            {
                byte B = ColumnParityTable[Data[Offset + i]];
                ColParity ^= B;

                if ((B & 0x01) != 0)
                {
                    LineParity ^= (byte)i;
                    LineParityPrime ^= (byte)~i;
                }
            }

            Spare[EccOffset + 2] = (byte)((~ColParity) | 0x03);

            int T = 0;
            if ((LineParity & 0x80) != 0) T |= 0x80;
            if ((LineParityPrime & 0x80) != 0) T |= 0x40;
            if ((LineParity & 0x40) != 0) T |= 0x20;
            if ((LineParityPrime & 0x40) != 0) T |= 0x10;
            if ((LineParity & 0x20) != 0) T |= 0x08;
            if ((LineParityPrime & 0x20) != 0) T |= 0x04;
            if ((LineParity & 0x10) != 0) T |= 0x02;
            if ((LineParityPrime & 0x10) != 0) T |= 0x01;
            Spare[EccOffset + 1] = (byte)~T;

            T = 0;
            if ((LineParity & 0x08) != 0) T |= 0x80;
            if ((LineParityPrime & 0x08) != 0) T |= 0x40;
            if ((LineParity & 0x04) != 0) T |= 0x20;
            if ((LineParityPrime & 0x04) != 0) T |= 0x10;
            if ((LineParity & 0x02) != 0) T |= 0x08;
            if ((LineParityPrime & 0x02) != 0) T |= 0x04;
            if ((LineParity & 0x01) != 0) T |= 0x02;
            if ((LineParityPrime & 0x01) != 0) T |= 0x01;
            Spare[EccOffset] = (byte)~T;
        }

        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static void WriteString(byte[] Data, int Offset, int MaxLength, string Value)
        {
            var Bytes = Encoding.UTF8.GetBytes(Value ?? "");
            int Length = Math.Min(Bytes.Length, MaxLength - 1);
            Array.Copy(Bytes, 0, Data, Offset, Length);
            Data[Offset + Length] = 0;
        }

        private static string Normalize(string Path)
        {
            if (String.IsNullOrEmpty(Path) || (Path == ".") || (Path == "/"))
                return "/";
            return "/" + Path.Replace('\\', '/').Trim('/');
        }

        private static string NameOf(string Path) => Path.Substring(Path.LastIndexOf('/') + 1);

        private static string ParentOf(string Path)
        {
            int Pos = Path.LastIndexOf('/');
            return Pos <= 0 ? "/" : Path.Substring(0, Pos);
        }
    }
}
