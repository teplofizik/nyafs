using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.ImageFormat.Composite
{
    /// <summary>One partition inside a raw disk image.</summary>
    public sealed class DiskPartition
    {
        public int Index;
        public string Name = "";
        public string TypeGuid = "";
        public string PartitionGuid = "";
        public byte MbrType;
        public bool IsGpt;
        public long StartLba;
        public long SectorCount;

        /// <summary>Size of one LBA unit in bytes (512 for MBR/GPT/BSD/Sun/SGI/Amiga,
        /// the DDM block size for Apple Partition Map).</summary>
        public int BlockSize = DiskImage.SectorSize;

        /// <summary>LBA decoded from the MBR start-CHS field (255 heads/63 sectors), -1 if unknown.
        /// Some images have a stale/corrupt LBA field while this one still points at the data.</summary>
        public long ChsStartLba = -1;

        /// <summary>Sector count declared by the MBR entry.</summary>
        public long DeclaredSectorCount;

        public long Offset => StartLba * BlockSize;
        public long Size => SectorCount * BlockSize;

        public byte[] Read(byte[] Disk)
        {
            if ((Disk == null) || (Offset < 0) || (Size <= 0) || (Offset >= Disk.Length))
                return null;

            // A truncated SD-card image can end before the declared partition slot.
            var Available = Math.Min(Size, Disk.Length - Offset);
            if (Available <= 0)
                return null;

            var Result = new byte[Available];
            Buffer.BlockCopy(Disk, (int)Offset, Result, 0, (int)Available);
            return Result;
        }

        /// <summary>Range view of the partition inside the disk image (clipped to the available bytes).</summary>
        public ImageData Open(ImageData Disk)
        {
            if ((Disk == null) || (Offset < 0) || (Size <= 0) || (Offset >= Disk.Length))
                return null;

            var Available = Math.Min(Size, Disk.Length - Offset);
            if (Available <= 0)
                return null;

            return Disk.Window(Offset, Available, Name);
        }
    }

    /// <summary>
    /// Reads disk partition tables (MBR, GPT, Apple Partition Map, BSD disklabel,
    /// Sun VTOC, SGI DVH, Amiga RDB) from a raw disk image without unpacking or
    /// interpreting the filesystems inside the partitions.
    /// </summary>
    public sealed partial class DiskImage
    {
        public const int SectorSize = 512;

        public byte[] Raw;
        public bool Correct;
        public bool IsGpt;

        /// <summary>Detected partition table type: mbr, gpt, mac, bsd, sun, dvh or amiga.</summary>
        public string TableType = "mbr";

        public readonly List<DiskPartition> Partitions = new List<DiskPartition>();

        private delegate byte[] ReadRange(long Offset, int Count);
        private ReadRange Reader;
        private long DiskLength;

        public static bool TryParse(byte[] Raw, out DiskImage Image)
        {
            Image = new DiskImage { Raw = Raw };
            if ((Raw == null) || (Raw.Length < SectorSize))
                return false;

            Image.Reader = (Offset, Count) =>
            {
                if ((Offset < 0) || (Offset + Count > Raw.Length))
                    return null;
                var Result = new byte[Count];
                Buffer.BlockCopy(Raw, (int)Offset, Result, 0, Count);
                return Result;
            };
            Image.DiskLength = Raw.Length;

            return Image.Parse();
        }

        /// <summary>Parse a disk image from a (possibly very large) range view.</summary>
        public static bool TryParse(ImageData Data, out DiskImage Image)
        {
            Image = new DiskImage();
            if ((Data == null) || (Data.Length < SectorSize))
                return false;

            Image.Reader = (Offset, Count) =>
            {
                if ((Offset < 0) || (Offset + Count > Data.Length))
                    return null;
                return Data.ReadArray(Offset, Count);
            };
            Image.DiskLength = Data.Length;

            return Image.Parse();
        }

        private bool Parse()
        {
            if (TryParsePc98())
            {
                IsGpt = false;
                TableType = "pc98";
                Correct = true;
                return true;
            }

            var Boot = Reader(0, SectorSize);
            if (Boot != null && Boot[510] == 0x55 && Boot[511] == 0xAA)
            {
                var Type0 = Boot[446 + 4];
                if (Type0 == 0xEE)
                {
                    if (TryParseGpt(Boot))
                    {
                        IsGpt = true;
                        TableType = "gpt";
                        Correct = true;
                        return true;
                    }
                }

                if (TryParseMbr())
                {
                    IsGpt = false;
                    TableType = "mbr";
                    Correct = true;
                    return true;
                }
            }

            if (TryParseApm())
            {
                IsGpt = false;
                TableType = "mac";
                Correct = true;
                return true;
            }

            if (TryParseBsdDisklabel())
            {
                IsGpt = false;
                TableType = "bsd";
                Correct = true;
                return true;
            }

            if (TryParseSunVtoc())
            {
                IsGpt = false;
                TableType = "sun";
                Correct = true;
                return true;
            }

            if (TryParseSgiDvh())
            {
                IsGpt = false;
                TableType = "dvh";
                Correct = true;
                return true;
            }

            if (TryParseAmigaRdb())
            {
                IsGpt = false;
                TableType = "amiga";
                Correct = true;
                return true;
            }

            if (TryParseAtari())
            {
                IsGpt = false;
                TableType = "atari";
                Correct = true;
                return true;
            }

            if (TryParseAixLvm())
            {
                IsGpt = false;
                TableType = "aix";
                Correct = true;
                return true;
            }

            return false;
        }

        private bool TryParseMbr()
        {
            var Boot = Reader(0, SectorSize);
            if (Boot == null)
                return false;

            var DiskSectors = DiskLength / SectorSize;
            var LogicalIndex = 0;
            for (var I = 0; I < 4; I++)
            {
                var Offset = 446 + I * 16;
                var Type = Boot[Offset + 4];
                var Start = ReadU32(Boot, Offset + 8);
                var Count = ReadU32(Boot, Offset + 12);
                if ((Type == 0) || (Start == 0) || (Count == 0))
                    continue;
                if (Start >= DiskSectors)
                    continue;

                if (IsExtendedType(Type))
                {
                    ParseExtended(Start, Count, ref LogicalIndex);
                    continue;
                }

                Image_Add(new DiskPartition
                {
                    Index = I,
                    Name = "partition" + (I + 1),
                    MbrType = Type,
                    StartLba = Start,
                    SectorCount = Count,
                    DeclaredSectorCount = Count,
                    ChsStartLba = ReadChsLba(Boot, Offset)
                });
            }
            return Partitions.Count > 0;
        }

        private void Image_Add(DiskPartition Partition) => Partitions.Add(Partition);

        private static bool IsExtendedType(byte Type) =>
            (Type == 0x05) || (Type == 0x0F) || (Type == 0x85);

        /// <summary>Decode the MBR start-CHS field with the conventional 255 heads / 63 sectors geometry.</summary>
        private static long ReadChsLba(byte[] Sector, int EntryOffset)
        {
            var Head = Sector[EntryOffset + 1];
            var SectorBits = Sector[EntryOffset + 2];
            var Cyl = Sector[EntryOffset + 3] | ((SectorBits & 0xC0) << 2);
            var Sect = SectorBits & 0x3F;
            if (Sect == 0)
                return -1;

            return (Cyl * 255L + Head) * 63L + (Sect - 1);
        }

        private void ParseExtended(long ExtendedStart, long ExtendedCount, ref int LogicalIndex)
        {
            var DiskSectors = DiskLength / SectorSize;
            var ExtendedEnd = ExtendedStart + ExtendedCount;
            var Visited = new HashSet<long>();
            var EbrLba = ExtendedStart;

            while ((EbrLba >= ExtendedStart) && (EbrLba < ExtendedEnd) &&
                (EbrLba + 1 < DiskSectors) && Visited.Add(EbrLba) && (LogicalIndex < 128))
            {
                var Sector = Reader(EbrLba * SectorSize, SectorSize);
                if ((Sector == null) || (Sector[510] != 0x55) || (Sector[511] != 0xAA))
                    break;

                var Entry = 446;
                var Type = Sector[Entry + 4];
                var Start = ReadU32(Sector, Entry + 8);
                var Count = ReadU32(Sector, Entry + 12);
                var LogicalStart = EbrLba + Start;
                if ((Type != 0) && (Start != 0) && (Count != 0) &&
                    (LogicalStart >= ExtendedStart) &&
                    (LogicalStart + (long)Count <= ExtendedEnd) &&
                    (LogicalStart + (long)Count <= DiskSectors))
                {
                    Partitions.Add(new DiskPartition
                    {
                        Index = 4 + LogicalIndex,
                        Name = "partition" + (5 + LogicalIndex),
                        MbrType = Type,
                        StartLba = LogicalStart,
                        SectorCount = Count,
                        DeclaredSectorCount = Count,
                        ChsStartLba = ReadChsLba(Sector, Entry)
                    });
                    LogicalIndex++;
                }

                var Next = 446 + 16;
                var NextType = Sector[Next + 4];
                var NextStart = ReadU32(Sector, Next + 8);
                if (!IsExtendedType(NextType) || (NextStart == 0))
                    break;

                EbrLba = ExtendedStart + NextStart;
            }
        }

        private bool TryParseGpt(byte[] Boot)
        {
            var Header = Reader(512, 512);
            if (Header == null)
                return false;
            if (Header[0] != (byte)'E' || Header[1] != (byte)'F' ||
                Header[2] != (byte)'I' || Header[3] != (byte)' ')
                return false;

            var HeaderSize = ReadU32(Header, 12);
            if ((HeaderSize < 92) || (HeaderSize > 512))
                return false;

            var EntriesLba = ReadU64(Header, 72);
            var Count = ReadU32(Header, 80);
            var EntrySize = ReadU32(Header, 84);
            if ((Count == 0) || (Count > 4096) || (EntrySize < 128) || (EntrySize > 4096))
                return false;

            var EntriesOffset = (long)EntriesLba * SectorSize;
            var EntriesLength = (long)Count * EntrySize;
            if ((EntriesOffset < 0) || (EntriesOffset + EntriesLength > DiskLength))
                return false;

            var Entries = Reader(EntriesOffset, (int)EntriesLength);
            if (Entries == null)
                return false;

            var DiskSectors = DiskLength / SectorSize;
            for (var I = 0; I < Count; I++)
            {
                var Base = (int)((long)I * EntrySize);
                var TypeGuid = ReadGuid(Entries, Base);
                if (TypeGuid == Guid.Empty)
                    continue;

                var First = ReadU64(Entries, Base + 32);
                var Last = ReadU64(Entries, Base + 40);
                if ((Last < First) || (First == 0) || (First >= (ulong)DiskSectors))
                    continue;

                var Name = ReadUtf16(Entries, Base + 56, 72).TrimEnd('\0', ' ');
                if (Name.Length == 0)
                    Name = "partition" + (I + 1);

                Partitions.Add(new DiskPartition
                {
                    Index = I,
                    Name = Name,
                    IsGpt = true,
                    TypeGuid = TypeGuid.ToString(),
                    PartitionGuid = ReadGuid(Entries, Base + 16).ToString(),
                    StartLba = (long)First,
                    SectorCount = (long)(Last - First + 1),
                    DeclaredSectorCount = (long)(Last - First + 1)
                });
            }

            return Partitions.Count > 0;
        }

        private static Guid ReadGuid(byte[] Raw, int Offset)
        {
            if (Offset + 16 > Raw.Length)
                return Guid.Empty;
            var Bytes = new byte[16];
            Buffer.BlockCopy(Raw, Offset, Bytes, 0, 16);
            // GPT stores the first three GUID fields little-endian.
            Array.Reverse(Bytes, 0, 4);
            Array.Reverse(Bytes, 4, 2);
            Array.Reverse(Bytes, 6, 2);
            return new Guid(Bytes);
        }

        private static string ReadUtf16(byte[] Raw, int Offset, int Size)
        {
            if (Offset + Size > Raw.Length)
                Size = Math.Max(0, Raw.Length - Offset);
            return Encoding.Unicode.GetString(Raw, Offset, Size);
        }

        private static uint ReadU32(byte[] Raw, int Offset) =>
            (uint)(Raw[Offset] | (Raw[Offset + 1] << 8) | (Raw[Offset + 2] << 16) | (Raw[Offset + 3] << 24));

        private static ulong ReadU64(byte[] Raw, int Offset) =>
            ReadU32(Raw, Offset) | ((ulong)ReadU32(Raw, Offset + 4) << 32);

        public static void WriteU32(byte[] Raw, int Offset, uint Value)
        {
            Raw[Offset] = (byte)Value;
            Raw[Offset + 1] = (byte)(Value >> 8);
            Raw[Offset + 2] = (byte)(Value >> 16);
            Raw[Offset + 3] = (byte)(Value >> 24);
        }
    }
}
