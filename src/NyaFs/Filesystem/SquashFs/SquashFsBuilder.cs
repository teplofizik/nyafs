using NyaFs.Filesystem.Universal;
using NyaFs.ImageFormat.Types;
using NyaIO.Data;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using NyaFs.Filesystem.SquashFs.Builder;

namespace NyaFs.Filesystem.SquashFs
{
    public class SquashFsBuilder : IFilesystemBuilder, IFilesystemStreamBuilder, Universal.IXattrBuilder, Universal.IFilesystemTimeBuilder
    {
        private Compression.BaseCompressor Comp;

        private readonly Dictionary<string, Dictionary<string, byte[]>> Xattrs =
            new Dictionary<string, Dictionary<string, byte[]>>(StringComparer.Ordinal);

        private List<Dictionary<string, byte[]>> XAttrSets = null;

        /// <summary>
        /// Superblock
        /// </summary>
        private Types.SqSuperblock Superblock;

        /// <summary>Write all multi-byte structures in big-endian byte order.</summary>
        public bool BigEndian { get; }

        /// <summary>
        /// Fragments
        /// </summary>
        private List<Types.SqFragmentBlockEntry> Fragments = new List<Types.SqFragmentBlockEntry>();

        /// <summary>
        /// Temporary Id table
        /// </summary>
        private List<uint> IdTable = new List<uint>();

        // Directory table, Export table

        /// <summary>
        /// Directory table
        /// </summary>

        private List<Builder.Node> Nodes = new List<Builder.Node>();

        /// <summary>
        /// Metadata blocks. Nodes must be grouped by directory
        /// </summary>
        private List<Builder.Node[]> NodesBlocks = new List<Builder.Node[]>();

        /// <summary>
        /// Export metablocks
        /// </summary>
        private List<uint> ExportBlocks = new List<uint>();

        List<uint> FragmentTablesList = new List<uint>();

        private byte[] FragmentBlock;

        private ulong FragmentDataStart = 0;

        private uint MetadataBlockSize = 0x2000u;
        private uint MaxNodesPerMetadataBlock = 180;

        private bool DebugBuilder = false;

        public SquashFsBuilder(Types.SqCompressionType Type) : this(Type, 0x20000, false)
        {

        }

        public SquashFsBuilder(Types.SqCompressionType Type, uint BlockSize) : this(Type, BlockSize, false)
        {

        }

        public SquashFsBuilder(Types.SqCompressionType Type, uint BlockSize, bool BigEndian)
        {
            this.BigEndian = BigEndian;
            Superblock = new Types.SqSuperblock(BigEndian);
            Superblock.Flags |= Types.SqSuperblockFlags.UNCOMPRESSED_INODES;
            SetBlockSize(BlockSize);
            InitCompressor(Type);
        }

        private void WriteU16(byte[] Data, int Offset, uint Value)
        {
            if (BigEndian)
                Data.WriteUInt16BE(Offset, Value);
            else
                Data.WriteUInt16(Offset, Value);
        }

        private void WriteU32(byte[] Data, int Offset, uint Value)
        {
            if (BigEndian)
                Data.WriteUInt32BE(Offset, Value);
            else
                Data.WriteUInt32(Offset, Value);
        }

        private void WriteU64(byte[] Data, int Offset, ulong Value)
        {
            if (BigEndian)
                Data.WriteUInt64BE(Offset, Value);
            else
                Data.WriteUInt64(Offset, Value);
        }

        private void SetBlockSize(uint BlockSize)
        {
            if ((BlockSize < 4096) || (BlockSize > 1048576) || ((BlockSize & (BlockSize - 1)) != 0))
                throw new ArgumentException($"SquashFS block size must be a power of two between 4 KiB and 1 MiB, got {BlockSize}");

            Superblock.BlockSize = BlockSize;

            uint Log = 0;
            while ((1u << (int)Log) < BlockSize)
                Log++;
            Superblock.BlockLog = Log;
        }

