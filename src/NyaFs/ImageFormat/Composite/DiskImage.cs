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

        /// <summary>Size of one LBA unit in bytes (512 or 4096 for MBR/GPT, the
        /// DDM block size for Apple Partition Map, 512 for the other tables).</summary>
        public int BlockSize = DiskImage.SectorSize;

        /// <summary>Metadata pseudo-partition (e.g. the APM partition map) that should
        /// not be exposed as a user filesystem/partition child.</summary>
        public bool IsMetadata;

        /// <summary>Raw format-specific partition type code (BSD/Sun/SGI/PC98).</summary>
        public uint TypeCode;

        /// <summary>Text format-specific partition type (APM type, Atari id).</summary>
        public string TypeName = "";

        /// <summary>LBA decoded from the MBR start-CHS field (255 heads/63 sectors), -1 if unknown.
        /// Some images have a stale/corrupt LBA field while this one still points at the data.</summary>
        public long ChsStartLba = -1;

        /// <summary>Sector count declared by the MBR entry.</summary>
        public long DeclaredSectorCount;

        /// <summary>MBR active/bootable flag for this entry.</summary>
        public bool Bootable;

        /// <summary>MBR logical partition living inside the extended/EBR chain.</summary>
        public bool IsLogical;

        /// <summary>GPT partition attributes (bits 0..63 of the attribute field).</summary>
        public ulong Attributes;

        /// <summary>Apple Partition Map entry status flags (default 0x33 for data partitions).</summary>
        public uint ApmStatus = 0x33;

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

        /// <summary>Detected partition table type: mbr, gpt, mac, bsd, sun, dvh, amiga, atari, pc98 or aix.</summary>
        public string TableType = "mbr";

        /// <summary>Logical sector size of the disk (512 for classic MBR/GPT, 4096 for 4Kn GPT).</summary>
        public int SectorBytes = SectorSize;

        /// <summary>Block size used by the table itself (DDM block size for APM, otherwise 512).</summary>
        public int BlockSize = SectorSize;

        /// <summary>GPT disk GUID (empty for non-GPT tables).</summary>
        public string DiskGuid = "";

        /// <summary>First usable LBA from the GPT header (0 for non-GPT tables).</summary>
        public long FirstUsableLba;

        /// <summary>Last usable LBA from the GPT header (-1 for non-GPT tables).</summary>
        public long LastUsableLba = -1;

        /// <summary>Sun VTOC physical geometry read from the label (heads/sectors per track).</summary>
        public int SunHeads;
        public int SunSectors;

        /// <summary>Atari ST XGM extended-partition marker and number of non-XGM primary entries.</summary>
        public bool AtariXgm;
        public int AtariXgmPrimaryCount;

        /// <summary>Atari ST Boot Sector Layout range (0/0 when unused).</summary>
        public uint AtariBslStart;
        public uint AtariBslCount;

        /// <summary>First Apple_Free entry name in an APM (empty when none).</summary>
        public string ApmFreeName = "";

        public readonly List<DiskPartition> Partitions = new List<DiskPartition>();

        private delegate byte[] ReadRange(long Offset, int Count);
        private ReadRange Reader;
        private long DiskLength;

        public static bool TryParse(byte[] Raw, out DiskImage Image) =>
            TryParse(Raw, 0, out Image);

        /// <summary>Parse a disk image with an explicit logical sector size (0 = auto-detect).</summary>
        public static bool TryParse(byte[] Raw, int SectorByteSize, out DiskImage Image)
        {
            Image = new DiskImage { Raw = Raw };
            if ((Raw == null) || (Raw.Length < SectorSize) ||
                ((SectorByteSize != 0) && !IsValidSectorSize(SectorByteSize)))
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

            return Image.Parse(SectorByteSize);
        }

        /// <summary>Parse a disk image from a (possibly very large) range view.</summary>
        public static bool TryParse(ImageData Data, out DiskImage Image) =>
            TryParse(Data, 0, out Image);

        /// <summary>Parse a disk image from a range view with an explicit logical sector size (0 = auto).</summary>
        public static bool TryParse(ImageData Data, int SectorByteSize, out DiskImage Image)
        {
            Image = new DiskImage();
            if ((Data == null) || (Data.Length < SectorSize) ||
                ((SectorByteSize != 0) && !IsValidSectorSize(SectorByteSize)))
                return false;

            Image.Reader = (Offset, Count) =>
            {
                if ((Offset < 0) || (Offset + Count > Data.Length))
                    return null;
                return Data.ReadArray(Offset, Count);
            };
            Image.DiskLength = Data.Length;

            return Image.Parse(SectorByteSize);
        }

        private static bool IsValidSectorSize(int Value) =>
            (Value == 512) || (Value == 1024) || (Value == 2048) || (Value == 4096);

        private bool TryDetectGptSectorSize(out int Detected)
        {
            Detected = 0;
            var Boot = Reader(0, SectorSize);
            if ((Boot == null) || (Boot[510] != 0x55) || (Boot[511] != 0xAA) ||
                (Boot[446 + 4] != 0xEE))
                return false;

            int[] Candidates = { 512, 1024, 2048, 4096 };
            foreach (var Size in Candidates)
            {
                if (DiskLength < (long)Size + SectorSize)
                    continue;
                var Header = Reader(Size, SectorSize);
                if (Header == null)
                    continue;
                if ((Header[0] != (byte)'E') || (Header[1] != (byte)'F') ||
                    (Header[2] != (byte)'I') || (Header[3] != (byte)' '))
                    continue;
                uint HeaderSize = ReadU32(Header, 12);
                if ((HeaderSize < 92) || (HeaderSize > 512))
                    continue;
                Detected = Size;
                return true;
            }
            return false;
        }

        private bool Parse(int RequestedSectorSize)
        {
            bool ExplicitSector = RequestedSectorSize != 0;
            if (ExplicitSector)
                SectorBytes = RequestedSectorSize;

            if (!ExplicitSector && TryDetectGptSectorSize(out int DetectedSector))
            {
                SectorBytes = DetectedSector;
                Partitions.Clear();
                if (TryParseGpt(Reader(0, SectorSize), SectorBytes))
                {
                    IsGpt = true;
                    TableType = "gpt";
                    Correct = true;
                    return true;
                }
                Partitions.Clear();
                SectorBytes = SectorSize;
            }

            if (!ExplicitSector && TryParsePc98())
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
                if ((Type0 == 0xEE) || ExplicitSector || (SectorBytes > SectorSize))
                {
                    if (TryParseGpt(Boot, SectorBytes))
                    {
                        IsGpt = true;
                        TableType = "gpt";
                        Correct = true;
                        return true;
                    }
                }

                if (TryParseMbr(SectorBytes))
                {
                    IsGpt = false;
                    TableType = "mbr";
                    Correct = true;
                    return true;
                }
            }

            if (ExplicitSector)
                return false;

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

        private bool TryParseMbr(int LogicalSectorBytes)
        {
            var Boot = Reader(0, SectorSize);
            if (Boot == null)
                return false;

            var DiskSectors = DiskLength / LogicalSectorBytes;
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
                    ParseExtended(Start, Count, LogicalSectorBytes, ref LogicalIndex);
                    continue;
                }

                // Protective MBR entries are part of GPT, not real MBR partitions.
                if (Type == 0xEE)
                    continue;

                Image_Add(new DiskPartition
                {
                    Index = I,
                    Name = "partition" + (I + 1),
                    MbrType = Type,
                    Bootable = (Boot[Offset] & 0x80) != 0,
                    StartLba = Start,
                    SectorCount = Count,
                    DeclaredSectorCount = Count,
                    BlockSize = LogicalSectorBytes,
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

        private void ParseExtended(long ExtendedStart, long ExtendedCount, int LogicalSectorBytes, ref int LogicalIndex)
        {
            var DiskSectors = DiskLength / LogicalSectorBytes;
            var ExtendedEnd = ExtendedStart + ExtendedCount;
            var Visited = new HashSet<long>();
            var EbrLba = ExtendedStart;

            while ((EbrLba >= ExtendedStart) && (EbrLba < ExtendedEnd) &&
                (EbrLba + 1 < DiskSectors) && Visited.Add(EbrLba) && (LogicalIndex < 128))
            {
                var Sector = Reader(EbrLba * LogicalSectorBytes, SectorSize);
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
                        Bootable = (Sector[Entry] & 0x80) != 0,
                        IsLogical = true,
                        StartLba = LogicalStart,
                        SectorCount = Count,
                        DeclaredSectorCount = Count,
                        BlockSize = LogicalSectorBytes,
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

        private bool TryParseGpt(byte[] Boot, int LogicalSectorBytes)
        {
            if ((LogicalSectorBytes <= 0) || DiskLength < (long)LogicalSectorBytes + 8)
                return false;

            var DiskSectors = DiskLength / LogicalSectorBytes;
            if (DiskSectors < 2)
                return false;

            // Primary header at LBA 1. When its CRC (or the entries CRC) is
            // broken, fall back to the backup header at the last LBA.
            if (!TryParseGptHeader(LogicalSectorBytes, 1, DiskSectors,
                out var Parts, out var ParsedGuid, out var FirstUsable, out var LastUsable))
            {
                long BackupLba = DiskSectors - 1;
                if (!TryParseGptHeader(LogicalSectorBytes, BackupLba, DiskSectors,
                    out Parts, out ParsedGuid, out FirstUsable, out LastUsable))
                    return false;
            }

            if (Parts.Count == 0)
                return false;

            Partitions.AddRange(Parts);
            DiskGuid = ParsedGuid.ToString();
            FirstUsableLba = FirstUsable;
            LastUsableLba = LastUsable;
            return true;
        }

        private bool TryParseGptHeader(int LogicalSectorBytes, long HeaderLba, long DiskSectors,
            out List<DiskPartition> Parts, out Guid DiskGuid, out long FirstUsable, out long LastUsable)
        {
            Parts = new List<DiskPartition>();
            DiskGuid = Guid.Empty;
            FirstUsable = 0;
            LastUsable = -1;

            long HeaderOffset = HeaderLba * LogicalSectorBytes;
            if ((HeaderOffset < 0) || (HeaderOffset + 512 > DiskLength))
                return false;

            var Header = Reader(HeaderOffset, 512);
            if (Header == null)
                return false;
            if ((Header[0] != (byte)'E') || (Header[1] != (byte)'F') ||
                (Header[2] != (byte)'I') || (Header[3] != (byte)' '))
                return false;

            var HeaderSize = ReadU32(Header, 12);
            if ((HeaderSize < 92) || (HeaderSize > 512) || (HeaderSize > (uint)LogicalSectorBytes))
                return false;

            var StoredHeaderCrc = ReadU32(Header, 16);
            var HeaderCopy = new byte[HeaderSize];
            Buffer.BlockCopy(Header, 0, HeaderCopy, 0, (int)HeaderSize);
            HeaderCopy[16] = 0;
            HeaderCopy[17] = 0;
            HeaderCopy[18] = 0;
            HeaderCopy[19] = 0;
            if (Crc32(HeaderCopy, 0, HeaderCopy.Length) != StoredHeaderCrc)
                return false;

            if (ReadU64(Header, 24) != (ulong)HeaderLba)
                return false;

            var First = ReadU64(Header, 40);
            var Last = ReadU64(Header, 48);
            // LastUsable may exceed the actual file length on truncated/vendor
            // images (e.g. B5300 claims 32767 in a 32672-sector slice), so it
            // is not used as a hard rejection gate here.
            if ((First > Last) || (First == 0))
                return false;

            var EntriesLba = ReadU64(Header, 72);
            var Count = ReadU32(Header, 80);
            var EntrySize = ReadU32(Header, 84);
            if ((Count == 0) || (Count > 4096) || (EntrySize < 128) || (EntrySize > 4096))
                return false;
            if (EntriesLba >= (ulong)DiskSectors)
                return false;

            var EntriesOffset = (long)EntriesLba * LogicalSectorBytes;
            var EntriesLength = (long)Count * EntrySize;
            if ((EntriesOffset < 0) || (EntriesLength <= 0) ||
                (EntriesLength > int.MaxValue) ||
                (EntriesOffset + EntriesLength > DiskLength))
                return false;

            var Entries = Reader(EntriesOffset, (int)EntriesLength);
            if (Entries == null)
                return false;

            if (Crc32(Entries, 0, Entries.Length) != ReadU32(Header, 88))
                return false;

            DiskGuid = ReadGuid(Header, 56);
            FirstUsable = (long)First;
            LastUsable = (long)Last;

            for (var I = 0; I < Count; I++)
            {
                var Base = (int)((long)I * EntrySize);
                var TypeGuid = ReadGuid(Entries, Base);
                if (TypeGuid == Guid.Empty)
                    continue;

                var PFirst = ReadU64(Entries, Base + 32);
                var PLast = ReadU64(Entries, Base + 40);
                if ((PLast < PFirst) || (PFirst == 0) || (PFirst >= (ulong)DiskSectors))
                    continue;

                var Name = ReadUtf16(Entries, Base + 56, 72).TrimEnd('\0', ' ');
                if (Name.Length == 0)
                    Name = "partition" + (I + 1);

                Parts.Add(new DiskPartition
                {
                    Index = I,
                    Name = Name,
                    IsGpt = true,
                    TypeGuid = TypeGuid.ToString(),
                    PartitionGuid = ReadGuid(Entries, Base + 16).ToString(),
                    Attributes = ReadU64(Entries, Base + 48),
                    StartLba = (long)PFirst,
                    SectorCount = (long)(PLast - PFirst + 1),
                    DeclaredSectorCount = (long)(PLast - PFirst + 1),
                    BlockSize = LogicalSectorBytes
                });
            }

            return true;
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

        private static readonly uint[] CrcTable = CreateCrcTable();

        private static uint[] CreateCrcTable()
        {
            var Table = new uint[256];
            for (uint I = 0; I < 256; I++)
            {
                var C = I;
                for (int K = 0; K < 8; K++)
                    C = ((C & 1) != 0) ? (0xEDB88320u ^ (C >> 1)) : (C >> 1);
                Table[I] = C;
            }
            return Table;
        }

        private static uint Crc32(byte[] Data, int Offset, int Length)
        {
            var Crc = 0xFFFFFFFFu;
            for (int I = 0; I < Length; I++)
                Crc = (Crc >> 8) ^ CrcTable[(Crc ^ Data[Offset + I]) & 0xFF];
            return Crc ^ 0xFFFFFFFFu;
        }
    }
}
