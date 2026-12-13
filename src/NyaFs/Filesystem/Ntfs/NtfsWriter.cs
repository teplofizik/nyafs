using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Items;
using NyaFs.Filesystem.Universal.Types;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Fs.Writer;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using FsFile = NyaFs.Filesystem.Universal.Items.File;

namespace NyaFs.Filesystem.Ntfs
{
    /// <summary>
    /// Builds a fresh, minimal NTFS 3.1 volume (the "first clean snapshot"):
    /// 4 KiB clusters, 512-byte sectors, 1024-byte MFT records, standard
    /// directory indexes, clean $Volume and an all-0xFF $LogFile. No USN
    /// journal, no reparse points, no compression/encryption.
    /// </summary>
    public sealed class NtfsWriter : Writer
    {
        private const int SectorSize = 512;
        private const int ClusterSize = 4096;
        private const int MftRecordSize = 1024;
        private const int IndexRecordSize = 4096;
        private const int BootClusters = 2;
        private const int MftBitmapLcn = 2;
        private const int MftLcn = 4;
        private const int LogFileClusters = 512;
        private const int UpCaseClusters = 32;
        private const int SecureSdsClusters = 65;
        private const int SecureSdsSize = 262396;
        private const uint SecurityId = 0x100;
        private const long MinimumImageSize = 16L << 20;
        private const int RootRecord = 5;

        private const uint AttrStandardInformation = 0x10;
        private const uint AttrFileName = 0x30;
        private const uint AttrVolumeName = 0x60;
        private const uint AttrVolumeInformation = 0x70;
        private const uint AttrData = 0x80;
        private const uint AttrIndexRoot = 0x90;
        private const uint AttrIndexAllocation = 0xA0;
        private const uint AttrBitmap = 0xB0;

        private const uint FileAttributeHidden = 0x2;
        private const uint FileAttributeSystem = 0x4;
        private const uint FileAttributeArchive = 0x20;
        private const uint FileAttributeDirectory = 0x10000000;
        private const uint FileAttributeSparse = 0x8000;

        private sealed class Run
        {
            public ulong Vcn;
            public ulong Lcn;
            public ulong Length;
            public bool Sparse;
        }

        private sealed class IndexItem
        {
            public string Name;
            public ulong Ref;
            public byte[] Key;
        }

        private sealed class IndexBlock
        {
            public ulong Vcn;
            public byte[] Data;
            public byte[] FirstKey;
            public bool IsNode;
        }

        private sealed class Node
        {
            public string Name;
            public bool IsDir;
            public bool System;
            public bool Placeholder;
            public Node Parent;
            public readonly List<Node> Children = new();
            public byte[] Content;
            public int Record;
            public ushort Sequence = 1;
            public ushort Links = 1;
            public uint SiAttributes;
            public uint FnAttributes;
            public bool HasFileName = true;
            public DateTime Created;
            public DateTime Modified;

            /// <summary>First name of an inode; set on every later name that hard links to it.</summary>
            public Node HardlinkTarget;

            /// <summary>Later names of this inode (empty when the record has a single name).</summary>
            public readonly List<Node> LinkNames = new();

            public bool DataResident;
            public bool HasDataAttribute = true;
            public List<Run> DataRuns;
            public ulong DataSize;
            public ulong AllocatedSize;
            public ulong InitializedSize;

            public bool HasIndex;
            public byte[] RootIndexValue;
            public byte[] IndexBitmapValue;
            public List<Run> IndexRuns;
            public int IndexBlockCount;
            public List<IndexBlock> IndexBlocks;

            public ulong Ref => ((ulong)Sequence << 48) | (uint)Record;
        }

        private readonly long VolumeBytes;
        private readonly string Label;

        private byte[] FsData;

        private readonly List<Node> UserNodes = new();
        private Node UserRoot;

        private int TotalClusters;
        private int MftRecords;
        private int MftClusters;
        private int MftBitmapBytes;
        private int BitmapBytes;
        private int BitmapClusters;
        private ulong NextFree;
        private int MftMirrorLcn;
        private int LogFileLcn;
        private int AttrDefLcn;
        private int BitmapLcn;
        private int SecureSdsLcn;
        private int UpCaseLcn;
        private ulong VolumeSerial;

        private byte[] AttrDef;
        private byte[] UpCase;
        private byte[] SecureSds;
        private byte[] SecureSii;
        private byte[] SecureSdh;
        private ushort[] UpCaseTable;

        private Node[] Records;

        public NtfsWriter(long VolumeBytes, string Label = null)
        {
            this.VolumeBytes = VolumeBytes;
            this.Label = Label ?? "";
        }

        public override bool HasRawStreamData => FsData != null;
        public override byte[] RawStream => FsData;

        public static long ImageSize(LinuxFilesystem Fs)
        {
            if (Fs.FsSize > 0)
                return (Fs.FsSize / ClusterSize) * ClusterSize;

            long Content = 0;
            Iterate(Fs, N => Content += N.Content?.LongLength ?? 0);
            long Size = Content + (8L << 20);
            if (Size < MinimumImageSize)
                Size = MinimumImageSize;
            return (Size + (1L << 20) - 1) & ~((1L << 20) - 1);
        }

        private static void Iterate(LinuxFilesystem Fs, Action<Node> Callback)
        {
            foreach (var Item in Fs.Fs.Root.Items)
                IterateItem(Item, Callback);
        }

        private static void IterateItem(FilesystemItem Item, Action<Node> Callback)
        {
            if (Item is Dir Dir)
            {
                foreach (var Child in Dir.Items)
                    IterateItem(Child, Callback);
            }
            else if (Item is FsFile File)
                Callback(new Node { Content = File.Content });
        }

        public override bool CheckFilesystem(LinuxFilesystem Fs)
        {
            if ((Fs == null) || (Fs.Fs?.Root == null))
                return false;

            if (!TryCollect(Fs, out _, out string Error))
            {
                Log.Error(0, Error);
                return false;
            }
            if (VolumeBytes <= 0)
            {
                Log.Error(0, "NTFS image size must be positive");
                return false;
            }
            if (VolumeBytes > int.MaxValue - ClusterSize)
            {
                Log.Error(0, "NTFS images larger than 2 GiB are not supported");
                return false;
            }
            if (VolumeBytes < (4L << 20))
            {
                Log.Error(0, "NTFS image is too small");
                return false;
            }
            if (Encoding.UTF8.GetByteCount(Label) > 128)
            {
                Log.Error(0, "NTFS label is longer than 128 bytes");
                return false;
            }
            return true;
        }