        private void InitCompressor(Types.SqCompressionType Type)
        {
            switch (Type)
            {
                case Types.SqCompressionType.Lzma:
                    Superblock.CompressionId = Types.SqCompressionType.Lzma;
                    Comp = new Compression.Lzma();
                    break;

                case Types.SqCompressionType.Gzip:
                    Superblock.CompressionId = Types.SqCompressionType.Gzip;
                    Comp = new Compression.Gzip();
                    break;

                case Types.SqCompressionType.Lz4:
                    Superblock.CompressionId = Types.SqCompressionType.Lz4;
                    Comp = new Compression.Lz4();
                    // Add compression options!..
                    break;

                case Types.SqCompressionType.Lzo:
                    Superblock.CompressionId = Types.SqCompressionType.Lzo;
                    Comp = new Compression.Lzo();
                    break;

                case Types.SqCompressionType.Zstd:
                    Superblock.CompressionId = Types.SqCompressionType.Zstd;
                    Comp = new Compression.Zstd();
                    break;

                case Types.SqCompressionType.Xz:
                    Superblock.CompressionId = Types.SqCompressionType.Xz;
                    Comp = new Compression.Xz();
                    break;
            }
        }

        private uint GetIdIndex(uint Id)
        {
            for(int i = 0; i < IdTable.Count; i++)
            {
                if (IdTable[i] == Id)
                    return Convert.ToUInt32(i);
            }

            throw new ArgumentException("Unknown user/group id!");
        }

        private void PreprocessNodes()
        {
            var NewNodesList = new List<Builder.Node>();
            var NewNodes = new List<Builder.Node>();
            NewNodes.Add(Nodes[0]);
           
            // Process UID/GID
            foreach (var N in Nodes)
            {
                N.UId = GetIdIndex(N.User);
                N.GId = GetIdIndex(N.Group);
            }

            foreach (var N in Nodes)
            {
                if (N.Type == Types.SqInodeType.BasicDirectory)
                {
                    var D = N as Builder.Nodes.Dir;

                    // Check 
                    if(NewNodes.Count + D.Entries.Count > MaxNodesPerMetadataBlock)
                    {
                        var Arr = NewNodes.ToArray();
                        NewNodesList.AddRange(Arr);
                        NodesBlocks.Add(Arr);

                        NewNodes.Clear();
                    }
                    foreach(var DN in D.Entries)
                        NewNodes.Add(DN.Node);
                }
            }

            if(NewNodes.Count > 0)
            {
                var Arr = NewNodes.ToArray();
                NewNodesList.AddRange(Arr);
                NodesBlocks.Add(Arr);
            }

            Nodes = NewNodesList;
        }

        /// <summary>
        /// Add full data blocks of file...
        /// </summary>
        /// <param name="File"></param>
        /// <param name="Dst"></param>
        private void AddBlocks(IByteSink Dst, Builder.Nodes.File File)
        {
            var Blocks = File.GetBlocks();
            if (Blocks.Count > 0)
            {
                File.DataBlockOffset = Dst.Count;
                File.DataBlocksSizes = new uint[Blocks.Count];

                for(int i = 0; i < Blocks.Count; i++)
                {
                    var Compressed = Comp.Compress(Blocks[i]);
                    if (DebugBuilder) Debug.WriteLine($"File {File.Path}: block {i} offset {Dst.Count:X08} size {Compressed.Length:X06}");
                    Dst.AddRange(Compressed);


                    File.DataBlocksSizes[i] = Convert.ToUInt32(Compressed.Length);
                }
            }
        }

        private void AppendData(IByteSink Dst)
        {
            foreach(var N in Nodes)
            {
                if(N.Type == Types.SqInodeType.BasicFile)
                {
                    var F = N as Builder.Nodes.File;

                    AddBlocks(Dst, F);
                }
            }

            FragmentDataStart = Convert.ToUInt64(Dst.Count);
            Dst.AddRange(FragmentBlock);
        }

