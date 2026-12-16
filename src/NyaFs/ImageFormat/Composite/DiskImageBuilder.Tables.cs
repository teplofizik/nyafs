using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.ImageFormat.Composite
{
    public static partial class DiskImageBuilder
    {
        private static void WriteBE16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)(Value >> 8);
            Data[Offset + 1] = (byte)Value;
        }

        private static void WriteBE32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)(Value >> 24);
            Data[Offset + 1] = (byte)(Value >> 16);
            Data[Offset + 2] = (byte)(Value >> 8);
            Data[Offset + 3] = (byte)Value;
        }

        private static void WriteLE16(byte[] Data, int Offset, ushort Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
        }

        private static void WriteLE32(byte[] Data, int Offset, uint Value)
        {
            Data[Offset] = (byte)Value;
            Data[Offset + 1] = (byte)(Value >> 8);
            Data[Offset + 2] = (byte)(Value >> 16);
            Data[Offset + 3] = (byte)(Value >> 24);
        }

        private static uint ReadBE32(byte[] Data, int Offset) =>
            ((uint)Data[Offset] << 24) | ((uint)Data[Offset + 1] << 16) |
            ((uint)Data[Offset + 2] << 8) | Data[Offset + 3];

        private static void PutAsciiField(byte[] Data, int Offset, int MaxLen, string Text, bool SpacePad = false)
        {
            if (SpacePad)
            {
                for (int I = 0; I < MaxLen; I++)
                    Data[Offset + I] = (byte)' ';
            }

            var S = Text ?? "";
            int Count = 0;
            for (int I = 0; (I < S.Length) && (Count < MaxLen); I++)
            {
                char C = S[I];
                Data[Offset + Count++] = (C >= 0x20 && C < 0x7F) ? (byte)C : (byte)'_';
            }
        }

        private static string CleanAsciiName(string Name, string Fallback, int MaxLen)
        {
            var Sb = new StringBuilder();
            var S = Name ?? "";
            for (int I = 0; (I < S.Length) && (Sb.Length < MaxLen); I++)
            {
                char C = S[I];
                Sb.Append((C >= 0x20 && C < 0x7F) ? C : '_');
            }
            var Result = Sb.ToString().Trim();
            if (Result.Length == 0)
                Result = Fallback ?? "";
            return Result;
        }

        private static long Gcd(long A, long B)
        {
            A = Math.Abs(A);
            B = Math.Abs(B);
            while (B != 0)
            {
                long T = A % B;
                A = B;
                B = T;
            }
            return A;
        }

        private static bool IsPowerOfTwo(long Value) =>
            (Value > 0) && ((Value & (Value - 1)) == 0);

        private static void FinishAmigaBlock(byte[] Data, int Offset)
        {
            uint Sum = 0;
            for (int I = 0; I < 64; I++)
                Sum += ReadBE32(Data, Offset + I * 4);
            WriteBE32(Data, Offset + 8, unchecked(0u - Sum));
        }

        private static bool BuildTableHeader(string Table, List<Part> Parts, long Total,
            ImageBuildNode Root, int SectorBytes, out byte[] Header,
            out List<TableExtraWrite> ExtraWrites, out long FinalTotal, out string Error)
        {
            Header = null;
            ExtraWrites = new List<TableExtraWrite>();
            FinalTotal = Total;
            Error = null;

            switch (Table)
            {
                case "mbr":
                    return BuildMbrHeader(Parts, SectorBytes, out Header, out ExtraWrites, out Error);
                case "mac":
                    return BuildApmHeader(Parts, Total, Root, out Header, out FinalTotal, out Error);
                case "bsd":
                    return BuildBsdHeader(Parts, Total, out Header, out FinalTotal, out Error);
                case "sun":
                    return BuildSunHeader(Parts, Total, Root, out Header, out FinalTotal, out Error);
                case "dvh":
                    return BuildDvhHeader(Parts, Total, out Header, out FinalTotal, out Error);
                case "amiga":
                    return BuildAmigaHeader(Parts, Total, out Header, out FinalTotal, out Error);
                case "atari":
                    return BuildAtariHeader(Parts, Total, Root, out Header, out ExtraWrites, out FinalTotal, out Error);
                case "pc98":
                    return BuildPc98Header(Parts, Total, Root, out Header, out FinalTotal, out Error);
                case "aix":
                    return BuildAixHeader(Parts, Total, out Header, out FinalTotal, out Error);
                default:
                    Error = $"Unsupported disk table '{Table}'";
                    return false;
            }
        }

        // ---- Apple Partition Map ----

        private static void WriteApmEntry(byte[] Header, int EntryBlock, int BlockSize, int MapCount,
            long StartBlock, long BlockCount, string Name, string Type, uint Status)
        {
            int Offset = EntryBlock * BlockSize;
            WriteBE16(Header, Offset + 0, 0x504D);
            WriteBE32(Header, Offset + 4, (uint)MapCount);
            WriteBE32(Header, Offset + 8, (uint)StartBlock);
            WriteBE32(Header, Offset + 12, (uint)BlockCount);
            PutAsciiField(Header, Offset + 16, 32, Name);
            PutAsciiField(Header, Offset + 48, 32, Type);
            WriteBE32(Header, Offset + 80, 0);
            WriteBE32(Header, Offset + 84, (uint)BlockCount);
            WriteBE32(Header, Offset + 88, Status);
        }

        private static bool BuildApmHeader(List<Part> Parts, long Total, ImageBuildNode Root,
            out byte[] Header, out long FinalTotal, out string Error)
        {
            Header = null;
            Error = null;
            FinalTotal = Total;

            if (Parts.Count == 0)
            {
                Error = "Apple Partition Map requires at least one partition";
                return false;
            }
            if (Parts.Count > 1024)
            {
                Error = "Apple Partition Map supports at most 1024 partitions";
                return false;
            }

            long BlockSize = Option(Root, "block-size", 512) ?? 512;
            if ((BlockSize < 512) || (BlockSize > 65536) ||
                ((BlockSize % 512) != 0) || !IsPowerOfTwo(BlockSize))
            {
                Error = "Apple Partition Map block-size must be a power of two between 512 and 65536";
                return false;
            }

            FinalTotal = RoundUp(Total, BlockSize);
            long TotalBlocks = FinalTotal / BlockSize;
            if (TotalBlocks > 0xFFFFFFFFL)
            {
                Error = "Disk is too large for Apple Partition Map addressing";
                return false;
            }

            var Starts = new long[Parts.Count];
            var Counts = new long[Parts.Count];
            for (int I = 0; I < Parts.Count; I++)
            {
                var Part = Parts[I];
                if ((Part.Offset % BlockSize) != 0 || (Part.Size % BlockSize) != 0)
                {
                    Error = $"Partition '{Part.Name}' must be aligned to the APM block size ({BlockSize} bytes)";
                    return false;
                }
                long Start = Part.Offset / BlockSize;
                long Count = Part.Size / BlockSize;
                if ((Start <= 0) || (Count <= 0) ||
                    ((Start + Count) > TotalBlocks) ||
                    (Start > 0xFFFFFFFFL) || (Count > 0xFFFFFFFFL))
                {
                    Error = $"Partition '{Part.Name}' does not fit into the Apple Partition Map area";
                    return false;
                }
                Starts[I] = Start;
                Counts[I] = Count;
            }

            var Order = new List<int>();
            for (int I = 0; I < Parts.Count; I++)
                Order.Add(I);
            Order.Sort((A, B) => Starts[A].CompareTo(Starts[B]));

            long MapBlocks = 63;
            int EntryCount = 0;
            var GapStarts = new List<long>();
            var GapCounts = new List<long>();
            for (int Iter = 0; Iter < 4; Iter++)
            {
                GapStarts.Clear();
                GapCounts.Clear();
                long Cursor = 1 + MapBlocks;
                foreach (var Index in Order)
                {
                    if (Starts[Index] < Cursor)
                    {
                        Error = $"Partition '{Parts[Index].Name}' overlaps the Apple Partition Map area or another partition";
                        return false;
                    }
                    if (Starts[Index] > Cursor)
                    {
                        GapStarts.Add(Cursor);
                        GapCounts.Add(Starts[Index] - Cursor);
                    }
                    Cursor = Starts[Index] + Counts[Index];
                }
                if (Cursor < TotalBlocks)
                {
                    GapStarts.Add(Cursor);
                    GapCounts.Add(TotalBlocks - Cursor);
                }
                else if (Cursor > TotalBlocks)
                {
                    Error = "Partitions extend beyond the end of the disk";
                    return false;
                }

                EntryCount = 1 + Parts.Count + GapStarts.Count;
                long NewMapBlocks = RoundUp(EntryCount + 1L, 64L) - 1L;
                if (NewMapBlocks == MapBlocks)
                    break;
                MapBlocks = NewMapBlocks;
                if (Iter == 3)
                {
                    Error = "Cannot stabilize the Apple Partition Map size";
                    return false;
                }
            }

            if (EntryCount > MapBlocks)
            {
                Error = "Apple Partition Map entries do not fit into the partition map";
                return false;
            }

            var H = new byte[(int)((1 + MapBlocks) * BlockSize)];
            WriteBE16(H, 0, 0x4552);
            WriteBE16(H, 2, (ushort)BlockSize);
            WriteBE32(H, 4, (uint)TotalBlocks);
            WriteBE16(H, 16, 0); // driver_count

            int EntryBlock = 1;
            WriteApmEntry(H, EntryBlock++, (int)BlockSize, EntryCount, 1, MapBlocks,
                "Apple", "Apple_partition_map", 0);

            for (int I = 0; I < Parts.Count; I++)
            {
                var Part = Parts[I];
                string Name = CleanAsciiName(Part.Name, "partition" + (I + 1), 31);
                string Type = CleanAsciiName(Part.MacType, "Apple_UNIX_SVR2", 31);
                WriteApmEntry(H, EntryBlock++, (int)BlockSize, EntryCount,
                    Starts[I], Counts[I], Name, Type, Part.ApmStatus);
            }

            string FreeName = CleanAsciiName(Get(Root, "mac-free-name", "Extra"), "Extra", 31);
            for (int I = 0; I < GapStarts.Count; I++)
            {
                WriteApmEntry(H, EntryBlock++, (int)BlockSize, EntryCount,
                    GapStarts[I], GapCounts[I], FreeName, "Apple_Free", 0);
            }

            Header = H;
            return true;
        }

        // ---- BSD disklabel ----

        private static bool BuildBsdHeader(List<Part> Parts, long Total,
            out byte[] Header, out long FinalTotal, out string Error)
        {
            Header = null;
            Error = null;
            FinalTotal = Total;

            if (Parts.Count == 0)
            {
                Error = "BSD disklabel requires at least one partition";
                return false;
            }
            if (Parts.Count > 16)
            {
                Error = "BSD disklabel supports at most 16 partitions";
                return false;
            }

            const int L = 64;
            const uint Magic = 0x82564557u;
            var H = new byte[Sector];
            long TotalSectors = Total / Sector;
            if (TotalSectors < 1)
            {
                Error = "Disk is too small for a BSD disklabel";
                return false;
            }

            WriteLE32(H, L + 0, Magic);
            WriteLE32(H, L + 40, 512);
            WriteLE32(H, L + 44, 63);
            WriteLE32(H, L + 48, 255);
            long Cylinders = Math.Max(1L, (TotalSectors + (63L * 255L) - 1) / (63L * 255L));
            if (Cylinders > 0xFFFFFFFFL)
                Cylinders = 0xFFFFFFFFL;
            WriteLE32(H, L + 52, (uint)Cylinders);
            WriteLE32(H, L + 56, 63 * 255);
            WriteLE32(H, L + 60, (uint)Math.Min(TotalSectors, 0xFFFFFFFFL));
            WriteLE32(H, L + 132, Magic);
            WriteLE16(H, L + 138, (ushort)Parts.Count);
            WriteLE32(H, L + 140, 8192);
            WriteLE32(H, L + 144, 8192);

            for (int I = 0; I < Parts.Count; I++)
            {
                var Part = Parts[I];
                if ((Part.Offset % Sector) != 0 || (Part.Size % Sector) != 0 ||
                    (Part.Offset < Sector) || (Part.Offset / Sector > 0xFFFFFFFFL) ||
                    (Part.Size / Sector > 0xFFFFFFFFL))
                {
                    Error = $"Partition '{Part.Name}' does not fit into a BSD disklabel";
                    return false;
                }

                int Base = L + 148 + I * 16;
                WriteLE32(H, Base + 0, (uint)(Part.Size / Sector));
                WriteLE32(H, Base + 4, (uint)(Part.Offset / Sector));
                WriteLE32(H, Base + 8, 0);
                H[Base + 12] = Part.BsdType;
                H[Base + 13] = 0;
                WriteLE16(H, Base + 14, 0);
            }

            ushort Xor = 0;
            int End = L + 148 + Parts.Count * 16;
            for (int O = L; O < End; O += 2)
                Xor ^= (ushort)(H[O] | (H[O + 1] << 8));
            WriteLE16(H, L + 136, Xor);

            Header = H;
            return true;
        }

        // ---- Sun VTOC ----

        private static bool BuildSunHeader(List<Part> Parts, long Total, ImageBuildNode Root,
            out byte[] Header, out long FinalTotal, out string Error)
        {
            Header = null;
            Error = null;
            FinalTotal = Total;

            if (Parts.Count == 0)
            {
                Error = "Sun VTOC requires at least one partition";
                return false;
            }
            if (Parts.Count > 8)
            {
                Error = "Sun VTOC supports at most 8 partitions";
                return false;
            }

            bool HasHeads = (Root != null) && Root.Options.ContainsKey("sun-heads");
            bool HasSectors = (Root != null) && Root.Options.ContainsKey("sun-sectors");
            if (HasHeads != HasSectors)
            {
                Error = "sun-heads and sun-sectors must be specified together";
                return false;
            }
            long HeadsOption = 0;
            long SectorsOption = 0;
            if (HasHeads)
            {
                HeadsOption = Option(Root, "sun-heads", null) ?? -1;
                SectorsOption = Option(Root, "sun-sectors", null) ?? -1;
                if ((HeadsOption < 1) || (HeadsOption > 65535) ||
                    (SectorsOption < 1) || (SectorsOption > 65535))
                {
                    Error = "Sun VTOC geometry must have 1..65535 heads and 1..65535 sectors";
                    return false;
                }
            }

            long G = 0;
            for (int I = 0; I < Parts.Count; I++)
            {
                var Part = Parts[I];
                if ((Part.Offset % Sector) != 0 || (Part.Size % Sector) != 0 ||
                    (Part.Offset / Sector) <= 0 || (Part.Size / Sector) <= 0)
                {
                    Error = $"Partition '{Part.Name}' has an invalid offset or size";
                    return false;
                }
                G = Gcd(G, Part.Offset / Sector);
            }
            if (G <= 0)
                G = 1;

            long Spc;
            int NTracks;
            int NSect;
            if (HasHeads)
            {
                Spc = HeadsOption * SectorsOption;
                NTracks = (int)HeadsOption;
                NSect = (int)SectorsOption;
            }
            else
            {
                if (G > 65535L * 65535L)
                {
                    Error = "Sun VTOC partition alignment is too large";
                    return false;
                }
                Spc = G;
                NTracks = 0;
                NSect = 0;
                int[] Prefer = { 64, 32, 16, 8, 4, 2, 1 };
                for (int I = 0; (I < Prefer.Length) && (NTracks == 0); I++)
                {
                    long T = Prefer[I];
                    if (((Spc % T) == 0) && (Spc / T >= 1) && (Spc / T <= 65535))
                    {
                        NTracks = (int)T;
                        NSect = (int)(Spc / T);
                    }
                }
                for (long T = 2; (T <= 65535) && (NTracks == 0); T++)
                {
                    if ((Spc % T) == 0)
                    {
                        long S = Spc / T;
                        if ((S >= 1) && (S <= 65535))
                        {
                            NTracks = (int)T;
                            NSect = (int)S;
                        }
                    }
                }
                if ((NTracks <= 0) || (NSect <= 0))
                {
                    Error = "Cannot factor the Sun VTOC cylinder size into tracks and sectors";
                    return false;
                }
            }

            FinalTotal = RoundUp(Total, Spc * Sector);
            long TotalSectors = FinalTotal / Sector;
            if ((TotalSectors > 0xFFFFFFFFL) || ((TotalSectors % Spc) != 0))
            {
                Error = "Disk is too large for a Sun VTOC";
                return false;
            }
            long Cylinders = TotalSectors / Spc;
            if (Cylinders > 65535L)
            {
                Error = "Sun VTOC supports at most 65535 cylinders; align partitions to a larger cylinder size";
                return false;
            }

            var H = new byte[Sector];
            PutAsciiField(H, 0, 127, "NyaImageTool Sun disklabel");
            WriteBE32(H, 128, 1);
            PutAsciiField(H, 132, 8, "NyaDisk");
            WriteBE16(H, 140, 8);
            WriteBE32(H, 188, 0x600DDEEE);
            WriteBE16(H, 420, 5400);
            WriteBE16(H, 422, (ushort)Cylinders);
            WriteBE16(H, 430, 1);
            WriteBE16(H, 432, (ushort)Cylinders);
            WriteBE16(H, 436, (ushort)NTracks);
            WriteBE16(H, 438, (ushort)NSect);
            WriteBE16(H, 508, 0xDABE);

            bool HasWholeDiskSlot = Parts.Count <= 2;
            for (int Slot = 0; Slot < 8; Slot++)
            {
                long StartCyl = 0;
                long NumSectors = 0;
                byte Id = 0;
                if ((Slot == 2) && HasWholeDiskSlot)
                {
                    Id = 0x05;
                    StartCyl = 0;
                    NumSectors = TotalSectors;
                }
                else
                {
                    int PartIndex = (Slot < 2) ? Slot : (Slot - 1);
                    // When the whole-disk slot is absent user partitions occupy
                    // slots 0..Parts.Count-1.
                    if (!HasWholeDiskSlot)
                        PartIndex = Slot;
                    if ((PartIndex < 0) || (PartIndex >= Parts.Count))
                        continue;

                    var Part = Parts[PartIndex];
                    long StartSector = Part.Offset / Sector;
                    long Count = Part.Size / Sector;
                    if ((StartSector % Spc) != 0)
                    {
                        Error = $"Partition '{Part.Name}' is not aligned to a Sun VTOC cylinder ({Spc} sectors)";
                        return false;
                    }
                    if ((StartSector + Count) > TotalSectors)
                    {
                        Error = $"Partition '{Part.Name}' extends beyond the end of the disk";
                        return false;
                    }
                    if ((StartSector / Spc) > 0xFFFFFFFFL || Count > 0xFFFFFFFFL)
                    {
                        Error = $"Partition '{Part.Name}' does not fit into Sun VTOC addressing";
                        return false;
                    }
                    if (Part.SunType == 0x05)
                    {
                        Error = $"Partition '{Part.Name}' uses the reserved Sun whole-disk type 0x05";
                        return false;
                    }
                    Id = Part.SunType;
                    StartCyl = StartSector / Spc;
                    NumSectors = Count;
                }

                if (Id == 0)
                    continue;
                H[142 + Slot * 4 + 1] = Id;
                WriteBE32(H, 444 + Slot * 8, (uint)StartCyl);
                WriteBE32(H, 444 + Slot * 8 + 4, (uint)NumSectors);
            }

            ushort Xor = 0;
            for (int I = 0; I < 510; I += 2)
                Xor ^= (ushort)((H[I] << 8) | H[I + 1]);
            WriteBE16(H, 510, Xor);

            Header = H;
            return true;
        }

        // ---- SGI Disk Volume Header ----

        private static bool BuildDvhHeader(List<Part> Parts, long Total,
            out byte[] Header, out long FinalTotal, out string Error)
        {
            Header = null;
            Error = null;
            FinalTotal = Total;

            if (Parts.Count == 0)
            {
                Error = "SGI DVH requires at least one partition";
                return false;
            }
            if (Parts.Count > 14)
            {
                Error = "SGI DVH supports at most 14 user partitions";
                return false;
            }

            long TotalSectors = Total / Sector;
            long FirstStart = long.MaxValue;
            for (int I = 0; I < Parts.Count; I++)
            {
                var Part = Parts[I];
                if ((Part.Offset % Sector) != 0 || (Part.Size % Sector) != 0)
                {
                    Error = $"Partition '{Part.Name}' has an invalid offset or size";
                    return false;
                }
                long Start = Part.Offset / Sector;
                long Count = Part.Size / Sector;
                if ((Start <= 0) || (Count <= 0) || ((Start + Count) > TotalSectors) ||
                    (Start > 0xFFFFFFFFL) || (Count > 0xFFFFFFFFL))
                {
                    Error = $"Partition '{Part.Name}' does not fit into the SGI DVH area";
                    return false;
                }
                if (Start < FirstStart)
                    FirstStart = Start;
            }

            if (TotalSectors <= 0 || TotalSectors > 0xFFFFFFFFL)
            {
                Error = "Disk size is not supported by SGI DVH";
                return false;
            }

            var H = new byte[Sector];
            WriteBE32(H, 0, 0x0BE5A941u);
            WriteBE16(H, 4, 0xFFFF);
            WriteBE16(H, 6, 0xFFFF);
            WriteBE16(H, 28, (ushort)Math.Max(1L, Math.Min(65535L, TotalSectors / (63L * 16L))));
            WriteBE16(H, 32, 16);
            WriteBE16(H, 38, 63);
            WriteBE16(H, 40, 512);

            int[] Slots = { 0, 1, 2, 3, 4, 5, 6, 7, 9, 11, 12, 13, 14, 15 };
            for (int I = 0; I < Parts.Count; I++)
            {
                var Part = Parts[I];
                int Base = 312 + Slots[I] * 12;
                WriteBE32(H, Base + 0, (uint)(Part.Size / Sector));
                WriteBE32(H, Base + 4, (uint)(Part.Offset / Sector));
                WriteBE32(H, Base + 8, Part.DvhType);
            }

            long VolHdrBlocks = Math.Min(FirstStart, 4096L);
            if (VolHdrBlocks <= 0)
                VolHdrBlocks = 1;
            // Slot 8: volume header, slot 10: whole-volume pseudo-partition.
            WriteBE32(H, 312 + 8 * 12, (uint)VolHdrBlocks);
            WriteBE32(H, 312 + 8 * 12 + 4, 0);
            WriteBE32(H, 312 + 8 * 12 + 8, 0);
            WriteBE32(H, 312 + 10 * 12, (uint)TotalSectors);
            WriteBE32(H, 312 + 10 * 12 + 4, 0);
            WriteBE32(H, 312 + 10 * 12 + 8, 6);

            uint Sum = 0;
            for (int I = 0; I < 128; I++)
                Sum += ReadBE32(H, I * 4);
            WriteBE32(H, 504, unchecked(0u - Sum));

            Header = H;
            return true;
        }

        // ---- Amiga Rigid Disk Block ----

        private static bool BuildAmigaHeader(List<Part> Parts, long Total,
            out byte[] Header, out long FinalTotal, out string Error)
        {
            Header = null;
            Error = null;
            FinalTotal = Total;

            if (Parts.Count == 0)
            {
                Error = "Amiga RDB requires at least one partition";
                return false;
            }
            if (Parts.Count > 128)
            {
                Error = "Amiga RDB supports at most 128 partitions";
                return false;
            }

            long G = 0;
            for (int I = 0; I < Parts.Count; I++)
            {
                var Part = Parts[I];
                if ((Part.Offset % Sector) != 0 || (Part.Size % Sector) != 0)
                {
                    Error = $"Partition '{Part.Name}' has an invalid offset or size";
                    return false;
                }
                long Start = Part.Offset / Sector;
                long Count = Part.Size / Sector;
                if ((Start <= 0) || (Count <= 0))
                {
                    Error = $"Partition '{Part.Name}' has an invalid offset or size";
                    return false;
                }
                G = Gcd(G, Start);
                G = Gcd(G, Count);
            }
            if (G <= 0)
                G = 1;

            long CylBlocks = G & -G;
            if ((CylBlocks <= 0) || (CylBlocks > 0xFFFFFFFFL))
            {
                Error = "Amiga RDB cylinder size is not representable";
                return false;
            }

            long Heads = 1;
            if ((CylBlocks >= 16) && ((CylBlocks % 16) == 0))
                Heads = 16;
            else if ((CylBlocks >= 2) && ((CylBlocks % 2) == 0))
                Heads = 2;
            long Sectors = CylBlocks / Heads;
            if ((Sectors <= 0) || (Sectors > 0xFFFFFFFFL))
            {
                Error = "Amiga RDB geometry is not representable";
                return false;
            }

            FinalTotal = RoundUp(Total, CylBlocks * Sector);
            long TotalSectors = FinalTotal / Sector;
            if ((TotalSectors % CylBlocks) != 0)
            {
                Error = "Disk size is not aligned to the Amiga RDB cylinder size";
                return false;
            }
            long Cylinders = TotalSectors / CylBlocks;
            if (Cylinders <= 0 || Cylinders > 0xFFFFFFFFL)
            {
                Error = "Disk size is not supported by Amiga RDB";
                return false;
            }

            int BlockCount = 1 + Parts.Count;
            var LowCyIs = new long[Parts.Count];
            var HighCyIs = new long[Parts.Count];
            var Counts = new long[Parts.Count];
            for (int I = 0; I < Parts.Count; I++)
            {
                var Part = Parts[I];
                long Start = Part.Offset / Sector;
                long Count = Part.Size / Sector;
                if ((Start % CylBlocks) != 0 || (Count % CylBlocks) != 0)
                {
                    Error = $"Partition '{Part.Name}' is not aligned to the Amiga RDB cylinder size";
                    return false;
                }
                if (Start < BlockCount)
                {
                    Error = $"Partition '{Part.Name}' overlaps the Amiga RDB metadata blocks";
                    return false;
                }
                if ((Start + Count) > TotalSectors)
                {
                    Error = $"Partition '{Part.Name}' extends beyond the end of the disk";
                    return false;
                }
                long Low = Start / CylBlocks;
                long High = Low + (Count / CylBlocks) - 1;
                if ((Low > 0xFFFFFFFFL) || (High > 0xFFFFFFFFL) || (High >= Cylinders))
                {
                    Error = $"Partition '{Part.Name}' does not fit into Amiga RDB cylinders";
                    return false;
                }
                LowCyIs[I] = Low;
                HighCyIs[I] = High;
                Counts[I] = Count;
            }

            var H = new byte[BlockCount * Sector];

            // Rigid Disk Block at block 0.
            const int R = 0;
            WriteBE32(H, R + 0, 0x5244534Bu);
            WriteBE32(H, R + 4, 64);
            WriteBE32(H, R + 12, 0);
            WriteBE32(H, R + 16, 512);
            WriteBE32(H, R + 20, 0);
            WriteBE32(H, R + 24, 0xFFFFFFFFu);
            WriteBE32(H, R + 28, 1);
            WriteBE32(H, R + 32, 0xFFFFFFFFu);
            WriteBE32(H, R + 36, 0xFFFFFFFFu);
            WriteBE32(H, R + 40, 0xFFFFFFFFu);
            for (int I = 0; I < 5; I++)
                WriteBE32(H, R + 44 + I * 4, 0xFFFFFFFFu);
            WriteBE32(H, R + 64, (uint)Cylinders);
            WriteBE32(H, R + 68, (uint)Sectors);
            WriteBE32(H, R + 72, (uint)Heads);
            WriteBE32(H, R + 76, 0);
            WriteBE32(H, R + 80, (uint)Cylinders);
            for (int I = 0; I < 3; I++)
                WriteBE32(H, R + 84 + I * 4, 0xFFFFFFFFu);
            WriteBE32(H, R + 96, (uint)Cylinders);
            WriteBE32(H, R + 100, (uint)Cylinders);
            WriteBE32(H, R + 104, 0);
            for (int I = 0; I < 5; I++)
                WriteBE32(H, R + 108 + I * 4, 0xFFFFFFFFu);
            WriteBE32(H, R + 128, 0);
            WriteBE32(H, R + 132, (uint)(BlockCount - 1));
            WriteBE32(H, R + 136, 0);
            WriteBE32(H, R + 140, (uint)(Cylinders - 1));
            WriteBE32(H, R + 144, (uint)CylBlocks);
            WriteBE32(H, R + 148, 0);
            WriteBE32(H, R + 152, (uint)(BlockCount - 1));
            WriteBE32(H, R + 156, 0);
            FinishAmigaBlock(H, R);

            for (int I = 0; I < Parts.Count; I++)
            {
                var Part = Parts[I];
                int P = (I + 1) * Sector;
                WriteBE32(H, P + 0, 0x50415254u);
                WriteBE32(H, P + 4, 64);
                WriteBE32(H, P + 12, 0);
                WriteBE32(H, P + 16, (I + 1 < Parts.Count) ? (uint)(I + 2) : 0xFFFFFFFFu);
                WriteBE32(H, P + 20, 0);
                WriteBE32(H, P + 24, 0);
                WriteBE32(H, P + 28, 0);
                WriteBE32(H, P + 32, 0);
                string Name = CleanAsciiName(Part.Name, "partition" + (I + 1), 31);
                H[P + 36] = (byte)Name.Length;
                PutAsciiField(H, P + 37, Math.Min(31, Name.Length), Name);

                WriteBE32(H, P + 128, 16);
                WriteBE32(H, P + 132, 128);
                WriteBE32(H, P + 136, 0);
                WriteBE32(H, P + 140, (uint)Heads);
                WriteBE32(H, P + 144, 1);
                WriteBE32(H, P + 148, (uint)Sectors);
                WriteBE32(H, P + 152, 0);
                WriteBE32(H, P + 156, 0);
                WriteBE32(H, P + 160, 0);
                WriteBE32(H, P + 164, (uint)LowCyIs[I]);
                WriteBE32(H, P + 168, (uint)HighCyIs[I]);
                WriteBE32(H, P + 172, 30);
                WriteBE32(H, P + 176, 0);
                WriteBE32(H, P + 180, 0x7FFFFFFFu);
                WriteBE32(H, P + 184, 0xFFFFFFFFu);
                WriteBE32(H, P + 188, 0);
                WriteBE32(H, P + 192, 0x444F5303u);
                WriteBE32(H, P + 196, 0);
                WriteBE32(H, P + 200, 0);
                WriteBE32(H, P + 204, 0);
                FinishAmigaBlock(H, P);
            }

            Header = H;
            return true;
        }

        // ---- Atari ST ----

        private static bool AtariKnownId(string Id) =>
            (Id == "BGM") || (Id == "GEM") || (Id == "LNX") ||
            (Id == "SWP") || (Id == "RAW");

        private static bool AtariIsAlnum(char C) =>
            ((C >= 'A') && (C <= 'Z')) ||
            ((C >= 'a') && (C <= 'z')) ||
            ((C >= '0') && (C <= '9'));

        private static void WriteAtariEntry(byte[] Header, int Offset, string Id, long Start, long Size)
        {
            Header[Offset] = 1;
            Header[Offset + 1] = (byte)Id[0];
            Header[Offset + 2] = (byte)Id[1];
            Header[Offset + 3] = (byte)Id[2];
            WriteBE32(Header, Offset + 4, (uint)Start);
            WriteBE32(Header, Offset + 8, (uint)Size);
        }

        private static bool BuildAtariHeader(List<Part> Parts, long Total, ImageBuildNode Root,
            out byte[] Header, out List<TableExtraWrite> ExtraWrites, out long FinalTotal, out string Error)
        {
            Header = null;
            ExtraWrites = new List<TableExtraWrite>();
            Error = null;
            FinalTotal = Total;

            if (Parts.Count == 0)
            {
                Error = "Atari partition table requires at least one partition";
                return false;
            }

            long TotalSectors = Total / Sector;
            if ((TotalSectors < 2) || (TotalSectors > 0x7FFFFFFFL))
            {
                Error = "Disk size is not supported by the Atari partition table";
                return false;
            }

            uint BslStart = 0;
            uint BslCount = 0;
            if (Root != null)
            {
                bool HasStart = Root.Options.ContainsKey("atari-bsl-start");
                bool HasCount = Root.Options.ContainsKey("atari-bsl-count");
                if (HasStart != HasCount)
                {
                    Error = "atari-bsl-start and atari-bsl-count must be specified together";
                    return false;
                }
                if (HasStart)
                {
                    if (!ParseUInt64Option(Get(Root, "atari-bsl-start", null), out var StartValue) ||
                        !ParseUInt64Option(Get(Root, "atari-bsl-count", null), out var CountValue) ||
                        (StartValue > UInt32.MaxValue) || (CountValue > UInt32.MaxValue))
                    {
                        Error = "Invalid Atari BSL range";
                        return false;
                    }
                    BslStart = (uint)StartValue;
                    BslCount = (uint)CountValue;
                    if ((BslStart == 0) || (BslCount == 0) ||
                        (BslStart >= TotalSectors) || (BslCount > TotalSectors) ||
                        ((long)BslStart + BslCount > TotalSectors))
                    {
                        Error = "Atari BSL range does not fit into the disk";
                        return false;
                    }
                    foreach (var P in Parts)
                    {
                        if (((P.Offset % Sector) != 0) || ((P.Size % Sector) != 0))
                            continue;
                        long PS = P.Offset / Sector;
                        long PE = PS + P.Size / Sector;
                        if ((PS < (long)BslStart + BslCount) && (PE > BslStart))
                        {
                            Error = $"Partition '{P.Name}' overlaps the Atari BSL range";
                            return false;
                        }
                    }
                }
            }

            var H = new byte[Sector];
            WriteBE32(H, 450, (uint)TotalSectors);

            bool HasExplicitLogical = false;
            foreach (var P in Parts)
                if (P.IsLogical)
                {
                    HasExplicitLogical = true;
                    break;
                }
            bool UseXgm = HasExplicitLogical || (Parts.Count > 12) ||
                ((Root != null) && IsTrueOption(Get(Root, "atari-xgm", "false")));

            if (!UseXgm)
            {
                if (Parts.Count > 12)
                {
                    Error = "Atari AHDI/ICD table supports at most 12 partitions";
                    return false;
                }
                for (int I = 0; I < Parts.Count; I++)
                {
                    var Part = Parts[I];
                    string Id = Part.AtariId ?? "";
                    if ((Id.Length != 3) || !AtariIsAlnum(Id[0]) ||
                        !AtariIsAlnum(Id[1]) || !AtariIsAlnum(Id[2]))
                    {
                        Error = $"Partition '{Part.Name}' has an invalid atari-id (expected 3 alphanumeric characters)";
                        return false;
                    }
                    if (Id == "XGM")
                    {
                        Error = $"Partition '{Part.Name}' uses the reserved Atari XGM id";
                        return false;
                    }
                    if ((I >= 4) && !AtariKnownId(Id))
                    {
                        Error = $"ICD partition '{Part.Name}' must use BGM, GEM, LNX, SWP or RAW id";
                        return false;
                    }
                    if ((Part.Offset % Sector) != 0 || (Part.Size % Sector) != 0)
                    {
                        Error = $"Partition '{Part.Name}' has an invalid offset or size";
                        return false;
                    }
                    long Start = Part.Offset / Sector;
                    long Count = Part.Size / Sector;
                    if ((Start <= 0) || (Count <= 0) ||
                        ((Start + Count) > TotalSectors) ||
                        (Start > 0xFFFFFFFFL) || (Count > 0xFFFFFFFFL))
                    {
                        Error = $"Partition '{Part.Name}' does not fit into the Atari partition table";
                        return false;
                    }
                    int Offset = (I < 4) ? (454 + I * 12) : (0x156 + (I - 4) * 12);
                    WriteAtariEntry(H, Offset, Id, Start, Count);
                }
            }
            else
            {
                var Primaries = new List<Part>();
                var Logical = new List<Part>();
                if (HasExplicitLogical)
                {
                    foreach (var P in Parts)
                        if (P.IsLogical)
                            Logical.Add(P);
                        else
                            Primaries.Add(P);
                }
                else
                {
                    int PrimaryCount;
                    if ((Root != null) && Root.Options.ContainsKey("atari-xgm-primary"))
                    {
                        long? OptionValue = Option(Root, "atari-xgm-primary", null);
                        if (!OptionValue.HasValue || (OptionValue.Value < 1) || (OptionValue.Value > 3))
                        {
                            Error = "atari-xgm-primary must be between 1 and 3";
                            return false;
                        }
                        PrimaryCount = (int)OptionValue.Value;
                    }
                    else
                        PrimaryCount = Math.Min(3, Parts.Count - 1);
                    if ((PrimaryCount < 1) || (PrimaryCount >= Parts.Count))
                    {
                        Error = "Atari XGM requires 1..3 primary partitions and at least one logical partition";
                        return false;
                    }
                    for (int I = 0; I < Parts.Count; I++)
                        if (I < PrimaryCount)
                            Primaries.Add(Parts[I]);
                        else
                            Logical.Add(Parts[I]);
                }

                if ((Primaries.Count < 1) || (Primaries.Count > 3))
                {
                    Error = "Atari XGM supports 1..3 primary partitions plus logical partitions";
                    return false;
                }
                if ((Logical.Count < 1) || (Logical.Count > 64))
                {
                    Error = "Atari XGM supports 1..64 logical partitions";
                    return false;
                }
                Logical.Sort((A, B) => A.Offset.CompareTo(B.Offset));

                var PrimaryStarts = new List<long>();
                var PrimaryCounts = new List<long>();
                for (int I = 0; I < Primaries.Count; I++)
                {
                    var Part = Primaries[I];
                    string Id = Part.AtariId ?? "";
                    if ((Id.Length != 3) || !AtariIsAlnum(Id[0]) ||
                        !AtariIsAlnum(Id[1]) || !AtariIsAlnum(Id[2]))
                    {
                        Error = $"Partition '{Part.Name}' has an invalid atari-id (expected 3 alphanumeric characters)";
                        return false;
                    }
                    if (Id == "XGM")
                    {
                        Error = $"Partition '{Part.Name}' uses the reserved Atari XGM id";
                        return false;
                    }
                    if ((Part.Offset % Sector) != 0 || (Part.Size % Sector) != 0)
                    {
                        Error = $"Partition '{Part.Name}' has an invalid offset or size";
                        return false;
                    }
                    long Start = Part.Offset / Sector;
                    long Count = Part.Size / Sector;
                    if ((Start <= 0) || (Count <= 0) ||
                        ((Start + Count) > TotalSectors) ||
                        (Start > 0xFFFFFFFFL) || (Count > 0xFFFFFFFFL))
                    {
                        Error = $"Partition '{Part.Name}' does not fit into the Atari partition table";
                        return false;
                    }
                    PrimaryStarts.Add(Start);
                    PrimaryCounts.Add(Count);
                    WriteAtariEntry(H, 454 + I * 12, Id, Start, Count);
                }

                var ArsLbas = new List<long>();
                var LogicalStarts = new List<long>();
                var LogicalCounts = new List<long>();
                long ExtStart = -1;
                long ExtEnd = 0;
                foreach (var Part in Logical)
                {
                    string Id = Part.AtariId ?? "";
                    if (!AtariKnownId(Id))
                    {
                        Error = $"Atari XGM logical partition '{Part.Name}' must use BGM, GEM, LNX, SWP or RAW id";
                        return false;
                    }
                    if ((Part.Offset % Sector) != 0 || (Part.Size % Sector) != 0)
                    {
                        Error = $"Partition '{Part.Name}' has an invalid offset or size";
                        return false;
                    }
                    long Start = Part.Offset / Sector;
                    long Count = Part.Size / Sector;
                    if ((Start <= 0) || (Count <= 0) ||
                        ((Start + Count) > TotalSectors) ||
                        (Start > 0xFFFFFFFFL) || (Count > 0xFFFFFFFFL))
                    {
                        Error = $"Partition '{Part.Name}' does not fit into the Atari partition table";
                        return false;
                    }
                    long Ars = Start - 1;
                    if (Ars < 1)
                    {
                        Error = $"Logical partition '{Part.Name}' needs room for its Atari ARS sector";
                        return false;
                    }
                    foreach (var Q in Parts)
                    {
                        if (((Q.Offset % Sector) != 0) || ((Q.Size % Sector) != 0))
                            continue;
                        long QS = Q.Offset / Sector;
                        long QC = Q.Size / Sector;
                        if ((Ars >= QS) && (Ars < QS + QC))
                        {
                            Error = $"Logical partition '{Part.Name}' ARS sector overlaps partition '{Q.Name}'";
                            return false;
                        }
                    }
                    if (ArsLbas.Contains(Ars))
                    {
                        Error = $"Logical partitions '{Part.Name}' and another partition get the same ARS sector";
                        return false;
                    }
                    ArsLbas.Add(Ars);
                    LogicalStarts.Add(Start);
                    LogicalCounts.Add(Count);
                    if ((ExtStart < 0) || (Ars < ExtStart))
                        ExtStart = Ars;
                    long End = Start + Count;
                    if (End > ExtEnd)
                        ExtEnd = End;
                }

                for (int I = 0; I < Primaries.Count; I++)
                {
                    long PS = PrimaryStarts[I];
                    long PE = PS + PrimaryCounts[I];
                    if ((PS < ExtEnd) && (PE > ExtStart))
                    {
                        Error = $"Primary partition '{Primaries[I].Name}' overlaps the Atari XGM extended area";
                        return false;
                    }
                }
                if ((ExtStart < 1) || (ExtStart > 0xFFFFFFFFL) ||
                    (ExtEnd <= ExtStart) || ((ExtEnd - ExtStart) > 0xFFFFFFFFL))
                {
                    Error = "Atari XGM extended partition does not fit into 32-bit sector addressing";
                    return false;
                }
                WriteAtariEntry(H, 454 + Primaries.Count * 12, "XGM", ExtStart, ExtEnd - ExtStart);

                for (int I = 0; I < Logical.Count; I++)
                {
                    var Part = Logical[I];
                    long Start = LogicalStarts[I];
                    long Count = LogicalCounts[I];
                    long Ars = ArsLbas[I];
                    var ArsData = new byte[Sector];
                    WriteAtariEntry(ArsData, 0, Part.AtariId, Start - Ars, Count);
                    if (I + 1 < Logical.Count)
                    {
                        long NextArs = ArsLbas[I + 1];
                        long Rel = NextArs - ExtStart;
                        long NextSize = ExtEnd - NextArs;
                        if ((Rel <= 0) || (NextSize <= 0) ||
                            (Rel > 0xFFFFFFFFL) || (NextSize > 0xFFFFFFFFL))
                        {
                            Error = "Atari XGM ARS chain is not representable";
                            return false;
                        }
                        WriteAtariEntry(ArsData, 12, "XGM", Rel, NextSize);
                    }
                    ExtraWrites.Add(new TableExtraWrite
                    {
                        Offset = Ars * Sector,
                        Data = ArsData
                    });
                }
            }

            if (BslStart != 0)
            {
                WriteBE32(H, 502, BslStart);
                WriteBE32(H, 506, BslCount);
            }

            uint Sum = 0;
            for (int I = 0; I < 256; I++)
                Sum += (uint)((H[I * 2] << 8) | H[I * 2 + 1]);
            ushort Checksum = (ushort)(0x4321 - (int)(Sum & 0xFFFF));
            while ((Checksum == 0x55AA) || (Checksum == 0x1234))
                Checksum++;
            WriteBE16(H, 510, Checksum);

            Header = H;
            return true;
        }

        // ---- NEC PC-98 ----

        private static bool Pc98ToChs(long Lba, int Heads, int Sectors,
            out ushort Cyl, out byte Head, out byte Sector)
        {
            long CylSectors = (long)Heads * Sectors;
            long C = Lba / CylSectors;
            long Rem = Lba % CylSectors;
            long H = Rem / Sectors;
            long S = Rem % Sectors;
            Cyl = 0;
            Head = 0;
            Sector = 0;
            if ((Lba < 0) || (C > 65535) || (H >= Heads) || (S >= Sectors) ||
                (H > 255) || (S > 255))
                return false;
            Cyl = (ushort)C;
            Head = (byte)H;
            Sector = (byte)S;
            return true;
        }

        private static bool BuildPc98Header(List<Part> Parts, long Total, ImageBuildNode Root,
            out byte[] Header, out long FinalTotal, out string Error)
        {
            Header = null;
            Error = null;
            FinalTotal = Total;

            if (Parts.Count == 0)
            {
                Error = "PC-98 partition table requires at least one partition";
                return false;
            }
            if (Parts.Count > 16)
            {
                Error = "PC-98 partition table supports at most 16 partitions";
                return false;
            }

            long Heads = Option(Root, "pc98-heads", 8) ?? 8;
            long Sectors = Option(Root, "pc98-sectors", 17) ?? 17;
            if ((Heads < 1) || (Heads > 256) || (Sectors < 1) || (Sectors > 256))
            {
                Error = "PC-98 geometry must have 1..256 heads and 1..256 sectors";
                return false;
            }
            if (Heads > 255 || Sectors > 255)
            {
                Error = "PC-98 CHS fields support at most 255 heads and 255 sectors";
                return false;
            }

            long TotalSectors = Total / Sector;
            var H = new byte[1024];
            H[0] = 0xCB;
            H[4] = (byte)'I';
            H[5] = (byte)'P';
            H[6] = (byte)'L';
            H[7] = (byte)'1';
            H[510] = 0x55;
            H[511] = 0xAA;

            for (int I = 0; I < Parts.Count; I++)
            {
                var Part = Parts[I];
                if ((Part.Offset % Sector) != 0 || (Part.Size % Sector) != 0)
                {
                    Error = $"Partition '{Part.Name}' has an invalid offset or size";
                    return false;
                }
                long Start = Part.Offset / Sector;
                long Count = Part.Size / Sector;
                if ((Start < 2) || (Count <= 0) || ((Start + Count) > TotalSectors))
                {
                    Error = $"Partition '{Part.Name}' does not fit into the PC-98 partition table";
                    return false;
                }
                long End = Start + Count - 1;
                if (!Pc98ToChs(Start, (int)Heads, (int)Sectors, out ushort StartCyl, out byte StartHead, out byte StartSect) ||
                    !Pc98ToChs(End, (int)Heads, (int)Sectors, out ushort EndCyl, out byte EndHead, out byte EndSect))
                {
                    Error = $"Partition '{Part.Name}' does not fit into the PC-98 CHS geometry";
                    return false;
                }
                if ((EndHead == 0) && (EndSect == 0))
                {
                    Error = $"Partition '{Part.Name}' ends at a PC-98 cylinder start and cannot be encoded";
                    return false;
                }

                int Base = 512 + I * 32;
                H[Base + 0] = (byte)(Part.Pc98Type >> 8);
                H[Base + 1] = (byte)(Part.Pc98Type & 0xFF);
                H[Base + 4] = StartSect;
                H[Base + 5] = StartHead;
                WriteLE16(H, Base + 6, StartCyl);
                H[Base + 8] = StartSect;
                H[Base + 9] = StartHead;
                WriteLE16(H, Base + 10, StartCyl);
                H[Base + 12] = EndSect;
                H[Base + 13] = EndHead;
                WriteLE16(H, Base + 14, EndCyl);
                PutAsciiField(H, Base + 16, 16, CleanAsciiName(Part.Name, "partition" + (I + 1), 16), true);
            }

            Header = H;
            return true;
        }

        // ---- AIX LVM ----

        private static bool BuildAixHeader(List<Part> Parts, long Total,
            out byte[] Header, out long FinalTotal, out string Error)
        {
            Header = null;
            Error = null;
            FinalTotal = Total;

            if (Parts.Count == 0)
            {
                Error = "AIX LVM requires at least one partition";
                return false;
            }
            if (Parts.Count > 16)
            {
                Error = "AIX LVM supports at most 16 partitions";
                return false;
            }

            const int HeaderSectors = 114;
            const int VgdaLba = 1;
            const int LvdLba = 2;
            const int LvmLba = 7;
            const int PvdLba = VgdaLba + 17;
            const int LvnLba = 82; // VgdaLba + VgdaLen(114) - 33
            const int MaxPps = 1016;
            const int PpSizeMinLog2 = 9;

            long HeaderBytes = (long)HeaderSectors * Sector;
            long TotalSectors = Total / Sector;
            if (Total < HeaderBytes)
            {
                Error = "Disk is too small for the AIX LVM metadata";
                return false;
            }

            var Starts = new long[Parts.Count];
            var Counts = new long[Parts.Count];
            long MinStart = long.MaxValue;
            for (int I = 0; I < Parts.Count; I++)
            {
                var Part = Parts[I];
                if ((Part.Offset % Sector) != 0 || (Part.Size % Sector) != 0)
                {
                    Error = $"Partition '{Part.Name}' has an invalid offset or size";
                    return false;
                }
                long Start = Part.Offset / Sector;
                long Count = Part.Size / Sector;
                if ((Start < HeaderSectors) || (Count <= 0) || ((Start + Count) > TotalSectors))
                {
                    Error = $"Partition '{Part.Name}' does not fit into the AIX LVM area";
                    return false;
                }
                Starts[I] = Start;
                Counts[I] = Count;
                if (Start < MinStart)
                    MinStart = Start;
            }

            long G = 0;
            for (int I = 0; I < Parts.Count; I++)
            {
                G = Gcd(G, Starts[I] - MinStart);
                G = Gcd(G, Counts[I]);
            }
            if (G <= 0)
                G = 1;

            long PpBlocks = G & -G;
            if (PpBlocks <= 0 || PpBlocks > (1L << 21))
            {
                Error = "AIX LVM physical partition size is not representable";
                return false;
            }
            int PpShift = 0;
            while ((1L << PpShift) < PpBlocks)
                PpShift++;
            int PpSizeLog2 = PpSizeMinLog2 + PpShift;
            if (PpSizeLog2 > 30)
            {
                Error = "AIX LVM physical partition size is too large";
                return false;
            }

            long MaxPpEnd = 0;
            var StartPp = new long[Parts.Count];
            var PpCounts = new long[Parts.Count];
            for (int I = 0; I < Parts.Count; I++)
            {
                if (((Starts[I] - MinStart) % PpBlocks) != 0 || (Counts[I] % PpBlocks) != 0)
                {
                    Error = $"Partition '{Parts[I].Name}' is not aligned to the AIX LVM physical partition size";
                    return false;
                }
                StartPp[I] = (Starts[I] - MinStart) / PpBlocks;
                PpCounts[I] = Counts[I] / PpBlocks;
                if ((PpCounts[I] <= 0) || (PpCounts[I] > 0xFFFF))
                {
                    Error = $"Partition '{Parts[I].Name}' has an unsupported AIX LVM physical partition count";
                    return false;
                }
                if ((StartPp[I] + PpCounts[I]) > MaxPpEnd)
                    MaxPpEnd = StartPp[I] + PpCounts[I];
            }
            if (MaxPpEnd <= 0 || MaxPpEnd > MaxPps)
            {
                Error = $"AIX LVM supports at most {MaxPps} physical partitions; increase partition sizes or alignment";
                return false;
            }

            var H = new byte[HeaderSectors * Sector];

            int L = LvmLba * Sector;
            PutAsciiField(H, L + 0, 4, "_LVM");
            WriteBE32(H, L + 20, HeaderSectors);
            WriteBE32(H, L + 24, 114);
            WriteBE32(H, L + 28, VgdaLba);
            WriteBE32(H, L + 32, VgdaLba);
            WriteBE16(H, L + 46, (ushort)PpSizeLog2);
            WriteBE16(H, L + 60, 1);

            int V = VgdaLba * Sector;
            WriteBE16(H, V + 24, (ushort)Parts.Count);

            int D = LvdLba * Sector;
            for (int I = 0; I < Parts.Count; I++)
            {
                int Base = D + I * 32;
                WriteBE16(H, Base + 0, (ushort)(I + 1));
                WriteBE16(H, Base + 14, (ushort)PpCounts[I]);
            }

            int N = LvnLba * Sector;
            for (int I = 0; I < Parts.Count; I++)
            {
                string Name = CleanAsciiName(Parts[I].Name, "partition" + (I + 1), 63);
                PutAsciiField(H, N + I * 64, 63, Name);
            }

            int P = PvdLba * Sector;
            WriteBE16(H, P + 16, (ushort)MaxPpEnd);
            WriteBE32(H, P + 20, (uint)MinStart);
            int PpeBase = P + 32;
            var Used = new bool[MaxPps];
            for (int I = 0; I < Parts.Count; I++)
            {
                long Start = StartPp[I];
                long Count = PpCounts[I];
                for (long K = 0; K < Count; K++)
                {
                    int Index = (int)(Start + K);
                    if ((Index < 0) || (Index >= MaxPps) || Used[Index])
                    {
                        Error = $"Partition '{Parts[I].Name}' overlaps another AIX LVM physical partition";
                        return false;
                    }
                    Used[Index] = true;
                    int Entry = PpeBase + Index * 32;
                    WriteBE16(H, Entry + 0, (ushort)(I + 1));
                    WriteBE16(H, Entry + 6, (ushort)(K + 1));
                }
            }

            Header = H;
            return true;
        }
    }
}
