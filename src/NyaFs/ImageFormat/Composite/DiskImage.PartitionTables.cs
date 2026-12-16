using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.ImageFormat.Composite
{
    public sealed partial class DiskImage
    {
        // ---- common helpers ----

        private static ushort ReadU16LE(byte[] Raw, int Offset) =>
            (ushort)(Raw[Offset] | (Raw[Offset + 1] << 8));

        private static ushort ReadU16BE(byte[] Raw, int Offset) =>
            (ushort)((Raw[Offset] << 8) | Raw[Offset + 1]);

        private static uint ReadU32LE(byte[] Raw, int Offset) =>
            (uint)(Raw[Offset] | (Raw[Offset + 1] << 8) |
                   (Raw[Offset + 2] << 16) | (Raw[Offset + 3] << 24));

        private static uint ReadU32BE(byte[] Raw, int Offset) =>
            (uint)((Raw[Offset] << 24) | (Raw[Offset + 1] << 16) |
                   (Raw[Offset + 2] << 8) | Raw[Offset + 3]);

        private static string ReadAscii(byte[] Raw, int Offset, int Size)
        {
            var Sb = new StringBuilder();
            int End = Math.Min(Raw.Length, Offset + Size);
            for (int I = Offset; I < End; I++)
            {
                byte B = Raw[I];
                if (B == 0)
                    break;
                if ((B >= 0x20) && (B < 0x7F))
                    Sb.Append((char)B);
            }
            return Sb.ToString().Trim();
        }

        private static string ReadAmigaBstr(byte[] Raw, int Offset, int MaxSize)
        {
            if ((Offset < 0) || (Offset >= Raw.Length))
                return "";
            int Len = Raw[Offset];
            if (Len <= 0)
                return "";
            int Count = Math.Min(Len, Math.Min(MaxSize - 1, Raw.Length - Offset - 1));
            var Sb = new StringBuilder();
            for (int I = 0; I < Count; I++)
            {
                byte B = Raw[Offset + 1 + I];
                if (B == 0)
                    break;
                if ((B >= 0x20) && (B < 0x7F))
                    Sb.Append((char)B);
            }
            return Sb.ToString().Trim();
        }

        private static string UniquePartitionName(List<DiskPartition> Parts, string Desired, string Fallback)
        {
            string Name = (Desired ?? "").Trim();
            if (Name.Length == 0)
                Name = Fallback;

            var Used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var P in Parts)
                Used.Add(P.Name);

            string Result = Name;
            int N = 2;
            while (Used.Contains(Result))
                Result = Name + "_" + (N++);
            return Result;
        }

        // ---- Apple Partition Map (mac) ----

        private static bool IsApmEntry(byte[] Raw)
        {
            if ((Raw == null) || (Raw.Length < 4))
                return false;
            var Sig = ReadU16BE(Raw, 0);
            return (Sig == 0x504D) || (Sig == 0x5453);
        }

        private static bool ApmIsActive(byte[] Entry)
        {
            string Type = ReadAscii(Entry, 48, 32);
            string Name = ReadAscii(Entry, 16, 32);
            if (Type.Equals("Apple_Free", StringComparison.OrdinalIgnoreCase) &&
                ((Name.Length == 0) || Name.Equals("Extra", StringComparison.OrdinalIgnoreCase)))
                return false;
            if (Type.Equals("Apple_Void", StringComparison.OrdinalIgnoreCase))
                return false;
            if (Type.Equals("Apple_Scratch", StringComparison.OrdinalIgnoreCase))
                return false;
            if (Type.Equals("Apple_Extra", StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }

        private bool TryParseApm()
        {
            if (DiskLength < 1024)
                return false;

            var Ddm = Reader(0, SectorSize);
            if (Ddm == null)
                return false;
            if (ReadU16BE(Ddm, 0) != 0x4552)
                return false;

            int BlockSize = ReadU16BE(Ddm, 2);
            if ((BlockSize < 512) || ((BlockSize % 512) != 0) || (BlockSize > 65536))
                return false;

            long DiskBlocks = DiskLength / BlockSize;
            if (DiskBlocks < 2)
                return false;

            var First = Reader(BlockSize, BlockSize);
            if ((First == null) || !IsApmEntry(First))
                return false;

            long MapCount = ReadU32BE(First, 4);
            if ((MapCount < 1) || (MapCount > 4096))
                return false;

            var Parts = new List<DiskPartition>();
            for (long Num = 1; Num <= MapCount; Num++)
            {
                var Entry = Reader(Num * (long)BlockSize, BlockSize);
                if (Entry == null)
                    break;
                if (!IsApmEntry(Entry))
                    continue;
                string EntryType = ReadAscii(Entry, 48, 32);
                if (String.Equals(EntryType, "Apple_Free", StringComparison.OrdinalIgnoreCase) &&
                    String.IsNullOrEmpty(ApmFreeName))
                    ApmFreeName = ReadAscii(Entry, 16, 32);
                if (!ApmIsActive(Entry))
                    continue;

                long Start = ReadU32BE(Entry, 8);
                long Count = ReadU32BE(Entry, 12);
                if ((Count <= 0) || (Start < 0) || (Start >= DiskBlocks))
                    continue;

                string Name = ReadAscii(Entry, 16, 32);
                string TypeName = ReadAscii(Entry, 48, 32);
                Name = UniquePartitionName(Parts, Name, "partition" + Num);
                Parts.Add(new DiskPartition
                {
                    Index = (int)(Num - 1),
                    Name = Name,
                    TypeName = TypeName,
                    IsMetadata = TypeName.Equals("Apple_partition_map", StringComparison.OrdinalIgnoreCase),
                    ApmStatus = ReadU32BE(Entry, 88),
                    StartLba = Start,
                    SectorCount = Count,
                    DeclaredSectorCount = Count,
                    BlockSize = BlockSize
                });
            }

            if (Parts.Count == 0)
                return false;
            this.BlockSize = BlockSize;
            Partitions.AddRange(Parts);
            return true;
        }

        // ---- BSD disklabel ----

        private bool TryParseBsdDisklabel()
        {
            // Classic whole-disk/slice labels have a 64-byte boot block before
            // the label (offset 64 in the first sector). Some media use other
            // boot-sector offsets; try the common placements.
            int[] Offsets = { 64, 0, 512, 576, 1024, 1536 };
            long DiskSectors = DiskLength / 512;

            foreach (var Offset in Offsets)
            {
                if ((long)Offset + 276 > DiskLength)
                    continue;
                int Available = (int)Math.Min(512L, DiskLength - Offset);
                var Data = Reader(Offset, Available);
                if ((Data == null) || (Data.Length < 276))
                    continue;

                const uint Magic = 0x82564557u;
                if ((ReadU32LE(Data, 0) != Magic) || (ReadU32LE(Data, 132) != Magic))
                    continue;

                uint SecSize = ReadU32LE(Data, 40);
                if ((SecSize < 512) || (SecSize > 65536) || ((SecSize % 512) != 0))
                    continue;

                int NPartitions = ReadU16LE(Data, 138);
                if ((NPartitions < 1) || (NPartitions > 22))
                    continue;
                if (148 + NPartitions * 16 > Data.Length)
                    continue;

                var Parts = new List<DiskPartition>();
                for (int I = 0; I < NPartitions; I++)
                {
                    int Base = 148 + I * 16;
                    long Size = ReadU32LE(Data, Base);
                    long Start = ReadU32LE(Data, Base + 4);
                    byte FsType = Data[Base + 12];
                    if ((Size == 0) || (FsType == 0))
                        continue;
                    if (Start >= DiskSectors)
                        continue;
                    // Skip the pseudo-partition covering the whole disk/slice.
                    if ((Start == 0) && (Size >= DiskSectors))
                        continue;

                    Parts.Add(new DiskPartition
                    {
                        Index = I,
                        Name = "partition" + (I + 1),
                        TypeCode = FsType,
                        StartLba = Start,
                        SectorCount = Size,
                        DeclaredSectorCount = Size,
                        BlockSize = 512
                    });
                }

                if (Parts.Count == 0)
                    continue;
                Partitions.AddRange(Parts);
                return true;
            }

            return false;
        }

        // ---- Sun VTOC / disklabel ----

        private bool TryParseSunVtoc()
        {
            var Data = Reader(0, SectorSize);
            if (Data == null)
                return false;
            if (ReadU16BE(Data, 508) != 0xDABE)
                return false;

            // The label checksum is an XOR of all 16-bit words; include the
            // checksum field itself, so a valid label XORs to zero.
            ushort Xor = 0;
            for (int I = 0; I < 512; I += 2)
                Xor ^= (ushort)(Data[I] | (Data[I + 1] << 8));
            if (Xor != 0)
                return false;

            int PCylCount = ReadU16BE(Data, 422);
            int NTracks = ReadU16BE(Data, 436);
            int NSect = ReadU16BE(Data, 438);
            if ((PCylCount == 0) || (NTracks == 0) || (NSect == 0))
                return false;

            long CylSectors = (long)NTracks * NSect;
            if (CylSectors <= 0)
                return false;
            SunHeads = NTracks;
            SunSectors = NSect;
            long DiskSectors = DiskLength / 512;

            var Parts = new List<DiskPartition>();
            for (int I = 0; I < 8; I++)
            {
                byte Id = Data[142 + I * 4 + 1];
                uint StartCyl = ReadU32BE(Data, 444 + I * 8);
                uint NumSectors = ReadU32BE(Data, 444 + I * 8 + 4);
                if ((NumSectors == 0) || (Id == 0) || (Id == 0x05))
                    continue;
                if (StartCyl > long.MaxValue / CylSectors)
                    continue;
                long Start = (long)StartCyl * CylSectors;
                if (Start >= DiskSectors)
                    continue;

                Parts.Add(new DiskPartition
                {
                    Index = I,
                    Name = "partition" + (I + 1),
                    TypeCode = Id,
                    StartLba = Start,
                    SectorCount = NumSectors,
                    DeclaredSectorCount = NumSectors,
                    BlockSize = 512
                });
            }

            if (Parts.Count == 0)
                return false;
            Partitions.AddRange(Parts);
            return true;
        }

        // ---- SGI Disk Volume Header (dvh) ----

        private bool TryParseSgiDvh()
        {
            var Data = Reader(0, SectorSize);
            if (Data == null)
                return false;
            if (ReadU32BE(Data, 0) != 0x0BE5A941u)
                return false;

            long DiskSectors = DiskLength / 512;
            var Parts = new List<DiskPartition>();
            for (int I = 0; I < 16; I++)
            {
                int Base = 312 + I * 12;
                long NBlocks = ReadU32BE(Data, Base);
                long First = ReadU32BE(Data, Base + 4);
                long Type = ReadU32BE(Data, Base + 8);
                if (NBlocks == 0)
                    continue;
                // Type 0 is the volume header and type 6 is the whole-volume
                // pseudo-partition; both are metadata, not user partitions.
                if ((Type == 0) || (Type == 6))
                    continue;
                if (First >= DiskSectors)
                    continue;

                Parts.Add(new DiskPartition
                {
                    Index = I,
                    Name = "partition" + (I + 1),
                    TypeCode = (uint)Type,
                    StartLba = First,
                    SectorCount = NBlocks,
                    DeclaredSectorCount = NBlocks,
                    BlockSize = 512
                });
            }

            if (Parts.Count == 0)
                return false;
            Partitions.AddRange(Parts);
            return true;
        }

        // ---- Amiga Rigid Disk Block (rdb/amiga) ----

        private static bool AmigaChecksumValid(byte[] Data)
        {
            if ((Data == null) || (Data.Length < 12))
                return false;
            uint SummedLongs = ReadU32BE(Data, 4);
            if (SummedLongs == 0)
                return false;
            int Count = (SummedLongs > 512) ? 512 : (int)SummedLongs;
            if (Count * 4 > Data.Length)
                Count = Data.Length / 4;
            if (Count <= 0)
                return false;

            uint Sum = 0;
            for (int I = 0; I < Count; I++)
                Sum += ReadU32BE(Data, I * 4);
            return Sum == 0;
        }

        private bool TryParseAmigaRdb()
        {
            byte[] Rdb = null;
            for (int BlockNo = 0; BlockNo < 16; BlockNo++)
            {
                var Data = Reader((long)BlockNo * 512, 512);
                if (Data == null)
                    break;
                if (ReadU32BE(Data, 0) != 0x5244534Bu)
                    continue;
                if (!AmigaChecksumValid(Data))
                    continue;
                Rdb = Data;
                break;
            }
            if (Rdb == null)
                return false;

            uint Cylinders = ReadU32BE(Rdb, 64);
            uint Sectors = ReadU32BE(Rdb, 68);
            uint Heads = ReadU32BE(Rdb, 72);
            if ((Cylinders == 0) || (Sectors == 0) || (Heads == 0))
                return false;

            long CylBlocks = (long)Heads * Sectors;
            if (CylBlocks <= 0)
                return false;

            uint PartList = ReadU32BE(Rdb, 28);
            if (PartList == 0xFFFFFFFFu)
                return false;

            long DiskSectors = DiskLength / 512;
            var Parts = new List<DiskPartition>();
            var Visited = new HashSet<uint>();
            uint Block = PartList;
            for (int I = 0; (I < 128) && (Block != 0xFFFFFFFFu); I++)
            {
                if (!Visited.Add(Block))
                    break;
                long Offset = (long)Block * 512;
                if ((Offset < 0) || (Offset + 512 > DiskLength))
                    break;
                var Data = Reader(Offset, 512);
                if (Data == null)
                    break;
                if (ReadU32BE(Data, 0) != 0x50415254u)
                    break;
                if (!AmigaChecksumValid(Data))
                    break;

                uint Next = ReadU32BE(Data, 16);
                uint Low = ReadU32BE(Data, 164);
                uint High = ReadU32BE(Data, 168);
                if ((Low <= High) && ((long)Low <= long.MaxValue / CylBlocks))
                {
                    long Start = (long)Low * CylBlocks;
                    long Count = ((long)High - Low + 1) * CylBlocks;
                    if ((Start >= 0) && (Start < DiskSectors) && (Count > 0))
                    {
                        string Name = ReadAmigaBstr(Data, 36, 32);
                        Name = UniquePartitionName(Parts, Name, "partition" + (Parts.Count + 1));
                        Parts.Add(new DiskPartition
                        {
                            Index = Parts.Count,
                            Name = Name,
                            StartLba = Start,
                            SectorCount = Count,
                            DeclaredSectorCount = Count,
                            BlockSize = 512
                        });
                    }
                }
                Block = Next;
            }

            if (Parts.Count == 0)
                return false;
            Partitions.AddRange(Parts);
            return true;
        }

        // ---- Atari ST (AHDI / ICD / XGM) ----

        private static bool AtariIsAlnum(byte B) =>
            ((B >= (byte)'A') && (B <= (byte)'Z')) ||
            ((B >= (byte)'a') && (B <= (byte)'z')) ||
            ((B >= (byte)'0') && (B <= (byte)'9'));

        private static bool AtariReadEntry(byte[] Data, int Offset, out long Start, out long Size, out string Id)
        {
            Start = 0;
            Size = 0;
            Id = "";
            if ((Data[Offset] & 1) == 0)
                return false;
            byte I0 = Data[Offset + 1];
            byte I1 = Data[Offset + 2];
            byte I2 = Data[Offset + 3];
            if (!AtariIsAlnum(I0) || !AtariIsAlnum(I1) || !AtariIsAlnum(I2))
                return false;
            Id = new string(new char[] { (char)I0, (char)I1, (char)I2 });
            Start = ReadU32BE(Data, Offset + 4);
            Size = ReadU32BE(Data, Offset + 8);
            long End = Start + Size;
            return (End >= Start) && (Start > 0) && (Size > 0);
        }

        private static bool AtariInDisk(long Start, long Size, long DiskSectors)
        {
            long End = Start + Size;
            return (Start > 0) && (Size > 0) && (Start <= DiskSectors) &&
                   (Size <= DiskSectors) && (End > 0) && (End <= DiskSectors);
        }

        private static bool AtariKnownIcdId(string Id) =>
            (Id == "BGM") || (Id == "GEM") || (Id == "LNX") ||
            (Id == "SWP") || (Id == "RAW");

        private static bool AtariUsed(byte[] Data, int Offset) =>
            (Data[Offset] & 1) != 0;

        private bool TryParseAtari()
        {
            if (DiskLength < 512)
                return false;

            var Root = Reader(0, 512);
            if (Root == null)
                return false;

            long DiskSectors = DiskLength / 512;
            long HdSize = ReadU32BE(Root, 450);
            if ((HdSize < 2) || (HdSize > DiskSectors))
                return false;

            uint BslStart = ReadU32BE(Root, 502);
            uint BslCount = ReadU32BE(Root, 506);
            if ((BslStart != 0) || (BslCount != 0))
            {
                long BslEnd = (long)BslStart + BslCount;
                if ((BslStart == 0) || (BslCount == 0) ||
                    (BslStart > HdSize) || (BslCount > HdSize) ||
                    (BslEnd <= 0) || (BslEnd > HdSize))
                    return false;
            }
            AtariBslStart = BslStart;
            AtariBslCount = BslCount;

            int ValidPrimary = 0;
            int XgmCount = 0;
            int XgmSlot = -1;
            for (int I = 0; I < 4; I++)
            {
                int Offset = 454 + I * 12;
                if (!AtariUsed(Root, Offset))
                    continue;
                if (!AtariReadEntry(Root, Offset, out long Start, out long Size, out string Id) ||
                    !AtariInDisk(Start, Size, HdSize))
                    return false;
                ValidPrimary++;
                if (Id == "XGM")
                {
                    XgmCount++;
                    XgmSlot = I;
                }
            }
            if ((ValidPrimary == 0) || (XgmCount > 1) || ((XgmCount == 1) && (XgmSlot == 0)))
                return false;

            var Parts = new List<DiskPartition>();
            bool HasXgm = (XgmCount == 1);

            if (HasXgm)
            {
                AtariXgm = true;
                int PrimaryCount = 0;
                long ExtStart = 0;
                for (int I = 0; I < 4; I++)
                {
                    int Offset = 454 + I * 12;
                    if (!AtariUsed(Root, Offset))
                        continue;
                    AtariReadEntry(Root, Offset, out long Start, out long Size, out string Id);
                    if (Id == "XGM")
                    {
                        ExtStart = Start;
                        continue;
                    }
                    PrimaryCount++;
                    AddDiskSlice(Parts, "partition" + (Parts.Count + 1), Start, Size, 512);
                    Parts[Parts.Count - 1].TypeName = Id;
                }
                AtariXgmPrimaryCount = PrimaryCount;

                var Visited = new HashSet<long>();
                long ArsLba = ExtStart;
                for (int Guard = 0; (Guard < 64) && (ArsLba >= 0) && (ArsLba < DiskSectors); Guard++)
                {
                    if (!Visited.Add(ArsLba))
                        break;
                    var Ars = Reader(ArsLba * 512, 512);
                    if (Ars == null)
                        break;
                    if (!AtariUsed(Ars, 0))
                        break;
                    if (AtariReadEntry(Ars, 0, out long RelStart, out long Size, out string Id))
                    {
                        long ActualStart = ArsLba + RelStart;
                        if ((ActualStart >= 0) && (ActualStart < DiskSectors) && (Size > 0))
                        {
                            AddDiskSlice(Parts, "partition" + (Parts.Count + 1),
                                ActualStart, Size, 512);
                            Parts[Parts.Count - 1].TypeName = Id;
                            Parts[Parts.Count - 1].IsLogical = true;
                        }
                    }
                    if (!AtariUsed(Ars, 12))
                        break;
                    if (!AtariReadEntry(Ars, 12, out long NextRel, out long NextSize, out string NextId) ||
                        (NextId != "XGM"))
                        break;
                    long NextArs = ExtStart + NextRel;
                    if ((NextArs < 0) || (NextArs >= DiskSectors) || (NextArs == ArsLba))
                        break;
                    ArsLba = NextArs;
                }
            }
            else
            {
                for (int I = 0; I < 4; I++)
                {
                    int Offset = 454 + I * 12;
                    if (!AtariUsed(Root, Offset))
                        continue;
                    AtariReadEntry(Root, Offset, out long Start, out long Size, out string Id);
                    AddDiskSlice(Parts, "partition" + (Parts.Count + 1), Start, Size, 512);
                    Parts[Parts.Count - 1].TypeName = Id;
                }

                const int IcdOffset = 0x156;
                bool HasIcd = AtariUsed(Root, IcdOffset) &&
                    AtariReadEntry(Root, IcdOffset, out long IcdStart0, out long IcdSize0, out string IcdId0) &&
                    AtariInDisk(IcdStart0, IcdSize0, HdSize) &&
                    AtariKnownIcdId(IcdId0);
                if (HasIcd)
                {
                    for (int I = 0; I < 8; I++)
                    {
                        int Offset = IcdOffset + I * 12;
                        if (!AtariUsed(Root, Offset))
                            continue;
                        if (!AtariReadEntry(Root, Offset, out long Start, out long Size, out string Id) ||
                            !AtariKnownIcdId(Id) || !AtariInDisk(Start, Size, HdSize))
                            return false;
                        AddDiskSlice(Parts, "partition" + (Parts.Count + 1), Start, Size, 512);
                        Parts[Parts.Count - 1].TypeName = Id;
                    }
                }
            }

            if (Parts.Count == 0)
                return false;
            Partitions.AddRange(Parts);
            return true;
        }

        private static void AddDiskSlice(List<DiskPartition> Parts, string Name,
            long StartLba, long SectorCount, int BlockSize)
        {
            Parts.Add(new DiskPartition
            {
                Index = Parts.Count,
                Name = UniquePartitionName(Parts, Name, "partition" + (Parts.Count + 1)),
                StartLba = StartLba,
                SectorCount = SectorCount,
                DeclaredSectorCount = SectorCount,
                BlockSize = BlockSize
            });
        }

        // ---- NEC PC-98 ----

        private static bool IsPc98UnusedEntry(byte[] Data, int Offset)
        {
            for (int I = 0; I < 16; I++)
            {
                if (I == 2 || I == 3)
                    continue;
                if (Data[Offset + I] != 0)
                    return false;
            }
            return true;
        }

        private static string ReadPc98Name(byte[] Data, int Offset)
        {
            var Sb = new StringBuilder();
            for (int I = 0; I < 16; I++)
            {
                byte B = Data[Offset + I];
                if (B == 0)
                    break;
                Sb.Append((B >= 0x20 && B < 0x7F) ? (char)B : ' ');
            }
            return Sb.ToString().Trim();
        }

        private bool TryParsePc98()
        {
            if (DiskLength < 1024)
                return false;
            var Table = Reader(0, 1024);
            if (Table == null)
                return false;
            if (ReadU16LE(Table, 510) != 0xAA55)
                return false;

            bool Ipl = ((Table[4] == 'I') && (Table[5] == 'P') &&
                        (Table[6] == 'L') && (Table[7] == '1')) ||
                       MatchesAscii(Table, 4, "Linux 98") ||
                       MatchesAscii(Table, 4, "GRUB/98 ");

            if (!Ipl)
                return false;

            bool AnyUsed = false;
            for (int I = 0; I < 16; I++)
            {
                if (!IsPc98UnusedEntry(Table, 512 + I * 32))
                {
                    AnyUsed = true;
                    break;
                }
            }
            if (!AnyUsed)
                return false;

            long DiskSectors = DiskLength / 512;
            int[][] Candidates =
            {
                new[] { 8, 17 },
                new[] { 4, 17 },
                new[] { 2, 17 },
                new[] { 16, 17 },
                new[] { 4, 32 },
                new[] { 8, 32 },
                new[] { 16, 32 },
                new[] { 16, 63 },
                new[] { 255, 63 }
            };

            int BestHeads = 0;
            int BestSectors = 0;
            foreach (var Cand in Candidates)
            {
                int H = Cand[0];
                int S = Cand[1];
                if (!Pc98GeometryFits(Table, H, S, DiskSectors, out long MaxEnd))
                    continue;
                BestHeads = H;
                BestSectors = S;
                break;
            }
            if (BestHeads == 0)
                return false;

            var Parts = new List<DiskPartition>();
            for (int I = 0; I < 16; I++)
            {
                int Base = 512 + I * 32;
                if (IsPc98UnusedEntry(Table, Base))
                    continue;
                long Start = Pc98ChsToLba(Table, Base + 8, BestHeads, BestSectors);
                long End = Pc98EndToLba(Table, Base, BestHeads, BestSectors);
                if ((Start < 0) || (End < Start) || (Start >= DiskSectors))
                    continue;
                long Count = End - Start + 1;
                string Name = ReadPc98Name(Table, Base + 16);
                Name = UniquePartitionName(Parts, Name, "partition" + (I + 1));
                Parts.Add(new DiskPartition
                {
                    Index = I,
                    Name = Name,
                    TypeCode = ((uint)Table[Base] << 8) | Table[Base + 1],
                    StartLba = Start,
                    SectorCount = Count,
                    DeclaredSectorCount = Count,
                    BlockSize = 512
                });
            }

            if (Parts.Count == 0)
                return false;
            Partitions.AddRange(Parts);
            return true;
        }

        private static bool MatchesAscii(byte[] Data, int Offset, string Text)
        {
            if (Offset + Text.Length > Data.Length)
                return false;
            for (int I = 0; I < Text.Length; I++)
                if (Data[Offset + I] != (byte)Text[I])
                    return false;
            return true;
        }

        private static long Pc98ChsToLba(byte[] Data, int ChsOffset, int Heads, int Sectors)
        {
            int Sector = Data[ChsOffset];
            int Head = Data[ChsOffset + 1];
            int Cyl = Data[ChsOffset + 2] | (Data[ChsOffset + 3] << 8);
            return ((long)Cyl * Heads + Head) * Sectors + Sector;
        }

        private static long Pc98EndToLba(byte[] Data, int EntryBase, int Heads, int Sectors)
        {
            int EndSector = Data[EntryBase + 12];
            int EndHead = Data[EntryBase + 13];
            int EndCyl = Data[EntryBase + 14] | (Data[EntryBase + 15] << 8);
            if ((EndHead == 0) && (EndSector == 0))
                return ((long)EndCyl * Heads + (Heads - 1)) * Sectors + (Sectors - 1);
            return ((long)EndCyl * Heads + EndHead) * Sectors + EndSector;
        }

        private static bool Pc98GeometryFits(byte[] Table, int Heads, int Sectors,
            long DiskSectors, out long MaxEnd)
        {
            MaxEnd = 0;
            bool Any = false;
            for (int I = 0; I < 16; I++)
            {
                int Base = 512 + I * 32;
                if (IsPc98UnusedEntry(Table, Base))
                    continue;
                Any = true;
                int IplSect = Table[Base + 4];
                int IplHead = Table[Base + 5];
                int IplCyl = Table[Base + 6] | (Table[Base + 7] << 8);
                int StartSect = Table[Base + 8];
                int StartHead = Table[Base + 9];
                int StartCyl = Table[Base + 10] | (Table[Base + 11] << 8);
                int EndSect = Table[Base + 12];
                int EndHead = Table[Base + 13];
                int EndCyl = Table[Base + 14] | (Table[Base + 15] << 8);
                if ((IplSect >= Sectors) || (IplHead >= Heads) ||
                    (StartSect >= Sectors) || (StartHead >= Heads))
                    return false;
                if (!((EndHead == 0) && (EndSect == 0)))
                {
                    if ((EndSect >= Sectors) || (EndHead >= Heads))
                        return false;
                }
                long Start = Pc98ChsToLba(Table, Base + 8, Heads, Sectors);
                long End = Pc98EndToLba(Table, Base, Heads, Sectors);
                if ((Start < 0) || (End < Start) || (Start >= DiskSectors) || (End >= DiskSectors))
                    return false;
                if (End > MaxEnd)
                    MaxEnd = End;
                if (StartCyl < 0)
                    return false;
                if (IplCyl < 0)
                    return false;
            }
            return Any;
        }

        // ---- AIX LVM (VGDA/PVD/LVD) ----

        private bool TryParseAixLvm()
        {
            if (DiskLength < 8 * 512)
                return false;
            var Lvm = Reader(7 * 512, 512);
            if (Lvm == null)
                return false;
            if ((Lvm[0] != (byte)'_') || (Lvm[1] != (byte)'L') ||
                (Lvm[2] != (byte)'V') || (Lvm[3] != (byte)'M'))
                return false;
            if (ReadU16BE(Lvm, 60) != 1)
                return false;

            int PpSizeLog = ReadU16BE(Lvm, 46);
            if ((PpSizeLog < 9) || (PpSizeLog > 30))
                return false;
            long PpBlocks = (1u << PpSizeLog) / 512u;
            if (PpBlocks <= 0)
                return false;

            long VgdaLen = ReadU32BE(Lvm, 24);
            long VgdaLba = ReadU32BE(Lvm, 28);
            if ((VgdaLba <= 0) || ((VgdaLba + 1) * 512 > DiskLength))
                return false;
            var Vgda = Reader(VgdaLba * 512, 512);
            if (Vgda == null)
                return false;

            int NumLvs = ReadU16BE(Vgda, 24);
            if ((NumLvs <= 0) || (NumLvs > 256))
                return false;

            var Lvd = Reader((VgdaLba + 1) * 512, 512);
            if (Lvd == null)
                return false;

            int[] PpsPerLv = new int[256];
            int FoundLvs = 0;
            for (int I = 0; (I < 16) && (FoundLvs < NumLvs); I++)
            {
                int NumLps = ReadU16BE(Lvd, I * 32 + 14);
                PpsPerLv[I] = NumLps;
                if (NumLps > 0)
                    FoundLvs++;
            }

            long LvnLba = VgdaLba + VgdaLen - 33;
            long PvdLba = VgdaLba + 17;
            const int PvdSize = 32 + 1016 * 32;
            const int LvnSize = 256 * 64;
            if ((LvnLba < 0) || (PvdLba < 0))
                return false;
            if ((LvnLba * 512 + LvnSize > DiskLength) ||
                (PvdLba * 512 + PvdSize > DiskLength))
                return false;

            var Lvn = Reader(LvnLba * 512, LvnSize);
            var Pvd = Reader(PvdLba * 512, PvdSize);
            if ((Lvn == null) || (Pvd == null))
                return false;

            int NumPps = ReadU16BE(Pvd, 16);
            if (NumPps > 1016)
                NumPps = 1016;
            long PsnPart1 = ReadU32BE(Pvd, 20);
            long DiskSectors = DiskLength / 512;

            var Parts = new List<DiskPartition>();
            bool[] Added = new bool[256];
            int CurLv = -1;
            int NextLp = 1;
            for (int I = 0; I < NumPps; I++)
            {
                int Base = 32 + I * 32;
                int LpIx = ReadU16BE(Pvd, Base + 6);
                if (LpIx == 0)
                {
                    NextLp = 1;
                    continue;
                }
                int LvIx = (int)ReadU16BE(Pvd, Base) - 1;
                if ((LvIx < 0) || (LvIx >= 256))
                {
                    CurLv = -1;
                    continue;
                }
                if (LpIx == 1)
                {
                    CurLv = LvIx;
                    NextLp = 1;
                }
                else if ((LvIx != CurLv) || (LpIx != NextLp))
                {
                    NextLp = 1;
                    continue;
                }

                int PerLv = PpsPerLv[LvIx];
                if ((PerLv > 0) && (LpIx == PerLv))
                {
                    long Start = ((long)I + 1 - LpIx) * PpBlocks + PsnPart1;
                    long Size = (long)PerLv * PpBlocks;
                    if ((Start >= 0) && (Start < DiskSectors) && (Size > 0) && !Added[LvIx])
                    {
                        Added[LvIx] = true;
                        string Name = ReadAscii(Lvn, LvIx * 64, 64);
                        Name = UniquePartitionName(Parts, Name, "partition" + (LvIx + 1));
                        Parts.Add(new DiskPartition
                        {
                            Index = LvIx,
                            Name = Name,
                            StartLba = Start,
                            SectorCount = Size,
                            DeclaredSectorCount = Size,
                            BlockSize = 512
                        });
                    }
                    NextLp = 1;
                }
                else
                    NextLp++;
            }

            if (Parts.Count == 0)
                return false;
            Partitions.AddRange(Parts);
            return true;
        }
    }
}