        private void PrepareFragmentTable()
        {
            var Dst = new ListSink();

            // Write fragment content
            uint Start = Convert.ToUInt32(Dst.Count);
            var Writer = new Builder.MetadataWriter(Dst, Start, Superblock.BlockSize, Comp, false, BigEndian);
            foreach (var N in Nodes)
            {
                if (N.Type == Types.SqInodeType.BasicFile)
                {
                    var F = N as Builder.Nodes.File;
                    var Fragment = F.GetFragment();
                    //System.IO.File.WriteAllBytes($"fragments/file/fragment_{Fragment.Length:x06}_{F.Path.Replace('/', '_')}.bin", Fragment);

                    if ((Fragment != null) && (Fragment.Length > 0))
                    {
                        // For this time fill block by padding, but there is need to search fragment that fit in free space (
                        // TODO: FragmentFeeder(AvailSize)
                        long AvailSize = Writer.CurrentBlockFreeSize;
                        if(AvailSize < Fragment.Length)
                        {
                            // Fill block by zero
                            byte[] Temp = new byte[AvailSize];
                            Temp.Fill((byte)0);

                            Writer.Write(Temp);
                            Writer.Flush();

                            uint PosF = Convert.ToUInt32(Dst.Count);
                            if (PosF != Start)
                            {
                                Fragments.Add(new Types.SqFragmentBlockEntry(F.Path, Start, PosF - Start, true, BigEndian));
                                Start = PosF;
                            }
                        }

                        F.FragmentIndex = Convert.ToUInt32(Fragments.Count);
                        F.FragmentRef = Writer.Write(Fragment);

                        if (DebugBuilder) Debug.WriteLine($"PrepareFragmentTable data: {F.Path} idx {F.FragmentIndex} sz {Fragment.Length:x06}  bl {F.FragmentRef.SqRef.Block} of {F.FragmentRef.SqRef.Offset:x06}");

                        uint Pos = Convert.ToUInt32(Dst.Count);
                        if (Pos != Start)
                        {
                            Fragments.Add(new Types.SqFragmentBlockEntry(F.Path, Start, Pos - Start, true, BigEndian));
                            Start = Pos;
                        }
                    }
                }
            }
            Writer.Flush();

            {
                uint Pos = Convert.ToUInt32(Dst.Count);
                if (Pos != Start)
                {
                    Fragments.Add(new Types.SqFragmentBlockEntry("Unknown", Start, Pos - Start, true, BigEndian));
                }
            }

            FragmentBlock = Dst.ToArray();
        }

        private void AppendFragmentTable(IByteSink Dst)
        {
            if (DebugBuilder) Debug.WriteLine($"AppendFragmentTable data: {Dst.Count:x06}");
            // Write fragment tables list

            var Writer = new Builder.MetadataWriter(Dst, 0, MetadataBlockSize, Comp, true, BigEndian);
            Writer.FullBlocks = false;
            uint LastTable = Convert.ToUInt32(Dst.Count);
            FragmentTablesList.Add(LastTable);
            //foreach (var F in Fragments)
            //int id = 0;
            for (int i = 0; i < Fragments.Count; i++)
            {
                var F = Fragments[i];
                F.Start += FragmentDataStart;
                if (DebugBuilder) Debug.WriteLine($"Fragment {i}: start {F.Start:x08} size: {F.Size:x04} address {Dst.Count:X08}");
                var Raw = F.getPacket();

                //System.IO.File.WriteAllBytes($"fragments/fragment_{F.Size:x06}_writed_{F.Path}.bin", Tmp.ReadArray(Convert.ToInt64(F.Start), F.Size));
                //id++;

                var FragmentRef = Writer.Write(Raw);
                uint Pos = Convert.ToUInt32(Dst.Count);
                if (Pos != LastTable)
                {
                    LastTable = Pos;
                    FragmentTablesList.Add(LastTable);
                }
            }
            Writer.Flush();

            if (DebugBuilder) Debug.WriteLine($"AppendFragmentTable table: {Dst.Count:x06}");
            Superblock.FragmentTableStart = Convert.ToUInt64(Dst.Count);
            var Temp = new byte[8];
            foreach (var T in FragmentTablesList)
            {
                if (BigEndian)
                    Temp.WriteUInt64BE(0, T);
                else
                    Temp.WriteUInt64(0, T);
                Dst.AddRange(Temp);
            }
        }