        private bool TryCollect(LinuxFilesystem Fs, out Node Root, out string Error)
        {
            Root = new Node
            {
                Name = "",
                IsDir = true,
                System = true,
                Record = RootRecord,
                Sequence = RootRecord,
                SiAttributes = FileAttributeHidden | FileAttributeSystem | FileAttributeArchive,
                FnAttributes = FileAttributeDirectory | FileAttributeHidden |
                    FileAttributeSystem | FileAttributeArchive,
                Created = Fs.Fs.Root.Created,
                Modified = Fs.Fs.Root.Modified
            };
            UserRoot = Root;
            UserNodes.Clear();
            UserNodes.Add(Root);
            Error = null;
            if (!CollectDir(Fs.Fs.Root, Root, new Dictionary<ulong, Node>(), ref Error))
                return false;

            // Every name of one inode is a FILE_NAME attribute of the same 1 KiB MFT record.
            // NTFS would need an ATTRIBUTE_LIST beyond that, which the writer does not build.
            foreach (var Item in UserNodes)
            {
                if (Item.LinkNames.Count == 0)
                    continue;

                int NameBytes = Align8(0x18 + 0x42 + 2 * Item.Name.Length);
                foreach (var Link in Item.LinkNames)
                    NameBytes += Align8(0x18 + 0x42 + 2 * Link.Name.Length);

                // Mirror BuildFileData: resident DATA when it fits, otherwise one run.
                int DataBytes = Align8(0x18 + (Item.Content?.Length ?? 0));
                if ((0x38 + 96 + NameBytes + DataBytes + 8) > MftRecordSize)
                    DataBytes = 0x50;

                if ((0x38 + 96 + NameBytes + DataBytes + 8) > MftRecordSize)
                {
                    Error = "NTFS: too many hard links for one MFT record: " + Item.Name;
                    return false;
                }
            }

            return true;
        }

        private bool CollectDir(Dir Dir, Node Parent, Dictionary<ulong, Node> Hardlinks,
            ref string Error)
        {
            var Names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var Item in Dir.Items)
            {
                string Name = Item.ShortFilename;
                if ((Name.Length == 0) || (Name == ".") || (Name == ".."))
                {
                    Error = "NTFS entries must have a non-empty name";
                    return false;
                }
                if (Name.Length > 255)
                {
                    Error = "NTFS name is longer than 255 characters: " + Name;
                    return false;
                }
                if (!Names.Add(Name))
                {
                    Error = "NTFS duplicate name: " + Name;
                    return false;
                }

                // A directory is a single MFT record with one parent: NTFS cannot hard link it.
                if ((Item.ItemType == FilesystemItemType.Directory) && Item.HardlinkId.HasValue)
                {
                    Error = "NTFS hard links of directories are not supported: " + Name;
                    return false;
                }

                Node Target = null;
                if (Item.HardlinkId.HasValue &&
                    Hardlinks.TryGetValue(Item.HardlinkId.Value, out Node First))
                {
                    // A link may only repeat a name of a file from the same tree; an item of an
                    // other type carrying the same identity is a cross-format target.
                    if (First.IsDir || (Item.ItemType != FilesystemItemType.File))
                    {
                        Error = "NTFS hard link target has a different type: " + Name;
                        return false;
                    }

                    Target = First;
                }

                var Node = new Node
                {
                    Name = Name,
                    Parent = Parent,
                    SiAttributes = FileAttributeArchive,
                    FnAttributes = FileAttributeArchive,
                    Created = Item.Created,
                    Modified = Item.Modified
                };

                if (Target != null)
                {
                    // An extra directory entry for an already allocated MFT record: no new
                    // record, no second copy of the content and no data runs.
                    Node.HardlinkTarget = Target;
                    Parent.Children.Add(Node);
                    Target.LinkNames.Add(Node);
                    continue;
                }

                switch (Item.ItemType)
                {
                    case FilesystemItemType.Directory:
                        Node.IsDir = true;
                        Node.SiAttributes = FileAttributeDirectory;
                        Node.FnAttributes = FileAttributeDirectory;
                        Parent.Children.Add(Node);
                        if (!CollectDir((Dir)Item, Node, Hardlinks, ref Error))
                            return false;
                        break;

                    case FilesystemItemType.File:
                    case FilesystemItemType.HardLink:
                        Node.Content = (Item as FsFile)?.Content ?? Array.Empty<byte>();
                        Parent.Children.Add(Node);
                        if (Item.HardlinkId.HasValue)
                            Hardlinks[Item.HardlinkId.Value] = Node;
                        break;

                    default:
                        Error = $"NTFS writer has no entry for {Item.ItemType} ({Name})";
                        return false;
                }

                UserNodes.Add(Node);
            }
            return true;
        }

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (!TryCollect(Fs, out _, out string Error))
                throw new InvalidOperationException(Error);

