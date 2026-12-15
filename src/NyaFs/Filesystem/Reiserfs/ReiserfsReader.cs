using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFs.Filesystem.Reiserfs
{
    /// <summary>Item types stored in the key of a ReiserFS item.</summary>
    internal enum ReiserfsItemType
    {
        StatData = 0,
        Indirect = 1,
        Direct = 2,
        Direntry = 3,
        Unknown = 15
    }

    /// <summary>Decoded ReiserFS key (dir_id, objectid, offset, type).</summary>
    internal struct ReiserfsKey
    {
        public uint DirId;
        public uint ObjectId;
        public ulong Offset;
        public ReiserfsItemType Type;
        public int Format;      // 0 = KEY_FORMAT_1, 1 = KEY_FORMAT_2
    }

    /// <summary>One item located inside a leaf block.</summary>
    internal sealed class ReiserfsItem
    {
        public ReiserfsKey Key;
        public int Block;
        public int Location;
        public int Length;
        public int EntryCount;
        public int FreeSpace;
    }

    /// <summary>Objects and geometry shared by the ReiserFS reader and writer.</summary>
    internal static class ReiserfsFormat
    {
        public const int SuperblockOffset = 64 * 1024;      // REISERFS_DISK_OFFSET_IN_BYTES
        public const int OldSuperblockOffset = 8 * 1024;
        public const int SuperblockSize = 204;              // struct reiserfs_super_block (3.6)
        public const int SuperblockSizeV1 = 76;             // struct reiserfs_super_block_v1 (3.5)
        public const int BlockHeadSize = 24;
        public const int ItemHeadSize = 24;
        public const int KeySize = 16;
        public const int DiskChildSize = 8;
        public const int StatDataSize = 44;                 // 3.6 stat data
        public const int StatDataV1Size = 32;               // 3.5 stat data
        public const int DirEntryHeadSize = 16;
        public const int MaxItemLen = 4096 - BlockHeadSize - ItemHeadSize; // 4048
        public const int MaxHeight = 6;

        public const uint RootParentObjectId = 1;
        public const uint RootObjectId = 2;

        public const ushort SIfDir = 0x4000;
        public const ushort SIfReg = 0x8000;
        public const ushort SIfLnk = 0xA000;
        public const ushort SIfChr = 0x2000;
        public const ushort SIfBlk = 0x6000;
        public const ushort SIfFifo = 0x1000;
        public const ushort SIfSock = 0xC000;
        public const ushort SIfMask = 0xF000;

        public const int TypeStatData = 0;
        public const int TypeIndirect = 1;
        public const int TypeDirect = 2;
        public const int TypeDirentry = 3;

        public const uint V1SdUniqueness = 0;
        public const uint V1IndirectUniqueness = 0xFFFFFFFE;
        public const uint V1DirectUniqueness = 0xFFFFFFFF;
        public const uint V1DirentryUniqueness = 500;

        public static ushort ReadU16(byte[] D, int Offset) =>
            (ushort)(D[Offset] | (D[Offset + 1] << 8));

        public static uint ReadU32(byte[] D, int Offset) =>
            (uint)(D[Offset] | (D[Offset + 1] << 8) | (D[Offset + 2] << 16) | (D[Offset + 3] << 24));

        public static ulong ReadU64(byte[] D, int Offset) =>
            ReadU32(D, Offset) | ((ulong)ReadU32(D, Offset + 4) << 32);

        public static void WriteU16(byte[] D, int Offset, ushort Value)
        {
            D[Offset] = (byte)Value;
            D[Offset + 1] = (byte)(Value >> 8);
        }

        public static void WriteU32(byte[] D, int Offset, uint Value)
        {
            D[Offset] = (byte)Value;
            D[Offset + 1] = (byte)(Value >> 8);
            D[Offset + 2] = (byte)(Value >> 16);
            D[Offset + 3] = (byte)(Value >> 24);
        }

        public static void WriteU64(byte[] D, int Offset, ulong Value)
        {
            WriteU32(D, Offset, (uint)Value);
            WriteU32(D, Offset + 4, (uint)(Value >> 32));
        }

        public static ReiserfsKey ReadKey(byte[] D, int Offset)
        {
            var Key = new ReiserfsKey
            {
                DirId = ReadU32(D, Offset),
                ObjectId = ReadU32(D, Offset + 4)
            };

            ulong V = ReadU64(D, Offset + 8);
            int TypeV2 = (int)(V >> 60);

            if ((TypeV2 == 0) || (TypeV2 == 15))
            {
                Key.Format = 0;
                Key.Offset = ReadU32(D, Offset + 8);
                uint Uniqueness = ReadU32(D, Offset + 12);
                switch (Uniqueness)
                {
                    case V1SdUniqueness: Key.Type = ReiserfsItemType.StatData; break;
                    case V1IndirectUniqueness: Key.Type = ReiserfsItemType.Indirect; break;
                    case V1DirectUniqueness: Key.Type = ReiserfsItemType.Direct; break;
                    case V1DirentryUniqueness: Key.Type = ReiserfsItemType.Direntry; break;
                    default: Key.Type = ReiserfsItemType.Unknown; break;
                }
            }
            else
            {
                Key.Format = 1;
                Key.Offset = V & ((1UL << 60) - 1);
                Key.Type = (TypeV2 <= TypeDirentry) ? (ReiserfsItemType)TypeV2 : ReiserfsItemType.Unknown;
            }

            return Key;
        }

        public static void WriteKey(byte[] D, int Offset, uint DirId, uint ObjectId, ulong KeyOffset, int Type, int Format)
        {
            WriteU32(D, Offset, DirId);
            WriteU32(D, Offset + 4, ObjectId);
            if (Format == 0)
            {
                WriteU32(D, Offset + 8, (uint)KeyOffset);
                uint Uniqueness;
                switch (Type)
                {
                    case TypeIndirect: Uniqueness = V1IndirectUniqueness; break;
                    case TypeDirect: Uniqueness = V1DirectUniqueness; break;
                    case TypeDirentry: Uniqueness = V1DirentryUniqueness; break;
                    default: Uniqueness = V1SdUniqueness; break;
                }
                WriteU32(D, Offset + 12, Uniqueness);
            }
            else
            {
                WriteU64(D, Offset + 8, (KeyOffset & ((1UL << 60) - 1)) | ((ulong)(uint)Type << 60));
            }
        }

        /// <summary>Key ordering: (dir_id, objectid, offset, type).</summary>
        public static int CompareKeys(ref ReiserfsKey A, ref ReiserfsKey B)
        {
            if (A.DirId != B.DirId) return (A.DirId < B.DirId) ? -1 : 1;
            if (A.ObjectId != B.ObjectId) return (A.ObjectId < B.ObjectId) ? -1 : 1;
            if (A.Offset != B.Offset) return (A.Offset < B.Offset) ? -1 : 1;
            if (A.Type != B.Type) return ((int)A.Type < (int)B.Type) ? -1 : 1;
            return 0;
        }

        /// <summary>
        /// ReiserFS r5 name hash. The reference implementation hashes
        /// <c>signed char</c> values, which matters for bytes above 0x7F.
        /// </summary>
        public static uint R5Hash(byte[] Name, int Offset, int Length)
        {
            uint A = 0;
            for (int I = 0; I < Length; I++)
            {
                int C = (sbyte)Name[Offset + I];
                A += (uint)(C << 4);
                A += (uint)(C >> 4);
                A *= 11;
            }

            uint Res = A & 0x7FFFFF80;
            return (Res == 0) ? 128u : Res;
        }

        public static uint R5Hash(string Name)
        {
            byte[] Bytes = Encoding.UTF8.GetBytes(Name);
            return R5Hash(Bytes, 0, Bytes.Length);
        }

        public static uint NewEncodeDev(uint Major, uint Minor) =>
            (Minor & 0xFF) | ((Major & 0xFFF) << 8) | ((Minor & 0xFFFFF00) << 12);

        public static void NewDecodeDev(uint Dev, out uint Major, out uint Minor)
        {
            Major = (Dev >> 8) & 0xFFF;
            Minor = (Dev & 0xFF) | ((Dev >> 12) & 0xFFF00);
        }
    }

    /// <summary>
    /// ReiserFS 3.6 (and 3.5) reader.
    ///
    /// Reads the superblock at 64 KiB, the on-disk bitmaps (not needed for data
    /// access), and walks the B+tree from the root block, honouring leaf items,
    /// internal nodes and the 3.5/3.6 key formats. Regular file content is
    /// assembled from direct tails and indirect (unformatted node) pointers.
    /// Hard link names share one stat-data item and are reported through the
    /// inode key and link count; journal replay and extended attributes are not
    /// provided.
    /// </summary>
    public class ReiserfsReader : IFilesystemReader, IRootFsInfo, IDirectoryIdentity, IReadCompleteness
    {
        internal sealed class StatData
        {
            public ushort Mode;
            public ushort Attrs;
            public uint Nlink;
            public long Size;
            public uint Uid;
            public uint Gid;
            public uint Atime;
            public uint Mtime;
            public uint Ctime;
            public uint Blocks;
            public uint Rdev;
            public int Version;     // 1 = 3.5 stat data, 2 = 3.6 stat data
        }

        internal sealed class Obj
        {
            public uint DirId;
            public uint ObjectId;
            public StatData Sd;
            public readonly List<ReiserfsItem> Items = new List<ReiserfsItem>();
            public bool DataLoaded;
            public byte[] Data;
            public readonly List<DirRecord> Entries = new List<DirRecord>();
            public bool EntriesLoaded;
        }

        internal sealed class DirRecord
        {
            public string Name;
            public uint DirId;
            public uint ObjectId;
            public uint Offset;
            public bool Visible;
        }

        private readonly byte[] Data;
        private readonly int BlockSize;
        private readonly int SuperblockBlock;
        private readonly long TotalBlocks;
        private readonly ulong RootBlock;
        private readonly string Label;
        private readonly int TreeHeight;
        private readonly int HashCode;

        private readonly Dictionary<ulong, Obj> Objects = new Dictionary<ulong, Obj>();
        private readonly HashSet<ulong> VisitedBlocks = new HashSet<ulong>();
        private readonly Dictionary<string, Obj> PathCache = new Dictionary<string, Obj>(StringComparer.Ordinal);

        public bool IsComplete { get; private set; } = true;

        public string VolumeName => Label;
        public int BlockSizeValue => BlockSize;
        public long BlockCount => TotalBlocks;
        public ulong RootBlockValue => RootBlock;
        public int TreeHeightValue => TreeHeight;
        public int HashFunctionCode => HashCode;

        public int ObjectCount => Objects.Count;

        // ------------------------------------------------------------- detect

        /// <summary>True when a ReiserFS 3.x superblock magic is present at 64 KiB (or 8 KiB for 3.5).</summary>
        public static bool IsReiserfs(byte[] Raw)
        {
            if ((Raw == null) || (Raw.Length < 1024))
                return false;

            if (Raw.Length >= ReiserfsFormat.SuperblockOffset + 204)
            {
                if (IsMagicAt(Raw, ReiserfsFormat.SuperblockOffset))
                    return true;
            }

            return (Raw.Length >= ReiserfsFormat.OldSuperblockOffset + 204) &&
                   IsMagicAt(Raw, ReiserfsFormat.OldSuperblockOffset);
        }

        private static bool IsMagicAt(byte[] Raw, int Offset)
        {
            string Magic = Encoding.ASCII.GetString(Raw, Offset + 52, 9);
            return (Magic == "ReIsEr2Fs") || (Magic == "ReIsEr3Fs") ||
                   (Magic == "ReIsErFs");
        }

        // ---------------------------------------------------------- construct

        public ReiserfsReader(byte[] Raw)
        {
            if (Raw == null)
                throw new ArgumentNullException(nameof(Raw));

            Data = Raw;

            int SbOffset = -1;
            if ((Raw.Length >= ReiserfsFormat.SuperblockOffset + 204) &&
                IsMagicAt(Raw, ReiserfsFormat.SuperblockOffset))
                SbOffset = ReiserfsFormat.SuperblockOffset;
            else if ((Raw.Length >= ReiserfsFormat.OldSuperblockOffset + 204) &&
                     IsMagicAt(Raw, ReiserfsFormat.OldSuperblockOffset))
                SbOffset = ReiserfsFormat.OldSuperblockOffset;

            if (SbOffset < 0)
                throw new InvalidOperationException("ReiserFS superblock signature is missing");

            int BSize = ReiserfsFormat.ReadU16(Raw, SbOffset + 44);
            if ((BSize < 512) || (BSize > 65536) || ((BSize & (BSize - 1)) != 0))
                throw new InvalidOperationException("ReiserFS superblock has an invalid block size");

            BlockSize = BSize;
            SuperblockBlock = SbOffset / BlockSize;

            TotalBlocks = ReiserfsFormat.ReadU32(Raw, SbOffset);
            RootBlock = ReiserfsFormat.ReadU32(Raw, SbOffset + 8);
            TreeHeight = ReiserfsFormat.ReadU16(Raw, SbOffset + 68);
            HashCode = (int)ReiserfsFormat.ReadU32(Raw, SbOffset + 64);

            Label = ReadCString(Raw, SbOffset + 100, 16);

            if ((SuperblockBlock + 1) * (long)BlockSize > Raw.LongLength)
                throw new InvalidOperationException("ReiserFS superblock lies outside the image");

            WalkTree(RootBlock, 0);
        }

        private static string ReadCString(byte[] D, int Offset, int MaxLength)
        {
            int Len = 0;
            while ((Len < MaxLength) && (D[Offset + Len] != 0))
                Len++;
            return Encoding.UTF8.GetString(D, Offset, Len);
        }

        // -------------------------------------------------------------- blocks

        private int BlockOffset(ulong Block)
        {
            long Offset = (long)Block * BlockSize;
            if ((Block >= (ulong)TotalBlocks) || (Offset < 0) || (Offset + BlockSize > Data.LongLength))
                return -1;

            return (int)Offset;
        }

        // --------------------------------------------------------------- tree

        private void WalkTree(ulong Block, int Depth)
        {
            if (Depth > ReiserfsFormat.MaxHeight)
            {
                IsComplete = false;
                return;
            }

            if (!VisitedBlocks.Add(Block))
            {
                IsComplete = false;
                return;
            }

            int Offset = BlockOffset(Block);
            if (Offset < 0)
            {
                IsComplete = false;
                return;
            }

            int Level = ReiserfsFormat.ReadU16(Data, Offset);
            int NrItems = ReiserfsFormat.ReadU16(Data, Offset + 2);

            if (Level == 1)
            {
                ParseLeaf(Block, Offset, NrItems);
                return;
            }

            if ((Level < 2) || (Level > ReiserfsFormat.MaxHeight) ||
                (NrItems < 0) || (NrItems > 1000))
            {
                IsComplete = false;
                return;
            }

            int Children = NrItems + 1;
            int ChildrenOffset = Offset + ReiserfsFormat.BlockHeadSize + NrItems * ReiserfsFormat.KeySize;
            if (ChildrenOffset + Children * ReiserfsFormat.DiskChildSize > Offset + BlockSize)
            {
                IsComplete = false;
                return;
            }

            for (int I = 0; I < Children; I++)
            {
                ulong Child = ReiserfsFormat.ReadU32(Data, ChildrenOffset + I * ReiserfsFormat.DiskChildSize);
                if (Child == 0)
                {
                    IsComplete = false;
                    continue;
                }

                WalkTree(Child, Depth + 1);
            }
        }

        private void ParseLeaf(ulong Block, int BlockOffset, int NrItems)
        {
            if ((NrItems < 0) || (NrItems > 400))
            {
                IsComplete = false;
                return;
            }

            for (int I = 0; I < NrItems; I++)
            {
                int IhOffset = BlockOffset + ReiserfsFormat.BlockHeadSize + I * ReiserfsFormat.ItemHeadSize;
                if (IhOffset + ReiserfsFormat.ItemHeadSize > BlockOffset + BlockSize)
                {
                    IsComplete = false;
                    return;
                }

                var Key = ReiserfsFormat.ReadKey(Data, IhOffset);
                int EntryCount = ReiserfsFormat.ReadU16(Data, IhOffset + 16);
                int Length = ReiserfsFormat.ReadU16(Data, IhOffset + 18);
                int Location = ReiserfsFormat.ReadU16(Data, IhOffset + 20);

                if ((Location < ReiserfsFormat.BlockHeadSize + NrItems * ReiserfsFormat.ItemHeadSize) ||
                    (Location + Length > BlockSize))
                {
                    IsComplete = false;
                    continue;
                }

                ulong ObjectKey = ((ulong)Key.DirId << 32) | Key.ObjectId;
                if (!Objects.TryGetValue(ObjectKey, out Obj O))
                {
                    O = new Obj { DirId = Key.DirId, ObjectId = Key.ObjectId };
                    Objects[ObjectKey] = O;
                }

                O.Items.Add(new ReiserfsItem
                {
                    Key = Key,
                    Block = (int)Block,
                    Location = Location,
                    Length = Length,
                    EntryCount = EntryCount,
                    FreeSpace = ReiserfsFormat.ReadU16(Data, IhOffset + 16)
                });
            }
        }

        // ------------------------------------------------------------- objects

        private Obj FindObject(uint DirId, uint ObjectId)
        {
            ulong Key = ((ulong)DirId << 32) | ObjectId;
            return Objects.TryGetValue(Key, out Obj O) ? O : null;
        }

        private StatData ReadStatData(Obj O)
        {
            if (O.Sd != null)
                return O.Sd;

            foreach (var Item in O.Items)
            {
                if (Item.Key.Type != ReiserfsItemType.StatData)
                    continue;

                int Offset = Item.Block * BlockSize + Item.Location;
                if (Item.Length == ReiserfsFormat.StatDataSize)
                {
                    O.Sd = new StatData
                    {
                        Version = 2,
                        Mode = ReiserfsFormat.ReadU16(Data, Offset),
                        Attrs = ReiserfsFormat.ReadU16(Data, Offset + 2),
                        Nlink = ReiserfsFormat.ReadU32(Data, Offset + 4),
                        Size = (long)ReiserfsFormat.ReadU64(Data, Offset + 8),
                        Uid = ReiserfsFormat.ReadU32(Data, Offset + 16),
                        Gid = ReiserfsFormat.ReadU32(Data, Offset + 20),
                        Atime = ReiserfsFormat.ReadU32(Data, Offset + 24),
                        Mtime = ReiserfsFormat.ReadU32(Data, Offset + 28),
                        Ctime = ReiserfsFormat.ReadU32(Data, Offset + 32),
                        Blocks = ReiserfsFormat.ReadU32(Data, Offset + 36),
                        Rdev = ReiserfsFormat.ReadU32(Data, Offset + 40)
                    };
                    return O.Sd;
                }

                if (Item.Length == ReiserfsFormat.StatDataV1Size)
                {
                    O.Sd = new StatData
                    {
                        Version = 1,
                        Mode = ReiserfsFormat.ReadU16(Data, Offset),
                        Nlink = ReiserfsFormat.ReadU16(Data, Offset + 2),
                        Uid = ReiserfsFormat.ReadU16(Data, Offset + 4),
                        Gid = ReiserfsFormat.ReadU16(Data, Offset + 6),
                        Size = ReiserfsFormat.ReadU32(Data, Offset + 8),
                        Atime = ReiserfsFormat.ReadU32(Data, Offset + 12),
                        Mtime = ReiserfsFormat.ReadU32(Data, Offset + 16),
                        Ctime = ReiserfsFormat.ReadU32(Data, Offset + 20),
                        Rdev = ReiserfsFormat.ReadU32(Data, Offset + 24),
                        Blocks = ReiserfsFormat.ReadU32(Data, Offset + 24)
                    };
                    return O.Sd;
                }

                IsComplete = false;
            }

            return null;
        }

        private byte[] ReadObjectData(Obj O)
        {
            if (O.DataLoaded)
                return O.Data;

            O.DataLoaded = true;
            var Sd = ReadStatData(O);
            if (Sd == null)
            {
                O.Data = Array.Empty<byte>();
                return O.Data;
            }

            long Size = Sd.Size;
            if (Size <= 0)
            {
                O.Data = Array.Empty<byte>();
                return O.Data;
            }

            if (Size > int.MaxValue)
            {
                Log.Error(0, "ReiserFS file is too large to materialize: " + Size + " bytes");
                IsComplete = false;
                Size = int.MaxValue;
            }

            O.Data = new byte[Size];

            foreach (var Item in O.Items)
            {
                if (Item.Key.Type == ReiserfsItemType.Direct)
                {
                    long Dst = (long)Item.Key.Offset - 1;
                    if (Dst < 0)
                        Dst = 0;

                    int Src = Item.Block * BlockSize + Item.Location;
                    int Len = Item.Length;
                    if (Dst + Len > Size)
                        Len = (int)Math.Max(0, Size - Dst);
                    if (Len > 0)
                        Array.Copy(Data, Src, O.Data, Dst, Len);
                }
                else if (Item.Key.Type == ReiserfsItemType.Indirect)
                {
                    long Base = (long)Item.Key.Offset - 1;
                    int Count = Item.Length / 4;
                    int Src = Item.Block * BlockSize + Item.Location;

                    for (int I = 0; I < Count; I++)
                    {
                        uint Pointer = ReiserfsFormat.ReadU32(Data, Src + I * 4);
                        long Dst = Base + (long)I * BlockSize;
                        if (Dst >= Size)
                            break;

                        if (Pointer == 0)
                            continue;   // hole

                        int Unfm = BlockOffset(Pointer);
                        if (Unfm < 0)
                        {
                            IsComplete = false;
                            continue;
                        }

                        int Len = (int)Math.Min(BlockSize, Size - Dst);
                        Array.Copy(Data, Unfm, O.Data, Dst, Len);
                    }
                }
            }

            return O.Data;
        }

        private List<DirRecord> ReadDirRecords(Obj Dir)
        {
            if (Dir.EntriesLoaded)
                return Dir.Entries;

            Dir.EntriesLoaded = true;

            foreach (var Item in Dir.Items)
            {
                if (Item.Key.Type != ReiserfsItemType.Direntry)
                    continue;

                int Body = Item.Block * BlockSize + Item.Location;
                int Count = Item.EntryCount;
                if ((Count <= 0) || (Count * ReiserfsFormat.DirEntryHeadSize > Item.Length))
                {
                    IsComplete = false;
                    continue;
                }

                for (int I = 0; I < Count; I++)
                {
                    int Deh = Body + I * ReiserfsFormat.DirEntryHeadSize;
                    uint Offset = ReiserfsFormat.ReadU32(Data, Deh);
                    uint DirId = ReiserfsFormat.ReadU32(Data, Deh + 4);
                    uint ObjectId = ReiserfsFormat.ReadU32(Data, Deh + 8);
                    int Location = ReiserfsFormat.ReadU16(Data, Deh + 12);
                    ushort State = ReiserfsFormat.ReadU16(Data, Deh + 14);

                    int Next;
                    if (I == 0)
                        Next = Item.Length;
                    else
                    {
                        int PrevDeh = Body + (I - 1) * ReiserfsFormat.DirEntryHeadSize;
                        Next = ReiserfsFormat.ReadU16(Data, PrevDeh + 12);
                    }

                    if ((Location < 0) || (Location > Next) || (Next > Item.Length))
                    {
                        IsComplete = false;
                        continue;
                    }

                    int NameLength = Next - Location;
                    if (NameLength <= 0)
                        continue;

                    int NameOffset = Body + Location;
                    int RealLength = 0;
                    while ((RealLength < NameLength) && (Data[NameOffset + RealLength] != 0))
                        RealLength++;

                    if (RealLength == 0)
                        continue;

                    string Name;
                    try
                    {
                        Name = Encoding.UTF8.GetString(Data, NameOffset, RealLength);
                    }
                    catch (Exception)
                    {
                        IsComplete = false;
                        continue;
                    }

                    Dir.Entries.Add(new DirRecord
                    {
                        Name = Name,
                        DirId = DirId,
                        ObjectId = ObjectId,
                        Offset = Offset,
                        Visible = (State & (1 << 2)) != 0
                    });
                }
            }

            return Dir.Entries;
        }

        // ------------------------------------------------------------ path walk

        private Obj Root => FindObject(ReiserfsFormat.RootParentObjectId, ReiserfsFormat.RootObjectId);

        private Obj Resolve(string Path)
        {
            var R = Root;
            if (R == null)
                return null;

            if (string.IsNullOrEmpty(Path) || (Path == "/"))
                return R;

            if (PathCache.TryGetValue(Path, out Obj Cached))
                return Cached;

            string Normalized = Path.TrimEnd('/');
            if (Normalized.Length == 0)
                return R;

            Obj Current = R;
            foreach (string Part in Normalized.Substring(1).Split('/'))
            {
                if (Part.Length == 0)
                    continue;

                var Sd = ReadStatData(Current);
                if ((Sd == null) || ((Sd.Mode & ReiserfsFormat.SIfMask) != ReiserfsFormat.SIfDir))
                    return null;

                DirRecord Found = null;
                foreach (var E in ReadDirRecords(Current))
                {
                    if (!E.Visible || (E.Name == ".") || (E.Name == ".."))
                        continue;
                    if (E.Name == Part)
                    {
                        Found = E;
                        break;
                    }
                }

                if (Found == null)
                    return null;

                Obj Next = FindObject(Found.DirId, Found.ObjectId);
                if (Next == null)
                    return null;

                Current = Next;
            }

            PathCache[Path] = Current;
            return Current;
        }

        private static FilesystemItemType GetItemType(ushort Mode)
        {
            switch (Mode & ReiserfsFormat.SIfMask)
            {
                case ReiserfsFormat.SIfDir: return FilesystemItemType.Directory;
                case ReiserfsFormat.SIfReg: return FilesystemItemType.File;
                case ReiserfsFormat.SIfLnk: return FilesystemItemType.SymLink;
                case ReiserfsFormat.SIfChr: return FilesystemItemType.Character;
                case ReiserfsFormat.SIfBlk: return FilesystemItemType.Block;
                case ReiserfsFormat.SIfFifo: return FilesystemItemType.Fifo;
                case ReiserfsFormat.SIfSock: return FilesystemItemType.Socket;
                default: return FilesystemItemType.Unknown;
            }
        }

        // ------------------------------------------------------ IFilesystemReader

        public byte[] Read(string Path)
        {
            var O = Resolve(Path);
            if (O == null)
                return null;

            var Sd = ReadStatData(O);
            if ((Sd == null) || ((Sd.Mode & ReiserfsFormat.SIfMask) != ReiserfsFormat.SIfReg))
                return null;

            return ReadObjectData(O);
        }

        public string ReadLink(string Path)
        {
            var O = Resolve(Path);
            if (O == null)
                return null;

            var Sd = ReadStatData(O);
            if ((Sd == null) || ((Sd.Mode & ReiserfsFormat.SIfMask) != ReiserfsFormat.SIfLnk))
                return null;

            byte[] Content = ReadObjectData(O);
            int Length = (int)Math.Min(Content.LongLength, Math.Max(Sd.Size, 0));
            return Encoding.UTF8.GetString(Content, 0, Length);
        }

        public DeviceInfo ReadDevice(string Path)
        {
            var O = Resolve(Path);
            if (O == null)
                return null;

            var Sd = ReadStatData(O);
            if (Sd == null)
                return null;

            ushort Type = (ushort)(Sd.Mode & ReiserfsFormat.SIfMask);
            if ((Type != ReiserfsFormat.SIfChr) && (Type != ReiserfsFormat.SIfBlk))
                return null;

            ReiserfsFormat.NewDecodeDev(Sd.Rdev, out uint Major, out uint Minor);
            return new DeviceInfo(Major, Minor);
        }

        public FilesystemEntry[] ReadDir(string Path)
        {
            var Dir = Resolve(Path);
            if (Dir == null)
                return null;

            var DirSd = ReadStatData(Dir);
            if ((DirSd == null) || ((DirSd.Mode & ReiserfsFormat.SIfMask) != ReiserfsFormat.SIfDir))
                return null;

            var Res = new List<FilesystemEntry>();
            var Seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var E in ReadDirRecords(Dir))
            {
                if (!E.Visible || (E.Name == ".") || (E.Name == ".."))
                    continue;
                if (!Seen.Add(E.Name))
                    continue;

                var Child = FindObject(E.DirId, E.ObjectId);
                if (Child == null)
                {
                    IsComplete = false;
                    continue;
                }

                var Sd = ReadStatData(Child);
                if (Sd == null)
                {
                    IsComplete = false;
                    continue;
                }

                FilesystemItemType Type = GetItemType(Sd.Mode);
                if (Type == FilesystemItemType.Unknown)
                {
                    IsComplete = false;
                    continue;
                }

                string ChildPath = (Path == "/") ? ("/" + E.Name) : (Path.TrimEnd('/') + "/" + E.Name);
                uint Size = (uint)Math.Min(Math.Max(Sd.Size, 0), (long)uint.MaxValue);

                Res.Add(new FilesystemEntry(Type, ChildPath, Sd.Uid, Sd.Gid,
                    (uint)(Sd.Mode & 0xFFF), Size)
                {
                    Modified = (Sd.Mtime != 0)
                        ? Universal.Helper.FsHelper.UnixSecondsToTime(Sd.Mtime)
                        : DateTime.MinValue,
                    Created = (Sd.Ctime != 0)
                        ? Universal.Helper.FsHelper.UnixSecondsToTime(Sd.Ctime)
                        : DateTime.MinValue,
                    InodeId = ((ulong)Child.DirId << 32) | Child.ObjectId,
                    LinkCount = Sd.Nlink
                });
            }

            return Res.ToArray();
        }

        // ----------------------------------------------------------- optional

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            var R = Root;
            var Sd = (R == null) ? null : ReadStatData(R);
            if (Sd == null)
            {
                User = 0;
                Group = 0;
                Mode = 0;
                return false;
            }

            User = Sd.Uid;
            Group = Sd.Gid;
            Mode = (uint)(Sd.Mode & 0xFFF);
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            var O = Resolve(Path);
            return (O == null) ? null : ("reiserfs:" + O.DirId.ToString() + ":" + O.ObjectId.ToString());
        }
    }
}