        private void AppendIdTable(IByteSink Dst)
        {
            if (DebugBuilder) Debug.WriteLine($"AppendIdTable data: {Dst.Count:x06}");

            uint MdAddress = Convert.ToUInt32(Dst.Count);
            var Table = new Builder.IdTable(IdTable.ToArray(), BigEndian);
            Dst.AddRange(Table.Data);

            if (DebugBuilder) Debug.WriteLine($"AppendIdTable table: {Dst.Count:x06}");
            Superblock.IdTableStart = Convert.ToUInt64(Dst.Count);
            byte[] Temp = new byte[8];
            if (BigEndian)
                Temp.WriteUInt64BE(0, MdAddress);
            else
                Temp.WriteUInt64(0, MdAddress);
            Dst.AddRange(Temp);

        }

        private void AppendDirectoryTable(IByteSink Dst)
        {
            if (DebugBuilder) Debug.WriteLine($"AppendDirectoryTable data: {Dst.Count:x06}");
            Superblock.DirectoryTableStart = Convert.ToUInt64(Dst.Count);

            var Temp = new ListSink();
            Builder.MetadataWriter Writer = new Builder.MetadataWriter(Temp, 0, MetadataBlockSize, Comp, true, BigEndian);
            Writer.FullBlocks = true;
            foreach (var N in Nodes)
            {
                if (N.Type == Types.SqInodeType.BasicDirectory)
                {
                    var D = N as Builder.Nodes.Dir;

                    D.EntriesRef = Writer.Write(D.GetEntries());
                }
            }

            Writer.Flush();
            Dst.AddRange(Temp.ToArray());
            if (DebugBuilder) Debug.WriteLine($"AppendDirectoryTable data end: {Dst.Count:x06}");

            // Update dirs data refs
            foreach (var N in Nodes)
            {
                if (N.Type == Types.SqInodeType.BasicDirectory)
                {
                    var D = N as Builder.Nodes.Dir;
                    bool IsExtended = D.XAttrIndex != Types.SqInode.InvalidXAttr;

                    // Fix reference
                    var DE = new Types.Nodes.BasicDirectory(
                        ReadUncompressedMetadata(Dst, Superblock.INodeTableStart, D.Ref, IsExtended ? 0x28u : 0x20u),
                        IsExtended,
                        BigEndian);

                    DE.DirBlockStart = Convert.ToUInt32(D.EntriesRef.MetadataOffset);
                    DE.BlockOffset = Convert.ToUInt32(D.EntriesRef.UnpackedOffset);
                    DE.FileSize = D.GetSize();

                    if (DebugBuilder) Debug.WriteLine($"Directory node {N.Index} {N.Path} entry data: block={DE.DirBlockStart:x06} offset={DE.BlockOffset:x06} (entries {D.Entries.Count} address {Dst.Count:X08})");

                    var Raw = DE.getPacket();
                    WriteUncompressedMetadata(Dst, Superblock.INodeTableStart, D.Ref, Raw);
                }
            }
        }

        private byte[] ReadUncompressedMetadata(IByteSink Dst, ulong Start, Builder.MetadataRef Ref, uint Length)
        {
            int Offset = Convert.ToInt32(Start + Ref.MetadataOffset + 2 + Ref.UnpackedOffset);
            var Res = new byte[Length];
            for (int i = 0; i < Length; i++)
                Array.Copy(Dst.ReadAt(Offset, Convert.ToInt32(Length)), 0, Res, 0, Convert.ToInt32(Length));

            return Res;
        }

        private void WriteUncompressedMetadata(IByteSink Dst, ulong Start, Builder.MetadataRef Ref, byte[] Data)
        {
            int Offset = Convert.ToInt32(Start + Ref.MetadataOffset + 2 + Ref.UnpackedOffset);
            Dst.WriteAt(Offset, Data);
        }