            long Total = VolumeBytes;
            for (int Attempt = 0; Attempt < 8; Attempt++)
            {
                try
                {
                    FsData = Build(Total);
                    return;
                }
                catch (NoSpaceException E)
                {
                    if (Fs.FsSize > 0)
                        throw new InvalidOperationException(E.Message);
                    Total *= 2;
                }
            }
            throw new InvalidOperationException("NTFS image is too small for the requested files");
        }

        private sealed class NoSpaceException : Exception
        {
            public NoSpaceException(string Message) : base(Message) { }
        }

        private byte[] Build(long Total)
        {
            Total = (Total / ClusterSize) * ClusterSize;
            if ((Total < (4L << 20)) || (Total > int.MaxValue - ClusterSize))
                throw new NoSpaceException("NTFS image is too small or too large");

            TotalClusters = (int)(Total / ClusterSize);
            if (TotalClusters < 64)
                throw new NoSpaceException("NTFS image is too small");

            LoadResources();

            int NextRecord = 16;
            foreach (var Node in UserNodes)
            {
                if (Node == UserRoot)
                    continue;
                Node.Record = NextRecord;
                Node.Sequence = (ushort)NextRecord;
                NextRecord++;
            }
            if (NextRecord > 0xFFFF)
                throw new NoSpaceException("NTFS: too many files");

            MftRecords = NextRecord;
            MftClusters = (MftRecords * MftRecordSize + ClusterSize - 1) / ClusterSize;
            MftBitmapBytes = (MftRecords + 7) / 8;
            BitmapBytes = (TotalClusters + 7) / 8;
            BitmapClusters = (BitmapBytes + ClusterSize - 1) / ClusterSize;
            if (MftBitmapBytes > ClusterSize)
                throw new NoSpaceException("NTFS: MFT bitmap does not fit a cluster");

            ulong Next = (ulong)(MftLcn + MftClusters);
            MftMirrorLcn = (int)Next++;
            LogFileLcn = (int)Next; Next += LogFileClusters;
            AttrDefLcn = (int)Next++;
            BitmapLcn = (int)Next; Next += (ulong)BitmapClusters;
            SecureSdsLcn = (int)Next; Next += SecureSdsClusters;
            UpCaseLcn = (int)Next; Next += UpCaseClusters;
            NextFree = Next;

            if (NextFree + 8 >= (ulong)TotalClusters)
                throw new NoSpaceException("NTFS image is too small for metadata");

            Records = new Node[MftRecords];
            BuildSystemNodes();
            foreach (var Node in UserNodes)
                Records[Node.Record] = Node;

            foreach (var Node in UserNodes)
                if (!Node.IsDir)
                {
                    BuildFileData(Node);

                    // The record header keeps the number of names pointing at the record.
                    if (Node.LinkNames.Count > 0)
                        Node.Links = (ushort)(1 + Node.LinkNames.Count);
                }

            BuildDirectoryIndex(UserRoot);
            foreach (var Node in UserNodes)
                if ((Node != UserRoot) && Node.IsDir)
                    BuildDirectoryIndex(Node);

            VolumeSerial = NewSerial();
            var Boot = BuildBootSector();
            var Image = new byte[Total];
            Array.Copy(Boot, 0, Image, 0, SectorSize);

            var Mft = new byte[MftClusters * ClusterSize];
            for (int I = 0; I < MftRecords; I++)
            {
                if (Records[I] == null)
                    throw new InvalidOperationException("NTFS: missing MFT record " + I);
                var Data = BuildRecord(Records[I]);
                Array.Copy(Data, 0, Mft, I * MftRecordSize, Data.Length);
            }
            Array.Copy(Mft, 0, Image, (long)MftLcn * ClusterSize, Mft.Length);
            Array.Copy(Mft, 0, Image, (long)MftMirrorLcn * ClusterSize, 4 * MftRecordSize);

            for (int I = 0; I < LogFileClusters * ClusterSize; I++)
                Image[(long)LogFileLcn * ClusterSize + I] = 0xFF;

            Array.Copy(AttrDef, 0, Image, (long)AttrDefLcn * ClusterSize, AttrDef.Length);
            Array.Copy(SecureSds, 0, Image, (long)SecureSdsLcn * ClusterSize, SecureSds.Length);
            Array.Copy(UpCase, 0, Image, (long)UpCaseLcn * ClusterSize, UpCase.Length);

            var MftBitmap = new byte[MftBitmapBytes];
            for (int I = 0; I < MftRecords; I++)
                MftBitmap[I >> 3] |= (byte)(1 << (I & 7));
            Array.Copy(MftBitmap, 0, Image, (long)MftBitmapLcn * ClusterSize,
                MftBitmap.Length);

            foreach (var Node in UserNodes)
                if (Node.IsDir && (Node.IndexBlocks != null))
                    WriteIndexBlocks(Image, Node);

            foreach (var Node in UserNodes)
            {
                if (Node.IsDir || (Node.Content == null) || Node.DataResident ||
                    (Node.DataRuns == null) || (Node.DataRuns.Count == 0))
                    continue;
                Array.Copy(Node.Content, 0, Image,
                    (long)Node.DataRuns[0].Lcn * ClusterSize, Node.Content.Length);
            }

            var Bitmap = BuildClusterBitmap();
            Array.Copy(Bitmap, 0, Image, (long)BitmapLcn * ClusterSize, Bitmap.Length);

            Array.Copy(Boot, 0, Image, Image.LongLength - SectorSize, SectorSize);
            return Image;
        }

        private void BuildFileData(Node Node)
        {
            byte[] Content = Node.Content ?? Array.Empty<byte>();
            Node.DataSize = (ulong)Content.Length;

            // Every name of the inode contributes one more FILE_NAME attribute to this record.
            int FnLength = Align8(0x18 + 0x42 + 2 * Node.Name.Length);
            foreach (var Link in Node.LinkNames)
                FnLength += Align8(0x18 + 0x42 + 2 * Link.Name.Length);

            int ResidentLength = Align8(0x18 + Content.Length);
            bool Fits = 0x38 + 96 + FnLength + ResidentLength + 8 <= MftRecordSize;
            if (!Fits && (0x38 + 96 + FnLength + 0x50 + 8 > MftRecordSize))
                throw new InvalidOperationException(
                    "NTFS: too many hard links for one MFT record: " + Node.Name);

            if ((Content.Length == 0) || Fits)
            {
                Node.DataResident = true;
                Node.AllocatedSize = Align8((ulong)Content.Length);
                Node.InitializedSize = Node.DataSize;
                return;
            }

            Node.DataResident = false;
            int Clusters = (Content.Length + ClusterSize - 1) / ClusterSize;
            if (NextFree + (ulong)Clusters >= (ulong)TotalClusters)
                throw new NoSpaceException("NTFS image is too small for the requested files");
            Node.DataRuns = new List<Run>
            {
                new() { Vcn = 0, Lcn = NextFree, Length = (ulong)Clusters }
            };
            NextFree += (ulong)Clusters;
            Node.AllocatedSize = (ulong)Clusters * ClusterSize;
            Node.InitializedSize = Node.DataSize;
        }

        private void BuildDirectoryIndex(Node Dir)
        {
            var Items = new List<IndexItem>();
            if (Dir == UserRoot)
            {
                for (int I = 0; I <= 11; I++)
                {
                    if ((I == RootRecord) || (Records[I] == null))
                        continue;
                    Items.Add(ItemFor(Dir, Records[I]));
                }
                Items.Add(new IndexItem
                {
                    Name = ".",
                    Ref = Dir.Ref,
                    Key = BuildFileName(Dir.Ref, ".", 0, 0, Dir.FnAttributes,
                        NodeFileTime(Dir, true), NodeFileTime(Dir, false))
                });
            }
            foreach (var Child in Dir.Children)
                Items.Add(ItemFor(Dir, Child));

            Items.Sort((A, B) => CompareNames(A.Name, B.Name));

            var AllBlocks = new List<IndexBlock>();
            var Level = new List<IndexBlock>();
            var Separators = new List<IndexItem>();
            var Current = new List<IndexItem>();
            int Used = 0;
            const int LeafCapacity = IndexRecordSize - 0x18 - 0x10 - 0x28;
            foreach (var Item in Items)
            {
                int Size = Align8(16 + Item.Key.Length);
                if ((Current.Count > 0) && (Used + Size > LeafCapacity))
                {
                    var Leaf = BuildLeaf(Current);
                    Leaf.Vcn = (ulong)AllBlocks.Count;
                    AllBlocks.Add(Leaf);
                    Level.Add(Leaf);
                    Separators.Add(Item);
                    Current = new List<IndexItem>();
                    Used = 0;
                    continue;
                }
                Current.Add(Item);
                Used += Size;
            }
            {
                var Leaf = BuildLeaf(Current);
                Leaf.Vcn = (ulong)AllBlocks.Count;
                AllBlocks.Add(Leaf);
                Level.Add(Leaf);
            }

            const int NodeCapacity = IndexRecordSize - 0x18 - 0x18 - 0x28;
            int Guard = 0;
            while (Level.Count > 1)
            {
                if (Guard++ > 32)
                    throw new NoSpaceException("NTFS: directory index is too large");

                var Parents = new List<IndexBlock>();
                var NextSeparators = new List<IndexItem>();
                int Pos = 0;
                while (Pos < Level.Count)
                {
                    int ChunkStart = Pos;
                    int Size = 0x18;
                    Pos++;
                    while (Pos < Level.Count)
                    {
                        int EntrySize = Align8(16 + Separators[Pos - 1].Key.Length + 8);
                        if (Size + EntrySize > NodeCapacity)
                            break;
                        Size += EntrySize;
                        Pos++;
                    }

                    var Data = new MemoryStream();
                    for (int I = ChunkStart; I < Pos - 1; I++)
                    {
                        var Entry = BuildIndexEntry(Separators[I].Ref, Separators[I].Key,
                            Level[I].Vcn, false);
                        Data.Write(Entry, 0, Entry.Length);
                    }
                    var EndEntry = BuildIndexEntry(0, null, Level[Pos - 1].Vcn, true);
                    Data.Write(EndEntry, 0, EndEntry.Length);
                    var Parent = new IndexBlock
                    {
                        Data = Data.ToArray(),
                        FirstKey = Level[ChunkStart].FirstKey,
                        IsNode = true
                    };
                    Parent.Vcn = (ulong)AllBlocks.Count;
                    AllBlocks.Add(Parent);
                    Parents.Add(Parent);
                    if (Pos < Level.Count)
                        NextSeparators.Add(Separators[Pos - 1]);
                }

                Level = Parents;
                Separators = NextSeparators;
            }

            int Count = AllBlocks.Count;
            if (NextFree + (ulong)Count >= (ulong)TotalClusters)
                throw new NoSpaceException("NTFS image is too small for directory indexes");

            Dir.IndexRuns = new List<Run>
            {
                new() { Vcn = 0, Lcn = NextFree, Length = (ulong)Count }
            };
            Dir.IndexBlockCount = Count;
            NextFree += (ulong)Count;

            var Bitmap = new byte[(Count + 7) / 8];
            for (int I = 0; I < Count; I++)
                Bitmap[I >> 3] |= (byte)(1 << (I & 7));
            Dir.IndexBitmapValue = Bitmap;

            Dir.IndexBlocks = AllBlocks;
            Dir.RootIndexValue = BuildRootIndexValue(Level[0].Vcn);
            Dir.HasIndex = true;
        }

        private IndexBlock BuildLeaf(List<IndexItem> Items)
        {
            var Data = new MemoryStream();
            foreach (var Item in Items)
            {
                var Entry = BuildIndexEntry(Item.Ref, Item.Key, null, false);
                Data.Write(Entry, 0, Entry.Length);
            }
            var End = BuildIndexEntry(0, null, null, true);
            Data.Write(End, 0, End.Length);
            return new IndexBlock
            {
                Data = Data.ToArray(),
                FirstKey = Items.Count > 0 ? Items[0].Key : null,
                IsNode = false
            };
        }

        private IndexItem ItemFor(Node Dir, Node Child)
        {
            // A hard linked name points at the record, sizes and attributes of the first name.
            var Target = Child.HardlinkTarget ?? Child;
            bool NoUnnamedData = (Target.Record == 8) || (Target.Record == 9);
            return new IndexItem
            {
                Name = Child.Name,
                Ref = Target.Ref,
                Key = BuildFileName(Dir.Ref, Child.Name,
                    NoUnnamedData ? 0 : Target.AllocatedSize,
                    (Target.IsDir || NoUnnamedData) ? 0 : Target.DataSize, Target.FnAttributes,
                    NodeFileTime(Target, true), NodeFileTime(Target, false))
            };
        }

        private IndexBlock Leaf(List<IndexItem> Items)
        {
            var Data = new MemoryStream();
            foreach (var Item in Items)
            {
                var Entry = BuildIndexEntry(Item.Ref, Item.Key, null, false);
                Data.Write(Entry, 0, Entry.Length);
            }
            var End = BuildIndexEntry(0, null, null, true);
            Data.Write(End, 0, End.Length);
            return new IndexBlock
            {
                Data = Data.ToArray(),
                FirstKey = Items.Count > 0 ? Items[0].Key : null,
                IsNode = false
            };
        }

        private List<IndexBlock> BuildParents(List<IndexBlock> Blocks, int Start, int End)
        {
            var Result = new List<IndexBlock>();
            int Pos = Start;
            const int Capacity = IndexRecordSize - 0x18 - 0x10 - 0x28;
            while (Pos < End)
            {
                int ChunkStart = Pos;
                int Used = 0x18; // END entry with a child
                Pos++;            // first child always fits
                while (Pos < End)
                {
                    int Size = Align8(16 + Blocks[Pos].FirstKey.Length + 8);
                    if (Used + Size > Capacity)
                        break;
                    Used += Size;
                    Pos++;
                }

                int Count = Pos - ChunkStart;
                if (Count < 1)
                    throw new NoSpaceException("NTFS: cannot split directory index");
                if ((Count == 1) && ((End - ChunkStart) > 1))
                    throw new NoSpaceException("NTFS: directory index entry is too large");

                var Data = new MemoryStream();
                for (int I = ChunkStart; I < Pos - 1; I++)
                {
                    var Entry = BuildIndexEntry(0, Blocks[I + 1].FirstKey,
                        Blocks[I].Vcn, false);
                    Data.Write(Entry, 0, Entry.Length);
                }
                var EndEntry = BuildIndexEntry(0, null, Blocks[Pos - 1].Vcn, true);
                Data.Write(EndEntry, 0, EndEntry.Length);
                Result.Add(new IndexBlock
                {
                    Data = Data.ToArray(),
                    FirstKey = Blocks[ChunkStart].FirstKey,
                    IsNode = true
                });
            }
            return Result;
        }

        private void WriteIndexBlocks(byte[] Image, Node Dir)
        {
            ulong Lcn = Dir.IndexRuns[0].Lcn;
            foreach (var Block in Dir.IndexBlocks)
            {
                var Data = new byte[IndexRecordSize];
                Encoding.ASCII.GetBytes("INDX").CopyTo(Data, 0);
                WriteU16(Data, 4, 0x28);
                WriteU16(Data, 6, (ushort)(IndexRecordSize / SectorSize + 1));
                WriteU64(Data, 0x08, 0);
                WriteU64(Data, 0x10, Block.Vcn);
                WriteU32(Data, 0x18, 0x28);
                WriteU32(Data, 0x1C, (uint)(0x28 + Block.Data.Length));
                WriteU32(Data, 0x20, (uint)(IndexRecordSize - 0x18));
                Data[0x24] = (byte)(Block.IsNode ? 1 : 0);
                Array.Copy(Block.Data, 0, Data, 0x40, Block.Data.Length);
                ApplyFixup(Data, 0x28, IndexRecordSize / SectorSize);
                Array.Copy(Data, 0, Image, (long)(Lcn + Block.Vcn) * ClusterSize,
                    IndexRecordSize);
            }
        }

        private byte[] BuildRootIndexValue(ulong TopVcn)
        {
            var Value = new byte[0x38];
            WriteU32(Value, 0x00, AttrFileName);
            WriteU32(Value, 0x04, 1);
            WriteU32(Value, 0x08, IndexRecordSize);
            Value[0x0C] = 1;
            WriteU32(Value, 0x10, 0x10);
            WriteU32(Value, 0x14, 0x28);
            WriteU32(Value, 0x18, 0x28);
            Value[0x1C] = 1;
            var Entry = BuildIndexEntry(0, null, TopVcn, true);
            Array.Copy(Entry, 0, Value, 0x20, Entry.Length);
            return Value;
        }

        private byte[] BuildEmptyIndexRoot()
        {
            var Value = new byte[0x30];
            WriteU32(Value, 0x00, AttrFileName);
            WriteU32(Value, 0x04, 1);
            WriteU32(Value, 0x08, IndexRecordSize);
            Value[0x0C] = 1;
            WriteU32(Value, 0x10, 0x10);
            WriteU32(Value, 0x14, 0x20);
            WriteU32(Value, 0x18, 0x20);
            Value[0x1C] = 0;
            var End = BuildIndexEntry(0, null, null, true);
            Array.Copy(End, 0, Value, 0x20, End.Length);
            return Value;
        }

        private byte[] BuildIndexEntry(ulong Reference, byte[] Key, ulong? Child, bool Last)
        {
            int KeyLen = Key?.Length ?? 0;
            int Length = Align8(16 + KeyLen + (Child.HasValue ? 8 : 0));
            var Result = new byte[Length];
            WriteU64(Result, 0x00, Reference);
            WriteU16(Result, 0x08, (ushort)Length);
            WriteU16(Result, 0x0A, (ushort)KeyLen);
            ushort Flags = 0;
            if (Child.HasValue) Flags |= 0x1;
            if (Last) Flags |= 0x2;
            WriteU16(Result, 0x0C, Flags);
            if (KeyLen > 0)
                Array.Copy(Key, 0, Result, 0x10, KeyLen);
            if (Child.HasValue)
                WriteU64(Result, Length - 8, Child.Value);
            return Result;
        }

        private byte[] BuildFileName(ulong ParentRef, string Name, ulong Alloc, ulong Real,
            uint Attributes, long Created = -1, long Modified = -1)
        {
            if (Created < 0) Created = DateTime.UtcNow.ToFileTimeUtc();
            if (Modified < 0) Modified = Created;
            var Result = new byte[0x42 + Name.Length * 2];
            WriteU64(Result, 0x00, ParentRef);
            WriteU64(Result, 0x08, (ulong)Created);
            WriteU64(Result, 0x10, (ulong)Modified);
            WriteU64(Result, 0x18, (ulong)Modified);
            WriteU64(Result, 0x20, (ulong)Modified);
            WriteU64(Result, 0x28, Alloc);
            WriteU64(Result, 0x30, Real);
            WriteU32(Result, 0x38, Attributes);
            WriteU32(Result, 0x3C, 0);
            Result[0x40] = (byte)Name.Length;
            Result[0x41] = 3;
            Encoding.Unicode.GetBytes(Name).CopyTo(Result, 0x42);
            return Result;
        }

        private void BuildSystemNodes()
        {
            ulong UpCaseBytes = (ulong)UpCaseClusters * ClusterSize;
            ulong BadSize = (ulong)TotalClusters * ClusterSize;

            var Mft = NewSystem(0, "$MFT", 1, FileAttributeHidden | FileAttributeSystem,
                (ulong)MftClusters * ClusterSize, (ulong)MftRecords * MftRecordSize);
            Mft.DataRuns = MakeRun(MftLcn, MftClusters);
            Records[0] = Mft;

            var MftMirr = NewSystem(1, "$MFTMirr", 1,
                FileAttributeHidden | FileAttributeSystem, 4096, 4096);
            MftMirr.DataRuns = MakeRun(MftMirrorLcn, 1);
            Records[1] = MftMirr;

            var Log = NewSystem(2, "$LogFile", 2, FileAttributeHidden | FileAttributeSystem,
                LogFileClusters * ClusterSize, LogFileClusters * ClusterSize);
            Log.DataRuns = MakeRun(LogFileLcn, LogFileClusters);
            Records[2] = Log;

            var Volume = NewSystem(3, "$Volume", 3, FileAttributeHidden | FileAttributeSystem,
                0, 0);
            Volume.HasDataAttribute = false;
            Records[3] = Volume;

            var Def = NewSystem(4, "$AttrDef", 4, FileAttributeHidden | FileAttributeSystem,
                4096, 2560);
            Def.DataRuns = MakeRun(AttrDefLcn, 1);
            Records[4] = Def;

            Records[RootRecord] = UserRoot;

            var BitmapNode = NewSystem(6, "$Bitmap", 6,
                FileAttributeHidden | FileAttributeSystem,
                (ulong)BitmapClusters * ClusterSize, (ulong)BitmapBytes);
            BitmapNode.DataRuns = MakeRun(BitmapLcn, BitmapClusters);
            Records[6] = BitmapNode;

            var Boot = NewSystem(7, "$Boot", 7, FileAttributeHidden | FileAttributeSystem,
                8192, 8192);
            Boot.DataRuns = MakeRun(0, BootClusters);
            Records[7] = Boot;

            var Bad = NewSystem(8, "$BadClus", 8, FileAttributeHidden | FileAttributeSystem,
                BadSize, BadSize);
            Bad.HasDataAttribute = false;
            Bad.DataRuns = new List<Run>
            {
                new() { Vcn = 0, Lcn = 0, Length = (ulong)TotalClusters, Sparse = true }
            };
            Records[8] = Bad;

            var Secure = NewSystem(9, "$Secure", 9,
                FileAttributeHidden | FileAttributeSystem, 0, 0);
            Secure.SiAttributes = FileAttributeSystem | 0x20000000;
            Secure.FnAttributes = FileAttributeSystem | 0x20000000;
            Secure.HasDataAttribute = false;
            Secure.DataRuns = MakeRun(SecureSdsLcn, SecureSdsClusters);
            Secure.AllocatedSize = (ulong)SecureSdsClusters * ClusterSize;
            Secure.DataSize = SecureSdsSize;
            Secure.InitializedSize = SecureSdsSize;
            Records[9] = Secure;

            var Up = NewSystem(10, "$UpCase", 10, FileAttributeHidden | FileAttributeSystem,
                UpCaseBytes, UpCaseBytes);
            Up.DataRuns = MakeRun(UpCaseLcn, UpCaseClusters);
            Records[10] = Up;

            var Extend = NewSystem(11, "$Extend", 11,
                FileAttributeHidden | FileAttributeSystem, 0, 0);
            Extend.IsDir = true;
            Extend.FnAttributes = FileAttributeDirectory | FileAttributeHidden |
                FileAttributeSystem;
            Extend.HasDataAttribute = false;
            Extend.HasIndex = true;
            Extend.RootIndexValue = BuildEmptyIndexRoot();
            Records[11] = Extend;

            for (int I = 12; I <= 15; I++)
            {
                var Placeholder = NewSystem(I, null, (ushort)I,
                    FileAttributeHidden | FileAttributeSystem, 0, 0);
                Placeholder.Placeholder = true;
                Placeholder.Links = 0;
                Placeholder.HasFileName = false;
                Placeholder.DataResident = true;
                Records[I] = Placeholder;
            }
        }

        private static List<Run> MakeRun(int Lcn, int Clusters) =>
            new() { new() { Vcn = 0, Lcn = (ulong)Lcn, Length = (ulong)Clusters } };

        private Node NewSystem(int Record, string Name, ushort Sequence, uint Attributes,
            ulong Allocated, ulong Size)
        {
            return new Node
            {
                Name = Name,
                System = true,
                Record = Record,
                Sequence = Sequence,
                SiAttributes = Attributes,
                FnAttributes = Attributes,
                AllocatedSize = Allocated,
                DataSize = Size,
                InitializedSize = Size
            };
        }

        private byte[] BuildRecord(Node Node)
        {
            var Attributes = new List<byte[]>();
            long Now = DateTime.UtcNow.ToFileTimeUtc();
            long Created = HasTime(Node.Created) ? ToFileTime(Node.Created) : Now;
            long Modified = HasTime(Node.Modified) ? ToFileTime(Node.Modified) : Now;
            Attributes.Add(Resident(AttrStandardInformation, null,
                StandardInformationValue(Created, Modified, Node.SiAttributes)));
            if (Node.HasFileName)
            {
                string FnName = Node.Record == RootRecord ? "." : Node.Name;
                ulong ParentRef = Node.Record == RootRecord ? Node.Ref :
                    (Node.System ? UserRoot.Ref : (Node.Parent?.Ref ?? Node.Ref));
                Attributes.Add(Resident(AttrFileName, null,
                    BuildFileName(ParentRef, FnName,
                        Node.AllocatedSize, Node.IsDir ? 0 : Node.DataSize,
                        Node.FnAttributes, Created, Modified)));

                // Hard links: one FILE_NAME attribute per extra parent/name pair, all inside the
                // same record. The record's timestamps and data stay those of the first name.
                foreach (var Link in Node.LinkNames)
                {
                    var LinkParent = Link.Parent?.Ref ?? ParentRef;
                    Attributes.Add(Resident(AttrFileName, null,
                        BuildFileName(LinkParent, Link.Name,
                            Node.AllocatedSize, Node.DataSize,
                            Node.FnAttributes, Created, Modified)));
                }
            }

            if (Node.Placeholder)
            {
                Attributes.Add(Resident(AttrData, null, Array.Empty<byte>()));
                return Assemble(Node, Attributes, 0x1);
            }

            switch (Node.Record)
            {
                case 0:
                    Attributes.Add(NonResident(AttrData, null, Node.DataSize,
                        Node.AllocatedSize, Node.InitializedSize, Node.DataRuns));
                    Attributes.Add(NonResident(AttrBitmap, null, (ulong)MftBitmapBytes,
                        4096, (ulong)MftBitmapBytes,
                        MakeRun(MftBitmapLcn, 1)));
                    break;

                case 1:
                case 2:
                case 4:
                case 6:
                case 7:
                case 10:
                    Attributes.Add(NonResident(AttrData, null, Node.DataSize,
                        Node.AllocatedSize, Node.InitializedSize, Node.DataRuns));
                    if (Node.Record == 10)
                    {
                        var Info = new byte[32];
                        WriteU64(Info, 0, 0x20000);
                        WriteU64(Info, 8, 0xdadc7e776b1b690cUL);
                        Attributes.Add(Resident(AttrData, "$Info", Info));
                    }
                    break;

                case 3:
                    Attributes.Add(Resident(AttrVolumeName, null,
                        Encoding.Unicode.GetBytes(Label)));
                    {
                        var Info = new byte[12];
                        Info[8] = 3;
                        Info[9] = 1;
                        Attributes.Add(Resident(AttrVolumeInformation, null, Info));
                    }
                    Attributes.Add(Resident(AttrData, null, Array.Empty<byte>()));
                    break;

                case 8:
                    Attributes.Add(Resident(AttrData, null, Array.Empty<byte>()));
                    Attributes.Add(NonResidentInternal(AttrData, "$Bad",
                        Node.DataSize, Node.AllocatedSize, 0, Node.DataRuns,
                        FileAttributeSparse));
                    break;

                case 9:
                    Attributes.Add(NonResident(AttrData, "$SDS", SecureSdsSize,
                        (ulong)SecureSdsClusters * ClusterSize, SecureSdsSize,
                        Node.DataRuns));
                    Attributes.Add(Resident(AttrIndexRoot, "$SDH", SecureSdh));
                    Attributes.Add(Resident(AttrIndexRoot, "$SII", SecureSii));
                    break;

                case 11:
                    Attributes.Add(Resident(AttrIndexRoot, "$I30", Node.RootIndexValue));
                    break;

                case RootRecord:
                    Attributes.Add(Resident(AttrIndexRoot, "$I30", Node.RootIndexValue));
                    Attributes.Add(NonResident(AttrIndexAllocation, "$I30",
                        (ulong)Node.IndexBlockCount * IndexRecordSize,
                        (ulong)Node.IndexBlockCount * IndexRecordSize,
                        (ulong)Node.IndexBlockCount * IndexRecordSize,
                        Node.IndexRuns));
                    Attributes.Add(Resident(AttrBitmap, "$I30", Node.IndexBitmapValue));
                    break;

                default:
                    if (Node.IsDir)
                    {
                        Attributes.Add(Resident(AttrIndexRoot, "$I30", Node.RootIndexValue));
                        Attributes.Add(NonResident(AttrIndexAllocation, "$I30",
                            (ulong)Node.IndexBlockCount * IndexRecordSize,
                            (ulong)Node.IndexBlockCount * IndexRecordSize,
                            (ulong)Node.IndexBlockCount * IndexRecordSize,
                            Node.IndexRuns));
                        Attributes.Add(Resident(AttrBitmap, "$I30", Node.IndexBitmapValue));
                    }
                    else if (Node.DataResident)
                        Attributes.Add(Resident(AttrData, null, Node.Content ?? Array.Empty<byte>()));
                    else
                        Attributes.Add(NonResident(AttrData, null, Node.DataSize,
                            Node.AllocatedSize, Node.InitializedSize, Node.DataRuns));
                    break;
            }

            ushort Flags = (ushort)(Node.IsDir ? 0x3 : 0x1);
            if (Node.Record == 9)
                Flags = 0x9;
            return Assemble(Node, Attributes, Flags);
        }

        private static byte[] StandardInformationValue(long Created, long Modified, uint Attributes)
        {
            var Value = new byte[72];
            WriteU64(Value, 0x00, (ulong)Created);
            WriteU64(Value, 0x08, (ulong)Modified);
            WriteU64(Value, 0x10, (ulong)Modified);
            WriteU64(Value, 0x18, (ulong)Modified);
            WriteU32(Value, 0x20, Attributes);
            WriteU32(Value, 0x34, SecurityId);
            return Value;
        }

        private static bool HasTime(DateTime Value) =>
            NyaFs.Filesystem.Universal.Helper.FsHelper.HasTimestamp(Value);

        private static long NodeFileTime(Node N, bool Created)
        {
            var Value = Created ? N.Created : N.Modified;
            return HasTime(Value) ? ToFileTime(Value) : DateTime.UtcNow.ToFileTimeUtc();
        }

        private static long ToFileTime(DateTime Value)
        {
            var Utc = (Value.Kind == DateTimeKind.Unspecified)
                ? DateTime.SpecifyKind(Value, DateTimeKind.Utc)
                : Value.ToUniversalTime();
            return Utc.ToFileTimeUtc();
        }

        private byte[] Resident(uint Type, string Name, byte[] Value)
        {
            byte[] NameBytes = Name == null ? Array.Empty<byte>() : Encoding.Unicode.GetBytes(Name);
            int ValueOffset = 0x18;
            if (NameBytes.Length > 0)
                ValueOffset = Align8(0x18 + NameBytes.Length);
            int Length = Align8(ValueOffset + Value.Length);
            var Attr = new byte[Length];
            WriteU32(Attr, 0x00, Type);
            WriteU32(Attr, 0x04, (uint)Length);
            Attr[0x09] = (byte)(Name?.Length ?? 0);
            WriteU16(Attr, 0x0A, (ushort)(NameBytes.Length > 0 ? 0x18 : 0));
            WriteU32(Attr, 0x10, (uint)Value.Length);
            WriteU16(Attr, 0x14, (ushort)ValueOffset);
            if (NameBytes.Length > 0)
                Array.Copy(NameBytes, 0, Attr, 0x18, NameBytes.Length);
            Array.Copy(Value, 0, Attr, ValueOffset, Value.Length);
            return Attr;
        }

        private byte[] NonResident(uint Type, string Name, ulong DataSize,
            ulong AllocatedSize, ulong InitializedSize, List<Run> Runs)
        {
            return NonResidentInternal(Type, Name, DataSize, AllocatedSize,
                InitializedSize, Runs, 0);
        }

        private byte[] NonResidentInternal(uint Type, string Name, ulong DataSize,
            ulong AllocatedSize, ulong InitializedSize, List<Run> Runs, uint AttrFlags)
        {
            byte[] NameBytes = Name == null ? Array.Empty<byte>() : Encoding.Unicode.GetBytes(Name);
            int RunlistOffset = 0x40;
            if (NameBytes.Length > 0)
                RunlistOffset = Align8(0x40 + NameBytes.Length);
            var Runlist = EncodeRuns(Runs);
            int Length = Align8(RunlistOffset + Runlist.Length);
            var Attr = new byte[Length];
            WriteU32(Attr, 0x00, Type);
            WriteU32(Attr, 0x04, (uint)Length);
            Attr[0x08] = 1;
            Attr[0x09] = (byte)(Name?.Length ?? 0);
            WriteU16(Attr, 0x0A, (ushort)(NameBytes.Length > 0 ? 0x40 : 0));
            WriteU16(Attr, 0x0C, (ushort)AttrFlags);
            WriteU64(Attr, 0x18, Runs.Count == 0 ? 0 :
                Runs[Runs.Count - 1].Vcn + Runs[Runs.Count - 1].Length - 1);
            WriteU16(Attr, 0x20, (ushort)RunlistOffset);
            WriteU64(Attr, 0x28, AllocatedSize);
            WriteU64(Attr, 0x30, DataSize);
            WriteU64(Attr, 0x38, InitializedSize);
            if (NameBytes.Length > 0)
                Array.Copy(NameBytes, 0, Attr, 0x40, NameBytes.Length);
            Array.Copy(Runlist, 0, Attr, RunlistOffset, Runlist.Length);
            return Attr;
        }

        private static byte[] EncodeRuns(List<Run> Runs)
        {
            var Output = new MemoryStream();
            long PreviousLcn = 0;
            foreach (var Run in Runs)
            {
                int LengthBytes = BytesForSigned((long)Run.Length);
                long Delta = Run.Sparse ? 0 : (long)Run.Lcn - PreviousLcn;
                int DeltaBytes = Run.Sparse ? 0 : BytesForSigned(Delta);
                Output.WriteByte((byte)(LengthBytes | (DeltaBytes << 4)));
                for (int I = 0; I < LengthBytes; I++)
                    Output.WriteByte((byte)(Run.Length >> (8 * I)));
                if (!Run.Sparse)
                {
                    for (int I = 0; I < DeltaBytes; I++)
                        Output.WriteByte((byte)(Delta >> (8 * I)));
                    PreviousLcn = (long)Run.Lcn;
                }
            }
            Output.WriteByte(0);
            return Output.ToArray();
        }

        private static int BytesFor(ulong Value)
        {
            int Bytes = 1;
            while ((Value >> (8 * Bytes)) != 0)
                Bytes++;
            return Bytes;
        }

        private static int BytesForSigned(long Value)
        {
            for (int Bytes = 1; Bytes <= 8; Bytes++)
            {
                long Min = -(1L << (Bytes * 8 - 1));
                long Max = (1L << (Bytes * 8 - 1)) - 1;
                if ((Value >= Min) && (Value <= Max))
                    return Bytes;
            }
            return 8;
        }

        private byte[] Assemble(Node Node, List<byte[]> Attributes, ushort Flags)
        {
            var Record = new byte[MftRecordSize];
            Encoding.ASCII.GetBytes("FILE").CopyTo(Record, 0);
            WriteU16(Record, 4, 0x30);
            WriteU16(Record, 6, 3);
            WriteU16(Record, 0x10, Node.Sequence);
            WriteU16(Record, 0x12, Node.Links);
            WriteU16(Record, 0x14, 0x38);
            WriteU16(Record, 0x16, Flags);
            WriteU32(Record, 0x1C, MftRecordSize);
            WriteU16(Record, 0x28, (ushort)(Attributes.Count + 1));
            WriteU32(Record, 0x2C, (uint)Node.Record);

            int Position = 0x38;
            for (int I = 0; I < Attributes.Count; I++)
            {
                if (Position + Attributes[I].Length + 4 > MftRecordSize)
                    throw new NoSpaceException("NTFS MFT record overflow");
                WriteU16(Attributes[I], 0x0E, (ushort)I);
                Array.Copy(Attributes[I], 0, Record, Position, Attributes[I].Length);
                Position += Attributes[I].Length;
            }
            WriteU32(Record, Position, 0xFFFFFFFF);
            Position = (Position + 4 + 7) & ~7;
            WriteU32(Record, 0x18, (uint)Position);
            ApplyFixup(Record, 0x30, 2);
            return Record;
        }

        private static void ApplyFixup(byte[] Data, int UsaOffset, int Sectors)
        {
            ushort Usn = (ushort)(((Data.Length * 17 + UsaOffset) ^ 0x5A5A) & 0xFFFE);
            if (Usn == 0)
                Usn = 1;
            for (int I = 0; I < Sectors; I++)
            {
                int Pos = (I + 1) * SectorSize - 2;
                Data[UsaOffset + 2 + I * 2] = Data[Pos];
                Data[UsaOffset + 2 + I * 2 + 1] = Data[Pos + 1];
                Data[Pos] = (byte)Usn;
                Data[Pos + 1] = (byte)(Usn >> 8);
            }
            WriteU16(Data, UsaOffset, Usn);
        }

        private byte[] BuildClusterBitmap()
        {
            var Bitmap = new byte[BitmapBytes];
            void Mark(ulong Lcn, ulong Count)
            {
                for (ulong I = 0; I < Count; I++)
                {
                    ulong C = Lcn + I;
                    Bitmap[C >> 3] |= (byte)(1 << (int)(C & 7));
                }
            }

            Mark(0, BootClusters);
            Mark(MftBitmapLcn, 1);
            Mark(MftLcn, (ulong)MftClusters);
            Mark((ulong)MftMirrorLcn, 1);
            Mark((ulong)LogFileLcn, LogFileClusters);
            Mark((ulong)AttrDefLcn, 1);
            Mark((ulong)BitmapLcn, (ulong)BitmapClusters);
            Mark((ulong)SecureSdsLcn, SecureSdsClusters);
            Mark((ulong)UpCaseLcn, UpCaseClusters);

            foreach (var Node in UserNodes)
            {
                if ((Node.DataRuns != null) && !Node.DataResident)
                    foreach (var Run in Node.DataRuns)
                        if (!Run.Sparse)
                            Mark(Run.Lcn, Run.Length);
                if (Node.IndexRuns != null)
                    foreach (var Run in Node.IndexRuns)
                        Mark(Run.Lcn, Run.Length);
            }
            return Bitmap;
        }

        private byte[] BuildBootSector()
        {
            var Boot = new byte[SectorSize];
            Boot[0] = 0xEB; Boot[1] = 0x52; Boot[2] = 0x90;
            Encoding.ASCII.GetBytes("NTFS    ").CopyTo(Boot, 3);
            WriteU16(Boot, 0x0B, SectorSize);
            Boot[0x0D] = (byte)(ClusterSize / SectorSize);
            Boot[0x15] = 0xF8;
            WriteU64(Boot, 0x28, (ulong)(VolumeBytes / SectorSize - 1));
            WriteU64(Boot, 0x30, MftLcn);
            WriteU64(Boot, 0x38, (ulong)MftMirrorLcn);
            Boot[0x40] = 0xF6;
            WriteU32(Boot, 0x44, 1);
            WriteU64(Boot, 0x48, VolumeSerial);
            WriteU16(Boot, 0x1FE, 0xAA55);
            return Boot;
        }

        private static ulong NewSerial()
        {
            var Bytes = Guid.NewGuid().ToByteArray();
            ulong Value = 0;
            for (int I = 0; I < 8; I++)
                Value |= (ulong)Bytes[I] << (8 * I);
            return Value == 0 ? 0x1234567890ABCDEFUL : Value;
        }

        private void LoadResources()
        {
            if (AttrDef != null)
                return;
            AttrDef = Load("attrdef.bin.gz");
            UpCase = Load("upcase.bin.gz");
            SecureSds = Load("secure_sds.bin.gz");
            SecureSii = Load("secure_sii_indexroot.bin.gz");
            SecureSdh = Load("secure_sdh_indexroot.bin.gz");
            UpCaseTable = new ushort[UpCase.Length / 2];
            for (int I = 0; I < UpCaseTable.Length; I++)
                UpCaseTable[I] = (ushort)(UpCase[I * 2] | (UpCase[I * 2 + 1] << 8));
        }

        private static byte[] Load(string Name)
        {
            var Assembly = typeof(NtfsWriter).Assembly;
            using var Stream = Assembly.GetManifestResourceStream("NyaFs.Filesystem.Ntfs." + Name)
                ?? throw new InvalidOperationException("NTFS: missing resource " + Name);
            using var Gzip = new GZipStream(Stream, CompressionMode.Decompress);
            using var Output = new MemoryStream();
            Gzip.CopyTo(Output);
            return Output.ToArray();
        }

        private int CompareNames(string A, string B)
        {
            if (A == null) return B == null ? 0 : -1;
            if (B == null) return 1;
            int Count = Math.Min(A.Length, B.Length);
            for (int I = 0; I < Count; I++)
            {
                int C1 = UpCaseTable[A[I]];
                int C2 = UpCaseTable[B[I]];
                if (C1 != C2)
                    return C1 < C2 ? -1 : 1;
            }
            return A.Length.CompareTo(B.Length);
        }

        private static int Align8(int Value) => (Value + 7) & ~7;
        private static ulong Align8(ulong Value) => (Value + 7) & ~7UL;

        private static void WriteU16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        private static void WriteU32(byte[] Data, int Offset, uint Value)
        {
            for (int I = 0; I < 4; I++)
                Data[Offset + I] = (byte)(Value >> (8 * I));
        }

        private static void WriteU64(byte[] Data, int Offset, ulong Value)
        {
            for (int I = 0; I < 8; I++)
                Data[Offset + I] = (byte)(Value >> (8 * I));
        }
    }
}
