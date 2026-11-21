using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NyaFs.Filesystem.Jffs
{
    /// <summary>
    /// Basic JFFS version 1 (Axis) writer. It emits one raw-inode node per file
    /// chunk and does not implement garbage collection or bad-block handling.
    /// </summary>
    public sealed class JffsBuilder : IFilesystemBuilder, IFilesystemStreamBuilder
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
            public uint Ino;
            public readonly List<Node> Children = new List<Node>();
        }

        private const uint Magic = 0x34383931; // "1984"
        private const int HeaderSize = 60;

        private readonly int EraseBlockSize;
        private readonly int PageSize;
        private readonly List<Node> Nodes = new List<Node>();
        private readonly Node Root;
        private uint NextIno = 2;
        private uint NextVersion = 1;
        private Stream Output;
        private long Written;

        public JffsBuilder(int EraseBlockSize = 0x10000, int PageSize = 4096)
        {
            this.EraseBlockSize = (EraseBlockSize > 0) ? EraseBlockSize : 0x10000;
            this.PageSize = (PageSize > 0) ? PageSize : 4096;
            Root = new Node
            {
                Path = "/",
                Name = "",
                Type = FilesystemItemType.Directory,
                Mode = 0x1ED,
                Ino = 1,
                ParentId = 0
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
                throw new InvalidOperationException($"JFFS: parent of {Normalized} is not a directory");

            string Name = NameOf(Normalized);
            if (Parent.Children.Exists(N => N.Name == Name))
                throw new InvalidOperationException($"JFFS: entry {Normalized} already exists");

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
                ParentId = Parent.Ino,
                Ino = NextIno++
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

            this.Output = Output;
            Written = 0;
            try
            {
                WriteObject(Root);

                foreach (var N in Nodes)
                {
                    if (N != Root)
                        WriteObject(N);
                }

                long Size = Align(Written, EraseBlockSize);
                if (Size > Written)
                    WriteFill(0xFF, Size - Written);
            }
            finally
            {
                this.Output = null;
            }
        }

        private void WriteObject(Node N)
        {
            byte[] Payload = N.Type == FilesystemItemType.SymLink
                ? Encoding.UTF8.GetBytes(N.Target ?? "")
                : (N.Type == FilesystemItemType.File ? (N.Content ?? Array.Empty<byte>()) : Array.Empty<byte>());

            if (Payload.Length == 0)
            {
                WriteNode(N, 0, Array.Empty<byte>(), true);
                return;
            }

            for (int Offset = 0; Offset < Payload.Length; Offset += PageSize)
            {
                int Length = Math.Min(PageSize, Payload.Length - Offset);
                var Chunk = new byte[Length];
                Array.Copy(Payload, Offset, Chunk, 0, Length);
                WriteNode(N, Offset, Chunk, Offset == 0);
            }
        }

        private void WriteNode(Node N, int Offset, byte[] Chunk, bool WithName)
        {
            var Name = WithName ? Encoding.UTF8.GetBytes(N.Name) : Array.Empty<byte>();
            int NamePad = Align(Name.Length, 4);
            int DataPad = Align(Chunk.Length, 4);
            var Buffer = new byte[HeaderSize + NamePad + DataPad];
            for (int i = 0; i < Buffer.Length; i++)
                Buffer[i] = 0xFF;

            uint Now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            WriteU32(Buffer, 0, Magic);
            WriteU32(Buffer, 4, N.Ino);
            WriteU32(Buffer, 8, N.ParentId);
            WriteU32(Buffer, 12, NextVersion++);
            WriteU32(Buffer, 16, ModeValue(N));
            WriteU16(Buffer, 20, N.User & 0xFFFF);
            WriteU16(Buffer, 22, N.Group & 0xFFFF);
            WriteU32(Buffer, 24, Now);
            WriteU32(Buffer, 28, Now);
            WriteU32(Buffer, 32, Now);
            WriteU32(Buffer, 36, (uint)Offset);
            WriteU32(Buffer, 40, (uint)Chunk.Length);
            WriteU32(Buffer, 44, (uint)Chunk.Length);
            Buffer[48] = (byte)Name.Length;
            Buffer[49] = 1;
            Buffer[50] = 0;
            Buffer[51] = 0;
            WriteU32(Buffer, 52, Sum(Chunk));
            WriteU16(Buffer, 56, Sum(Name) & 0xFFFF);
            WriteU16(Buffer, 58, 0);

            Array.Copy(Name, 0, Buffer, HeaderSize, Name.Length);
            Array.Copy(Chunk, 0, Buffer, HeaderSize + NamePad, Chunk.Length);

            Buffer[51] = 0xFF;
            WriteU16(Buffer, 58, SumHeader(Buffer));

            Output.Write(Buffer, 0, Buffer.Length);
            Written += Buffer.Length;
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

        private void WriteFill(byte Value, long Count)
        {
            var Buffer = new byte[64 * 1024];
            for (int i = 0; i < Buffer.Length; i++)
                Buffer[i] = Value;

            while (Count > 0)
            {
                int Length = (int)Math.Min(Count, Buffer.Length);
                Output.Write(Buffer, 0, Length);
                Count -= Length;
                Written += Length;
            }
        }

        private static uint SumHeader(byte[] Data)
        {
            uint Sum = 0;
            for (int i = 0; i < HeaderSize; i++)
            {
                byte Value = ((i == 51) || (i == 58) || (i == 59)) ? (byte)0 : Data[i];
                Sum += Value;
            }
            return Sum;
        }

        private static uint Sum(byte[] Data)
        {
            uint Sum = 0;
            for (int i = 0; i < Data.Length; i++)
                Sum += Data[i];
            return Sum;
        }

        private static void WriteU16(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static int Align(int Value, int Alignment) => (Value + Alignment - 1) / Alignment * Alignment;

        private static long Align(long Value, int Alignment) => (Value + Alignment - 1) / Alignment * Alignment;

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