        private void AppendINodeTable(IByteSink Dst)
        {
            Superblock.INodeTableStart = Convert.ToUInt64(Dst.Count);
            if (DebugBuilder) Debug.WriteLine($"AppendINodeTable: {Dst.Count:x06}");

            var Temp = new ListSink();
            Builder.MetadataWriter Writer = new Builder.MetadataWriter(Temp, 0, MetadataBlockSize, null, true, BigEndian);
            Writer.FullBlocks = true;
            for (int b = 0; b < NodesBlocks.Count; b++)
            {
                var BNode = NodesBlocks[b];
                if (DebugBuilder) Debug.WriteLine($"Node block {b}: offset {Temp.Count:x06}");
                for (int i = 0; i < BNode.Length; i++)
                {
                    var Node = BNode[i].GetINode();
                    Node.INodeNumber = BNode[i].Index;

                    if (Times.TryGetValue(NormPath(BNode[i].Path), out DateTime Modified))
                        Node.ModifiedTime = Convert.ToUInt32(Universal.Helper.FsHelper.ToUnixSeconds(Modified));

                    var Data = Node.getPacket();

                    BNode[i].Ref = Writer.Write(Data);
                    if (DebugBuilder) Debug.WriteLine($"Node {Node.INodeNumber}: offset {BNode[i].Ref.MetadataOffset:x08} unp: {BNode[i].Ref.UnpackedOffset:x08} (address {Dst.Count:X08})");
                }

                Writer.Flush();
            }

            Writer.Flush();
            Dst.AddRange(Temp.ToArray());
        }

        private void AppendExportTable(IByteSink Dst)
        {
            if (DebugBuilder) Debug.WriteLine($"AppendExportTable data: {Dst.Count:x06}");

            // Add export data [inode table]
            var Writer = new Builder.MetadataWriter(Dst, 0, 0x8000, Comp, true, BigEndian);
            uint Base = Convert.ToUInt32(Dst.Count);
            ExportBlocks.Add(Base);
            foreach (var N in Nodes)
            {
                Writer.Write(N.Ref.BytesValue(BigEndian));

                uint Pos = Convert.ToUInt32(Dst.Count);
                if (Pos != Base)
                {
                    Base = Pos;
                    ExportBlocks.Add(Base);
                }
            }

            Writer.Flush();

            if (DebugBuilder) Debug.WriteLine($"AppendExportTable table: {Dst.Count:x06}");
            Superblock.ExportTableStart = Convert.ToUInt64(Dst.Count);

            byte[] Temp = new byte[8];
            for (int i = 0; i < ExportBlocks.Count; i++)
            {
                WriteU64(Temp, 0, ExportBlocks[i]);

                Dst.AddRange(Temp);
            }
        }

        /// <summary>
        /// Write correct offsets to tables
        /// </summary>
        /// <param name="Image"></param>
        private void UpdateSuperBlock(IByteSink Image)
        {
            var SB = Superblock;

            var RootDirRef = Nodes.First().Ref;

            SB.BytesUsed = Convert.ToUInt32(Image.Count);
            SB.RootINodeRef = RootDirRef.SqRef;
            SB.IdCount = Convert.ToUInt32(IdTable.Count);
            SB.INodeCount = Convert.ToUInt32(Nodes.Count);
            SB.IdTableStart = Superblock.IdTableStart;
            SB.XAttrIdTableStart = Superblock.XAttrIdTableStart;
            SB.FragmentTableStart = Superblock.FragmentTableStart;
            SB.FragmentEntryCount = Convert.ToUInt32(Fragments.Count);
            SB.ExportTableStart = Superblock.ExportTableStart;
            SB.INodeTableStart = Superblock.INodeTableStart;
            SB.DirectoryTableStart = Superblock.DirectoryTableStart;
            SB.Flags = Superblock.Flags;
            Image.WriteAt(0, SB.getPacket());
        }

        private Builder.Nodes.Dir GetParentDirectory(string Path)
        {
            var Parent = Universal.Helper.FsHelper.GetParentDirPath(Path);

            foreach (var D in Nodes)
            {
                if (D.Path == Parent)
                    return D as Builder.Nodes.Dir;
            }

            return null;
        }

        // Build ID table
        private void PreprocessId(uint User, uint Group)
        {
            // Check user id
            if (!IdTable.Contains(User)) IdTable.Add(User);
            // Check group id
            if (!IdTable.Contains(Group)) IdTable.Add(Group);
        }

        private void AddNestedNode(string Path, Func<Builder.Node> NodeGetter)
        {
            var Parent = GetParentDirectory(Path);
            if ((Parent != null) || (Path == "/"))
            {
                var N = NodeGetter();
                N.Index = Convert.ToUInt32(Nodes.Count + 1);

                PreprocessId(N.User, N.Group);

                if(N.Type == Types.SqInodeType.BasicDirectory)
                {
                    var D = N as Builder.Nodes.Dir;
                    D.Parent = (Parent != null) ? Parent.Index : 1;
                }

                if (Parent != null)
                    Parent.AddEntry(new Builder.DirectoryEntry(Universal.Helper.FsHelper.GetName(Path), N));

                Nodes.Add(N);
            }
            else
                throw new InvalidOperationException($"Cannot add entry with path {Path}: no parent dir.");
        }

        // ---- extended attributes ----

        private static string NormPath(string Path)
        {
            var P = (Path ?? "").Replace('\\', '/');
            while (P.StartsWith("/")) P = P.Substring(1);
            return P.TrimEnd('/');
        }

        private readonly Dictionary<string, DateTime> Times = new Dictionary<string, DateTime>(StringComparer.Ordinal);

        public void SetItemTimes(string Path, DateTime Created, DateTime Modified)
        {
            // SquashFS stores only the modification time per inode.
            if (Universal.Helper.FsHelper.HasTimestamp(Modified))
                Times[NormPath(Path)] = Modified;
        }

        public void Xattr(string Path, string Name, byte[] Value)
        {
            var P = NormPath(Path);
            if (!Xattrs.TryGetValue(P, out var D))
            {
                D = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                Xattrs[P] = D;
            }

            D[Name] = Value ?? Array.Empty<byte>();
        }

        private static string XAttrKey(Dictionary<string, byte[]> Attrs)
        {
            var Parts = new List<string>();
            foreach (var KV in Attrs.OrderBy(K => K.Key, StringComparer.Ordinal))
                Parts.Add(KV.Key + "\0" + Convert.ToBase64String(KV.Value ?? Array.Empty<byte>()));

            return string.Join("\n", Parts);
        }

        private static bool SplitXAttrName(string Name, out ushort Type, out string Rest)
        {
            if (Name.StartsWith("user.", StringComparison.Ordinal)) { Type = 0; Rest = Name.Substring(5); return true; }
            if (Name.StartsWith("trusted.", StringComparison.Ordinal)) { Type = 1; Rest = Name.Substring(8); return true; }
            if (Name.StartsWith("security.", StringComparison.Ordinal)) { Type = 2; Rest = Name.Substring(9); return true; }

            Type = 0;
            Rest = null;
            return false;
        }

        private byte[] BuildXAttrList(Dictionary<string, byte[]> Attrs)
        {
            var Names = new List<string>(Attrs.Keys);
            Names.Sort(StringComparer.Ordinal);

            var Res = new List<byte>();
            foreach (var Name in Names)
            {
                if (!SplitXAttrName(Name, out ushort Type, out string Rest))
                    throw new ArgumentException($"SquashFs: unsupported xattr name '{Name}'");

                var NameBytes = Encoding.UTF8.GetBytes(Rest);
                var Value = Attrs[Name] ?? Array.Empty<byte>();

                if (NameBytes.Length > UInt16.MaxValue)
                    throw new ArgumentException($"SquashFs: xattr name '{Name}' is too long");

                var Header = new byte[0x04];
                WriteU16(Header, 0, Type);
                WriteU16(Header, 2, Convert.ToUInt32(NameBytes.Length));
                Res.AddRange(Header);
                Res.AddRange(NameBytes);

                var ValueHeader = new byte[0x04];
                WriteU32(ValueHeader, 0, Convert.ToUInt32(Value.Length));
                Res.AddRange(ValueHeader);
                Res.AddRange(Value);
            }

            return Res.ToArray();
        }

        private void PrepareXAttrs()
        {
            XAttrSets = new List<Dictionary<string, byte[]>>();
            var IdByKey = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (var N in Nodes)
                N.XAttrIndex = Types.SqInode.InvalidXAttr;

            foreach (var N in Nodes)
            {
                if (!Xattrs.TryGetValue(NormPath(N.Path), out var Attrs) || (Attrs.Count == 0))
                    continue;

                var Key = XAttrKey(Attrs);
                if (!IdByKey.TryGetValue(Key, out int Id))
                {
                    Id = XAttrSets.Count;
                    IdByKey[Key] = Id;
                    XAttrSets.Add(Attrs);
                }

                N.XAttrIndex = Convert.ToUInt32(Id);
            }

            if (XAttrSets.Count == 0)
            {
                Superblock.XAttrIdTableStart = 0xfffffffffffffffful;
                Superblock.Flags |= Types.SqSuperblockFlags.NO_XATTRS;
            }
            else
            {
                Superblock.Flags &= ~Types.SqSuperblockFlags.NO_XATTRS;
            }

            // The xattr metadata and id table are compressed with the filesystem compressor.
            Superblock.Flags &= ~Types.SqSuperblockFlags.UNCOMPRESSED_XATTRS;
        }

        private List<int> GetMetadataBlockOffsets(byte[] Data)
        {
            var Res = new List<int>();
            int Pos = 0;

            while (Pos < Data.Length)
            {
                Res.Add(Pos);
                uint Header = BigEndian ? Data.ReadUInt16BE(Pos) : Data.ReadUInt16(Pos);
                Pos += 2 + Convert.ToInt32(Header & 0x7FFFu);
            }

            return Res;
        }

        private void AppendXAttrTable(IByteSink Dst)
        {
            if ((XAttrSets == null) || (XAttrSets.Count == 0))
            {
                Superblock.XAttrIdTableStart = 0xfffffffffffffffful;
                return;
            }

            ulong TableStart = Convert.ToUInt64(Dst.Count);

            var Data = new ListSink();
            var Writer = new Builder.MetadataWriter(Data, 0, MetadataBlockSize, Comp, true, BigEndian);
            var Ids = new List<Types.SqXattrId>();

            foreach (var Attrs in XAttrSets)
            {
                var Body = BuildXAttrList(Attrs);
                var Ref = Writer.Write(Body);

                var Id = new Types.SqXattrId(BigEndian);
                Id.XAttr = Ref.Value;
                Id.Count = Convert.ToUInt32(Attrs.Count);
                Id.Size = Convert.ToUInt32(Attrs.Sum(KV => Encoding.UTF8.GetByteCount(KV.Key) + 1 + (KV.Value?.Length ?? 0)));
                Ids.Add(Id);
            }

            Writer.Flush();
            Dst.AddRange(Data.ToArray());

            var IdData = new ListSink();
            var IdWriter = new Builder.MetadataWriter(IdData, 0, MetadataBlockSize, Comp, true, BigEndian);
            foreach (var Id in Ids)
                IdWriter.Write(Id.getPacket());
            IdWriter.Flush();

            var IdBlockOffsets = GetMetadataBlockOffsets(IdData.ToArray());
            ulong IdDataStart = Convert.ToUInt64(Dst.Count);
            Dst.AddRange(IdData.ToArray());

            Superblock.XAttrIdTableStart = Convert.ToUInt64(Dst.Count);

            var Header = new byte[0x10];
            WriteU64(Header, 0, TableStart);
            WriteU32(Header, 8, Convert.ToUInt32(Ids.Count));
            WriteU32(Header, 12, 0);
            Dst.AddRange(Header);

            foreach (var Offset in IdBlockOffsets)
            {
                var Temp = new byte[0x08];
                WriteU64(Temp, 0, IdDataStart + Convert.ToUInt64(Offset));
                Dst.AddRange(Temp);
            }
        }

        private void AddCompressorOptions(IByteSink Dst)
        {
            if(Superblock.CompressionId == Types.SqCompressionType.Lz4)
            {
                var Writer = new Builder.MetadataWriter(Dst, 0, 0x8000, Comp, true, BigEndian);
                Writer.Write(Comp.getPacket());
                Writer.Flush();

                Superblock.Flags |= Types.SqSuperblockFlags.COMPRESSOR_OPTIONS;
            }
        }

        public SquashFsBuilder SetModificationTimestamp(DateTime ModificationTimestamp)
        {
            Superblock.ModificationTime = Universal.Helper.FsHelper.ConvertToUnixTimestamp(ModificationTimestamp);
            return this;
        }

        /// <summary>
        /// Get builded filesystem image
        /// </summary>
        /// <returns></returns>
        public byte[] GetFilesystemImage()
        {
            var Res = new ListSink();
            Build(Res);
            return Res.ToArray();
        }

        public void WriteFilesystemImage(Stream Output)
        {
            var Res = Output.CanSeek ? (IByteSink)new StreamSink(Output) : new ListSink();
            Build(Res);
            if (Res is ListSink Memory)
            {
                var Data = Memory.ToArray();
                Output.Write(Data, 0, Data.Length);
            }
            else
                Output.Flush();
        }

        private void Build(IByteSink Res)
        {
            Res.AddRange(Superblock.getPacket());

            PreprocessNodes();
            PrepareXAttrs();
            PrepareFragmentTable();

            AddCompressorOptions(Res);
            AppendData(Res);
            AppendINodeTable(Res);
            AppendDirectoryTable(Res);
            AppendFragmentTable(Res);
            AppendExportTable(Res);
            AppendIdTable(Res);
            AppendXAttrTable(Res);

            UpdateSuperBlock(Res);
        }
        /// <summary>
        /// Create block device
        /// </summary>
        /// <param name="Path">Path to block device</param>
        /// <param name="Major">Major number</param>
        /// <param name="Minor">Minor number</param>
        /// <param name="User">Owner user</param>
        /// <param name="Group">Owner group</param>
        /// <param name="Mode">Access mode</param>
        public void Block(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) => 
            AddNestedNode(Path, () => new Builder.Nodes.Block(Path, User, Group, Mode, Major, Minor, BigEndian));

        /// <summary>
        /// Create char device
        /// </summary>
        /// <param name="Path">Path to char device</param>
        /// <param name="Major">Major number</param>
        /// <param name="Minor">Minor number</param>
        /// <param name="User">Owner user</param>
        /// <param name="Group">Owner group</param>
        /// <param name="Mode">Access mode</param>
        public void Char(string Path, uint Major, uint Minor, uint User, uint Group, uint Mode) =>
            AddNestedNode(Path, () => new Builder.Nodes.Char(Path, User, Group, Mode, Major, Minor, BigEndian));

        /// <summary>
        /// Create directory
        /// </summary>
        /// <param name="Path">Path to directory (parent dir must exists)</param>
        /// <param name="User">Owner user</param>
        /// <param name="Group">Owner group</param>
        /// <param name="Mode">Access mode</param>
        public void Directory(string Path, uint User, uint Group, uint Mode) =>
            AddNestedNode(Path, () => new Builder.Nodes.Dir(Path, User, Group, Mode, BigEndian));

        /// <summary>
        /// Create fifo
        /// </summary>
        /// <param name="Path">Path to fifo</param>
        /// <param name="User">Owner user</param>
        /// <param name="Group">Owner group</param>
        /// <param name="Mode">Access mode</param>
        public void Fifo(string Path, uint User, uint Group, uint Mode) =>
            AddNestedNode(Path, () => new Builder.Nodes.Fifo(Path, User, Group, Mode, BigEndian));

        /// <summary>
        /// Create file
        /// </summary>
        /// <param name="Path">Path to file</param>
        /// <param name="Content">File content</param>
        /// <param name="User">Owner user</param>
        /// <param name="Group">Owner group</param>
        /// <param name="Mode">Access mode</param>
        public void File(string Path, byte[] Content, uint User, uint Group, uint Mode) =>
            AddNestedNode(Path, () => new Builder.Nodes.File(Path, User, Group, Mode, Superblock.BlockSize, Content, BigEndian));

        /// <summary>
        /// Create socket
        /// </summary>
        /// <param name="Path">Path to socket</param>
        /// <param name="User">Owner user</param>
        /// <param name="Group">Owner group</param>
        /// <param name="Mode">Access mode</param>
        public void Socket(string Path, uint User, uint Group, uint Mode) =>
            AddNestedNode(Path, () => new Builder.Nodes.Socket(Path, User, Group, Mode, BigEndian));

        /// <summary>
        /// Create symlink
        /// </summary>
        /// <param name="Path">Path to symlink</param>
        /// <param name="Target">Target path</param>
        /// <param name="User">Owner user</param>
        /// <param name="Group">Owner group</param>
        /// <param name="Mode">Access mode</param>
        public void SymLink(string Path, string Target, uint User, uint Group, uint Mode) =>
            AddNestedNode(Path, () => new Builder.Nodes.SymLink(Path, User, Group, Mode, Target, BigEndian));
    }
}
