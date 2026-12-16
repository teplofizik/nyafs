using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NyaFs.ImageFormat.Plugins;

namespace NyaFs.ImageFormat.Composite
{
    /// <summary>
    /// Builds a disk image with a partition table from a declarative layout.
    /// Payloads are placed at their offsets; the rest of the disk stays zero-filled
    /// (disk images, not flash).
    /// </summary>
    public static partial class DiskImageBuilder
    {
        private const int Sector = DiskImage.SectorSize;
        private const int GptEntryCount = 128;
        private const int GptEntrySize = 128;
        private const int GptEntriesSectors = (GptEntryCount * GptEntrySize) / Sector;
        public const string LinuxDataGuid = "0FC63DAF-8483-4772-8E79-3D69D8477DE4";

        internal static string NormalizeTable(string Table)
        {
            switch ((Table ?? "").Trim().ToLowerInvariant())
            {
                case "mbr":
                case "msdos": return "mbr";
                case "gpt": return "gpt";
                case "mac":
                case "apm": return "mac";
                case "bsd": return "bsd";
                case "sun": return "sun";
                case "dvh":
                case "sgi":
                case "sgi-dvh": return "dvh";
                case "amiga":
                case "rdb": return "amiga";
                case "atari": return "atari";
                case "pc98":
                case "pc-98": return "pc98";
                case "aix":
                case "aix-lvm": return "aix";
                default: return null;
            }
        }

        private class Part
        {
            public string Name;
            public long Offset;
            public long Size;
            public byte[] Data;
            public string FilePath;
            public long DataLength;
            public Func<System.IO.Stream, string> WriteData;
            public byte MbrType;
            public bool Bootable;
            public bool IsLogical;
            public Guid TypeGuid;
            public Guid UniqueGuid;
            public ulong PartitionAttributes;
            public uint ApmStatus = 0x33;
            public string MacType;
            public byte BsdType;
            public byte SunType;
            public uint DvhType;
            public string AtariId;
            public ushort Pc98Type;
        }

        public static byte[] Build(ImageBuildNode Root, PluginRegistry Plugins, out string Error)
        {
            using (var Stream = new System.IO.MemoryStream())
            {
                if (!BuildTo(Stream, Root, Plugins, out Error))
                    return null;

                return Stream.ToArray();
            }
        }

        /// <summary>Validate a disk layout without producing output bytes.</summary>
        public static bool ValidateLayout(ImageBuildNode Root, PluginRegistry Plugins, out string Error) =>
            BuildToInternal(null, Root, Plugins, true, out Error);

        /// <summary>
        /// Stream a disk image to the output without allocating the whole disk.
        /// The stream must be writable; seeking is not required.
        /// </summary>
        public static bool BuildTo(System.IO.Stream Output, ImageBuildNode Root,
            PluginRegistry Plugins, out string Error)
        {
            Error = null;

            if ((Output == null) || !Output.CanWrite)
            {
                Error = "Disk output stream is not writable";
                return false;
            }

            return BuildToInternal(Output, Root, Plugins, false, out Error);
        }

        private static bool BuildToInternal(System.IO.Stream Output, ImageBuildNode Root,
            PluginRegistry Plugins, bool ValidateOnly, out string Error)
        {
            Error = null;

            if (Root.Options.TryGetValue("template", out var TemplateOption) &&
                !String.IsNullOrWhiteSpace(TemplateOption))
                return BuildTemplateToInternal(Output, Root, Plugins, ValidateOnly, out Error);

            var Table = NormalizeTable(Get(Root, "table", "gpt"));
            if (Table == null)
            {
                Error = "disk table must be 'mbr', 'gpt', 'mac', 'bsd', 'sun', 'dvh', 'amiga', 'atari', 'pc98' or 'aix'";
                return false;
            }

            long SectorOption = Option(Root, "sector-size", Sector) ?? Sector;
            if ((SectorOption < 512) || (SectorOption > 4096) || !IsPowerOfTwo(SectorOption))
            {
                Error = "disk sector-size must be 512, 1024, 2048 or 4096";
                return false;
            }
            if ((SectorOption != Sector) && (Table != "mbr") && (Table != "gpt"))
            {
                Error = "disk sector-size is only supported for mbr and gpt tables";
                return false;
            }
            int SectorBytes = (int)SectorOption;

            Root.Options.TryGetValue("plan.base", out var BaseDir);
            Root.Options.TryGetValue("plan.blobs", out var BlobDir);

            var Align = Option(Root, "align", 1024 * 1024) ?? (1024 * 1024);
            var TotalOption = Option(Root, "total", null);
            var Seed = Get(Root, "seed", "nya");

            var Parts = new List<Part>();
            long Cursor = 1024 * 1024;
            int MbrPrimaryCount = 0;
            int MbrLogicalCount = 0;

            foreach (var Child in Root.Children)
            {
                byte[] Data = null;
                string FilePath = null;
                long DataLength;
                bool Skip = false;
                Func<System.IO.Stream, string> WriteData = null;

                if (PlanNodeSerializer.TryProbeStreaming(Child, Plugins, BaseDir, BlobDir,
                    out var StreamLength, out var Handled, out var StreamError))
                {
                    DataLength = StreamLength;
                    var Node = Child;
                    WriteData = Stream =>
                    {
                        if (!PlanNodeSerializer.TryWriteStreaming(Node, Plugins, BaseDir, BlobDir, Stream, out _, out var WriteError))
                            return WriteError ?? "Cannot write streamable content";
                        return null;
                    };
                }
                else if (Handled)
                {
                    Error = StreamError;
                    return false;
                }
                else if (PlanContentFile.TryGet(Child, BaseDir, out FilePath, out DataLength, out Skip, out var FileError))
                {
                    if (!String.IsNullOrEmpty(FileError))
                    {
                        Error = FileError;
                        return false;
                    }
                }
                else
                {
                    if (!PlanNodeSerializer.TrySerialize(Child, Plugins, BaseDir, BlobDir,
                        out Data, out Skip, out var Err))
                    {
                        Error = Err;
                        return false;
                    }

                    DataLength = Data?.Length ?? 0;
                }

                if (Skip)
                    continue;

                long Size;
                if (Child.SizeAuto || !Child.Size.HasValue)
                    Size = RoundUp(DataLength, SectorBytes);
                else
                    Size = Child.Size.Value;

                if (Size < DataLength)
                {
                    Error = $"Partition '{Child.Name}' is too small for its content ({Size} < {DataLength} bytes)";
                    return false;
                }

                Size = RoundUp(Size, SectorBytes);

                var Offset = Child.Offset ?? RoundUp(Cursor, Align);
                if ((Offset % SectorBytes) != 0)
                {
                    Error = $"Partition '{Child.Name}' offset 0x{Offset:x} is not sector aligned";
                    return false;
                }

                bool IsLogical = false;
                if (Table == "atari")
                    IsLogical = IsTrueOption(Get(Child, "atari-logical", "false"));
                if (Table == "mbr")
                {
                    IsLogical = IsTrueOption(Get(Child, "mbr-logical", Get(Child, "logical", "false")));
                    if (IsLogical)
                    {
                        if (MbrLogicalCount >= 128)
                        {
                            Error = "MBR supports at most 128 logical partitions";
                            return false;
                        }
                        if (MbrPrimaryCount >= 4)
                        {
                            Error = "MBR logical partitions need a primary slot for the extended partition; use at most 3 primary partitions";
                            return false;
                        }
                    }
                    else
                    {
                        int MaxPrimary = (MbrLogicalCount > 0) ? 3 : 4;
                        if (MbrPrimaryCount >= MaxPrimary)
                        {
                            Error = (MbrLogicalCount > 0)
                                ? "MBR supports at most 3 primary partitions when logical partitions are present; use 'table: gpt'"
                                : "MBR supports at most 4 primary partitions; use logical partitions (mbr-logical: true) or 'table: gpt'";
                            return false;
                        }
                    }

                    if ((Offset / SectorBytes) > 0xFFFFFFFF || (Size / SectorBytes) > 0xFFFFFFFF)
                    {
                        Error = $"Partition '{Child.Name}' does not fit into MBR addressing";
                        return false;
                    }
                    if (IsLogical && ((Offset / SectorBytes) < 2))
                    {
                        Error = $"Logical partition '{Child.Name}' needs room for its EBR sector";
                        return false;
                    }
                }

                var TypeGuidText = Get(Child, "type-guid", LinuxDataGuid);
                if (!Guid.TryParse(TypeGuidText, out var TypeGuid))
                {
                    Error = $"Partition '{Child.Name}' has an invalid type-guid";
                    return false;
                }

                var UniqueGuidText = Get(Child, "partition-guid", null);
                var UniqueGuid = (!String.IsNullOrEmpty(UniqueGuidText) && Guid.TryParse(UniqueGuidText, out var Explicit))
                    ? Explicit
                    : GuidFromName(Seed, Child.Name);

                long BsdType = Option(Child, "bsd-type", 7) ?? 7;
                if ((BsdType < 1) || (BsdType > 255))
                {
                    Error = $"Partition '{Child.Name}' has an invalid bsd-type";
                    return false;
                }

                long SunType = Option(Child, "sun-type", 0x83) ?? 0x83;
                if ((SunType < 1) || (SunType > 255))
                {
                    Error = $"Partition '{Child.Name}' has an invalid sun-type";
                    return false;
                }

                long DvhType = Option(Child, "dvh-type", 3) ?? 3;
                if ((DvhType < 1) || (DvhType > 0xFFFFFFFFL) || (DvhType == 6))
                {
                    Error = $"Partition '{Child.Name}' has an invalid dvh-type";
                    return false;
                }

                long Pc98Type = Option(Child, "pc98-type", 0x20E2) ?? 0x20E2;
                if ((Pc98Type < 0) || (Pc98Type > 0xFFFF))
                {
                    Error = $"Partition '{Child.Name}' has an invalid pc98-type";
                    return false;
                }

                var AtariId = Get(Child, "atari-id", "LNX");
                AtariId = (AtariId ?? "LNX").Trim().ToUpperInvariant();

                ulong PartitionAttributes = 0;
                var AttributesText = Get(Child, "partition-attributes", Get(Child, "gpt-attributes", null));
                if (!String.IsNullOrWhiteSpace(AttributesText) &&
                    !ParseUInt64Option(AttributesText, out PartitionAttributes))
                {
                    Error = $"Partition '{Child.Name}' has invalid partition-attributes";
                    return false;
                }

                uint ApmStatus = 0x33;
                var ApmStatusText = Get(Child, "mac-status", null);
                if (!String.IsNullOrWhiteSpace(ApmStatusText))
                {
                    if (!ParseUInt64Option(ApmStatusText, out var StatusValue) || (StatusValue > UInt32.MaxValue))
                    {
                        Error = $"Partition '{Child.Name}' has invalid mac-status";
                        return false;
                    }
                    ApmStatus = (uint)StatusValue;
                }

                Parts.Add(new Part
                {
                    Name = Child.Name,
                    Offset = Offset,
                    Size = Size,
                    Data = Data,
                    FilePath = FilePath,
                    DataLength = DataLength,
                    WriteData = WriteData,
                    MbrType = (byte)(Option(Child, "mbr-type", 0x83) & 0xFF),
                    Bootable = IsTrueOption(Get(Child, "mbr-bootable", "false")),
                    IsLogical = IsLogical,
                    TypeGuid = TypeGuid,
                    UniqueGuid = UniqueGuid,
                    PartitionAttributes = PartitionAttributes,
                    ApmStatus = ApmStatus,
                    MacType = Get(Child, "mac-type", "Apple_UNIX_SVR2"),
                    BsdType = (byte)BsdType,
                    SunType = (byte)SunType,
                    DvhType = (uint)DvhType,
                    AtariId = AtariId,
                    Pc98Type = (ushort)Pc98Type
                });

                if (Table == "mbr")
                {
                    if (IsLogical)
                        MbrLogicalCount++;
                    else
                        MbrPrimaryCount++;
                }

                Cursor = Math.Max(Cursor, Offset + Size);
            }

            long Total = TotalOption ?? RoundUp(Cursor + Align, Align);
            Total = RoundUp(Total, SectorBytes);

            var Sorted = new List<Part>(Parts);
            Sorted.Sort((A, B) => A.Offset.CompareTo(B.Offset));

            if (Table == "gpt")
            {
                if (Total < Cursor)
                {
                    Error = $"Disk size 0x{Total:x} is smaller than the last partition end 0x{Cursor:x}";
                    return false;
                }

                long TotalSectors = Total / SectorBytes;
                long GptEntrySectors = ((long)GptEntryCount * GptEntrySize + SectorBytes - 1) / SectorBytes;
                if (TotalSectors < 2 + GptEntrySectors + GptEntrySectors + 2)
                {
                    Error = "Disk is too small for a GPT";
                    return false;
                }

                long BackupEntriesLba = TotalSectors - 1 - GptEntrySectors;
                long FirstUsable = 2 + GptEntrySectors;
                long LastUsable = BackupEntriesLba - 1;

                var Entries = new byte[GptEntryCount * GptEntrySize];
                for (int I = 0; I < Parts.Count; I++)
                {
                    var Part = Parts[I];
                    var Base = I * GptEntrySize;

                    if (((Part.Offset / SectorBytes) < FirstUsable) || ((Part.Offset + Part.Size) > Total))
                    {
                        Error = $"Partition '{Part.Name}' is outside the GPT usable area";
                        return false;
                    }

                    WriteGuid(Entries, Base, Part.TypeGuid);
                    WriteGuid(Entries, Base + 16, Part.UniqueGuid);
                    WriteU64(Entries, Base + 32, (ulong)(Part.Offset / SectorBytes));
                    WriteU64(Entries, Base + 40, (ulong)((Part.Offset + Part.Size) / SectorBytes - 1));
                    WriteU64(Entries, Base + 48, Part.PartitionAttributes);
                    WriteName(Entries, Base + 56, Part.Name);
                }

                var EntriesCrc = Crc32(Entries);
                if (!ResolveDiskGuid(Root, Seed, null, out var DiskGuid, out Error))
                    return false;

                if (ValidateOnly)
                {
                    long CheckPos = FirstUsable * SectorBytes;
                    foreach (var Part in Sorted)
                    {
                        if (Part.Offset < CheckPos)
                        {
                            Error = $"Partition '{Part.Name}' overlaps the partition table metadata or previous data";
                            return false;
                        }
                        if ((Part.Offset + Part.Size) > Total)
                        {
                            Error = $"Partition '{Part.Name}' extends beyond the end of the disk";
                            return false;
                        }
                        CheckPos = Part.Offset + Part.Size;
                    }
                    return true;
                }

                var Protective = new byte[SectorBytes];
                var Entry = 446;
                Protective[Entry + 4] = 0xEE;
                DiskImage.WriteU32(Protective, Entry + 8, 1);
                DiskImage.WriteU32(Protective, Entry + 12, (uint)Math.Min(TotalSectors - 1, 0xFFFFFFFFL));
                Protective[510] = 0x55;
                Protective[511] = 0xAA;
                Output.Write(Protective, 0, Protective.Length);
                long Pos = Protective.Length;

                var PrimaryHeader = new byte[SectorBytes];
                WriteGptHeader(PrimaryHeader, 0, 1, TotalSectors - 1, FirstUsable, LastUsable,
                    DiskGuid, 2, EntriesCrc);
                Output.Write(PrimaryHeader, 0, PrimaryHeader.Length);
                Pos += PrimaryHeader.Length;

                Output.Write(Entries, 0, Entries.Length);
                Pos += Entries.Length;

                WriteZeros(Output, FirstUsable * SectorBytes - Pos);
                Pos = FirstUsable * SectorBytes;

                foreach (var Part in Sorted)
                {
                    if (Part.Offset < Pos)
                    {
                        Error = $"Partition '{Part.Name}' overlaps the previous data";
                        return false;
                    }

                    WriteZeros(Output, Part.Offset - Pos);
                    if (!WritePart(Output, Part, out Error))
                        return false;

                    Pos = Part.Offset + Part.DataLength;

                    WriteZeros(Output, Part.Offset + Part.Size - Pos);
                    Pos = Part.Offset + Part.Size;
                }

                WriteZeros(Output, BackupEntriesLba * SectorBytes - Pos);
                Pos = BackupEntriesLba * SectorBytes;
                Output.Write(Entries, 0, Entries.Length);
                Pos += Entries.Length;

                var BackupHeader = new byte[SectorBytes];
                WriteGptHeader(BackupHeader, 0, TotalSectors - 1, 1, FirstUsable, LastUsable,
                    DiskGuid, BackupEntriesLba, EntriesCrc);
                WriteZeros(Output, (TotalSectors - 1) * SectorBytes - Pos);
                Output.Write(BackupHeader, 0, BackupHeader.Length);
                return true;
            }

            byte[] Header;
            long FinalTotal;
            string HeaderError;
            List<TableExtraWrite> ExtraWrites;
            if (!BuildTableHeader(Table, Parts, Total, Root, SectorBytes, out Header,
                out ExtraWrites, out FinalTotal, out HeaderError))
            {
                Error = HeaderError;
                return false;
            }

            Total = FinalTotal;
            if (Total < Cursor)
            {
                Error = $"Disk size 0x{Total:x} is smaller than the last partition end 0x{Cursor:x}";
                return false;
            }

            if (!ValidateTableExtras(ExtraWrites, Sorted, Header.Length, Total, out HeaderError))
            {
                Error = HeaderError;
                return false;
            }

            if (!ValidateOnly)
            {
                Output.Write(Header, 0, Header.Length);
                long WritePos = Header.Length;
                int ExtraIndex = 0;

                foreach (var Part in Sorted)
                {
                    if (Part.Offset < WritePos)
                    {
                        Error = $"Partition '{Part.Name}' overlaps the partition table metadata or previous data";
                        return false;
                    }
                    if ((Part.Offset + Part.Size) > Total)
                    {
                        Error = $"Partition '{Part.Name}' extends beyond the end of the disk";
                        return false;
                    }

                    WriteGapWithExtras(Output, WritePos, Part.Offset - WritePos, ExtraWrites, ref ExtraIndex);
                    if (!WritePart(Output, Part, out Error))
                        return false;

                    WritePos = Part.Offset + Part.DataLength;

                    WriteZeros(Output, Part.Offset + Part.Size - WritePos);
                    WritePos = Part.Offset + Part.Size;
                }

                WriteGapWithExtras(Output, WritePos, Total - WritePos, ExtraWrites, ref ExtraIndex);
                return true;
            }
            else
            {
                long CheckPos = Header.Length;
                foreach (var Part in Sorted)
                {
                    if (Part.Offset < CheckPos)
                    {
                        Error = $"Partition '{Part.Name}' overlaps the partition table metadata or previous data";
                        return false;
                    }
                    if ((Part.Offset + Part.Size) > Total)
                    {
                        Error = $"Partition '{Part.Name}' extends beyond the end of the disk";
                        return false;
                    }
                    CheckPos = Part.Offset + Part.Size;
                }
                return true;
            }
        }

        private class TableExtraWrite
        {
            public long Offset;
            public byte[] Data;
        }

        private static void WriteGapWithExtras(System.IO.Stream Output, long Start, long Length,
            List<TableExtraWrite> Extras, ref int ExtraIndex)
        {
            long End = Start + Length;
            long Pos = Start;
            while ((ExtraIndex < Extras.Count) && (Extras[ExtraIndex].Offset < End))
            {
                var E = Extras[ExtraIndex];
                if (E.Offset < Pos)
                {
                    ExtraIndex++;
                    continue;
                }
                WriteZeros(Output, E.Offset - Pos);
                Output.Write(E.Data, 0, E.Data.Length);
                Pos = E.Offset + E.Data.Length;
                ExtraIndex++;
            }
            WriteZeros(Output, End - Pos);
        }

        private static bool ValidateTableExtras(List<TableExtraWrite> Extras, List<Part> Sorted,
            long HeaderLength, long Total, out string Error)
        {
            Error = null;
            if ((Extras == null) || (Extras.Count == 0))
                return true;

            Extras.Sort((A, B) => A.Offset.CompareTo(B.Offset));
            long PrevEnd = HeaderLength;
            foreach (var E in Extras)
            {
                if ((E.Offset < PrevEnd) || (E.Offset + E.Data.Length > Total))
                {
                    Error = "Partition table metadata overlaps data or extends beyond the disk";
                    return false;
                }
                foreach (var P in Sorted)
                {
                    if ((E.Offset < P.Offset + P.Size) && (E.Offset + E.Data.Length > P.Offset))
                    {
                        Error = $"Partition '{P.Name}' overlaps partition table metadata (an EBR sector)";
                        return false;
                    }
                }
                PrevEnd = E.Offset + E.Data.Length;
            }
            return true;
        }

        private static bool WritePart(System.IO.Stream Output, Part Part, out string Error)
        {
            Error = null;

            if (Part.WriteData != null)
            {
                if (Output.CanSeek)
                {
                    long Start = Output.Position;
                    var Region = new RegionStream(Output, Start);
                    var StreamError = Part.WriteData(Region);
                    if (StreamError != null)
                    {
                        Error = StreamError;
                        return false;
                    }

                    if (Region.Length != Part.DataLength)
                    {
                        Error = $"Partition '{Part.Name}' produced {Region.Length} bytes, expected {Part.DataLength}";
                        return false;
                    }

                    Output.Seek(Start + Part.DataLength, System.IO.SeekOrigin.Begin);
                }
                else
                {
                    using (var Memory = new System.IO.MemoryStream())
                    {
                        var StreamError = Part.WriteData(Memory);
                        if (StreamError != null)
                        {
                            Error = StreamError;
                            return false;
                        }

                        if (Memory.Length != Part.DataLength)
                        {
                            Error = $"Partition '{Part.Name}' produced {Memory.Length} bytes, expected {Part.DataLength}";
                            return false;
                        }

                        var Buffer = Memory.GetBuffer();
                        Output.Write(Buffer, 0, (int)Memory.Length);
                    }
                }

                return true;
            }

            if (Part.FilePath != null)
            {
                try
                {
                    using (var Source = new System.IO.FileStream(Part.FilePath,
                        System.IO.FileMode.Open, System.IO.FileAccess.Read,
                        System.IO.FileShare.Read, 1024 * 1024, System.IO.FileOptions.SequentialScan))
                    {
                        if (Source.Length < Part.DataLength)
                        {
                            Error = $"Content file '{Part.FilePath}' is shorter than expected";
                            return false;
                        }

                        return CopyExactly(Source, Output, Part.DataLength, out Error);
                    }
                }
                catch (Exception E)
                {
                    Error = $"Cannot read content file '{Part.FilePath}': {E.Message}";
                    return false;
                }
            }

            if ((Part.Data == null) || (Part.Data.Length < Part.DataLength))
            {
                Error = $"Partition '{Part.Name}' has no content";
                return false;
            }

            Output.Write(Part.Data, 0, (int)Part.DataLength);
            return true;
        }

        private static bool CopyExactly(System.IO.Stream Source, System.IO.Stream Output,
            long Length, out string Error)
        {
            Error = null;
            var Buffer = new byte[1024 * 1024];

            while (Length > 0)
            {
                var Read = Source.Read(Buffer, 0, (int)Math.Min(Buffer.Length, Length));
                if (Read <= 0)
                {
                    Error = "Content file ended before the declared size";
                    return false;
                }

                Output.Write(Buffer, 0, Read);
                Length -= Read;
            }

            return true;
        }
        private static readonly byte[] ZeroBuffer = new byte[64 * 1024];

        private static void WriteZeros(System.IO.Stream Output, long Count)
        {
            if (Count <= 0)
                return;

            while (Count > 0)
            {
                var Chunk = (int)Math.Min(Count, ZeroBuffer.Length);
                Output.Write(ZeroBuffer, 0, Chunk);
                Count -= Chunk;
            }
        }
        private static void WriteMbrEntry(byte[] Sector, int Index, byte Type, bool Bootable,
            long StartLba, long CountSectors)
        {
            var Entry = 446 + Index * 16;
            Sector[Entry + 0] = (byte)(Bootable ? 0x80 : 0x00);
            Sector[Entry + 1] = 0x00;
            Sector[Entry + 2] = 0x00;
            Sector[Entry + 3] = 0x00;
            Sector[Entry + 4] = Type;
            DiskImage.WriteU32(Sector, Entry + 8, (uint)StartLba);
            DiskImage.WriteU32(Sector, Entry + 12, (uint)CountSectors);
        }

        private static bool BuildMbrHeader(List<Part> Parts, int SectorBytes,
            out byte[] Header, out List<TableExtraWrite> ExtraWrites, out string Error)
        {
            Header = new byte[SectorBytes];
            ExtraWrites = new List<TableExtraWrite>();
            Error = null;

            var Primaries = new List<Part>();
            var Logical = new List<Part>();
            foreach (var P in Parts)
            {
                if ((P.Size <= 0) || (P.Size % SectorBytes != 0) || (P.Offset % SectorBytes != 0))
                {
                    Error = $"Partition '{P.Name}' is not sector aligned";
                    return false;
                }
                if (P.IsLogical)
                    Logical.Add(P);
                else
                    Primaries.Add(P);
            }
            Logical.Sort((A, B) => A.Offset.CompareTo(B.Offset));

            if (Primaries.Count > 4)
            {
                Error = "MBR supports at most 4 primary partitions; use 'table: gpt'";
                return false;
            }
            if ((Logical.Count > 0) && (Primaries.Count > 3))
            {
                Error = "MBR supports at most 3 primary partitions plus an extended partition";
                return false;
            }
            if (Logical.Count > 128)
            {
                Error = "MBR supports at most 128 logical partitions";
                return false;
            }

            int Slot = 0;
            foreach (var P in Primaries)
            {
                long Start = P.Offset / SectorBytes;
                long Count = P.Size / SectorBytes;
                if ((Start > 0xFFFFFFFFL) || (Count > 0xFFFFFFFFL))
                {
                    Error = $"Partition '{P.Name}' does not fit into MBR addressing";
                    return false;
                }
                WriteMbrEntry(Header, Slot++, P.MbrType, P.Bootable, Start, Count);
            }

            if (Logical.Count > 0)
            {
                var EbrLbas = new List<long>();
                long ExtStart = -1;
                long ExtEnd = 0;
                foreach (var P in Logical)
                {
                    long Start = P.Offset / SectorBytes;
                    long Count = P.Size / SectorBytes;
                    if ((Start > 0xFFFFFFFFL) || (Count > 0xFFFFFFFFL))
                    {
                        Error = $"Logical partition '{P.Name}' does not fit into MBR addressing";
                        return false;
                    }
                    long Ebr = Start - 1;
                    if (Ebr < 1)
                    {
                        Error = $"Logical partition '{P.Name}' needs room for its EBR sector";
                        return false;
                    }
                    foreach (var Q in Parts)
                    {
                        long QStart = Q.Offset / SectorBytes;
                        long QCount = Q.Size / SectorBytes;
                        if ((Ebr >= QStart) && (Ebr < QStart + QCount))
                        {
                            Error = $"Logical partition '{P.Name}' EBR sector overlaps partition '{Q.Name}'";
                            return false;
                        }
                    }
                    if (EbrLbas.Contains(Ebr))
                    {
                        Error = $"Logical partitions '{P.Name}' and another partition get the same EBR sector";
                        return false;
                    }
                    EbrLbas.Add(Ebr);
                    if (ExtStart < 0)
                        ExtStart = Ebr;
                    long End = Start + Count;
                    if (End > ExtEnd)
                        ExtEnd = End;
                }

                if ((ExtStart > 0xFFFFFFFFL) || ((ExtEnd - ExtStart) > 0xFFFFFFFFL))
                {
                    Error = "Extended MBR partition does not fit into MBR addressing";
                    return false;
                }

                foreach (var P in Primaries)
                {
                    long PStart = P.Offset / SectorBytes;
                    long PEnd = PStart + P.Size / SectorBytes;
                    if ((PStart < ExtEnd) && (PEnd > ExtStart))
                    {
                        Error = $"Primary partition '{P.Name}' overlaps the extended partition";
                        return false;
                    }
                }

                WriteMbrEntry(Header, Slot++, 0x05, false, ExtStart, ExtEnd - ExtStart);

                for (int I = 0; I < Logical.Count; I++)
                {
                    var P = Logical[I];
                    long Start = P.Offset / SectorBytes;
                    long Count = P.Size / SectorBytes;
                    long Ebr = EbrLbas[I];
                    var SectorData = new byte[SectorBytes];
                    WriteMbrEntry(SectorData, 0, P.MbrType, P.Bootable, Start - Ebr, Count);
                    if (I + 1 < Logical.Count)
                    {
                        long NextEbr = EbrLbas[I + 1];
                        WriteMbrEntry(SectorData, 1, 0x05, false, NextEbr - ExtStart, ExtEnd - NextEbr);
                    }
                    SectorData[510] = 0x55;
                    SectorData[511] = 0xAA;
                    ExtraWrites.Add(new TableExtraWrite
                    {
                        Offset = Ebr * SectorBytes,
                        Data = SectorData
                    });
                }
            }

            Header[510] = 0x55;
            Header[511] = 0xAA;
            return true;
        }

        private static bool WriteGpt(byte[] Disk, List<Part> Parts, string Seed, out string Error)
        {
            Error = null;

            long TotalSectors = Disk.Length / Sector;
            if (TotalSectors < 2 + GptEntriesSectors + GptEntriesSectors + 2)
            {
                Error = "Disk is too small for a GPT";
                return false;
            }

            // Protective MBR
            var Entry = 446;
            Disk[Entry + 4] = 0xEE;
            DiskImage.WriteU32(Disk, Entry + 8, 1);
            DiskImage.WriteU32(Disk, Entry + 12, (uint)Math.Min(TotalSectors - 1, 0xFFFFFFFFL));
            Disk[510] = 0x55;
            Disk[511] = 0xAA;

            var Entries = new byte[GptEntryCount * GptEntrySize];
            for (int I = 0; I < Parts.Count; I++)
            {
                var Part = Parts[I];
                var Base = I * GptEntrySize;

                if ((Part.Offset / Sector) < 34 || (Part.Offset + Part.Size) > Disk.Length)
                {
                    Error = $"Partition '{Part.Name}' is outside the GPT usable area";
                    return false;
                }

                WriteGuid(Entries, Base, Part.TypeGuid);
                WriteGuid(Entries, Base + 16, Part.UniqueGuid);
                WriteU64(Entries, Base + 32, (ulong)(Part.Offset / Sector));
                WriteU64(Entries, Base + 40, (ulong)((Part.Offset + Part.Size) / Sector - 1));
                WriteName(Entries, Base + 56, Part.Name);
            }

            long PrimaryEntriesLba = 2;
            long BackupEntriesLba = TotalSectors - 1 - GptEntriesSectors;
            long FirstUsable = PrimaryEntriesLba + GptEntriesSectors;
            long LastUsable = BackupEntriesLba - 1;

            Buffer.BlockCopy(Entries, 0, Disk, (int)(PrimaryEntriesLba * Sector), Entries.Length);
            Buffer.BlockCopy(Entries, 0, Disk, (int)(BackupEntriesLba * Sector), Entries.Length);

            var EntriesCrc = Crc32(Entries);
            var DiskGuid = GuidFromName(Seed, "disk");

            WriteGptHeader(Disk, 1 * Sector, 1, TotalSectors - 1, FirstUsable, LastUsable,
                DiskGuid, PrimaryEntriesLba, EntriesCrc);
            WriteGptHeader(Disk, (TotalSectors - 1) * Sector, TotalSectors - 1, 1, FirstUsable, LastUsable,
                DiskGuid, BackupEntriesLba, EntriesCrc);

            return true;
        }

        private static void WriteGptHeader(byte[] Disk, long Offset, long Current, long Backup,
            long FirstUsable, long LastUsable, Guid DiskGuid, long EntriesLba, uint EntriesCrc)
        {
            var Base = (int)Offset;
            Array.Clear(Disk, Base, 512);

            Encoding.ASCII.GetBytes("EFI PART").CopyTo(Disk, Base);
            DiskImage.WriteU32(Disk, Base + 8, 0x00010000);
            DiskImage.WriteU32(Disk, Base + 12, 92);
            DiskImage.WriteU32(Disk, Base + 16, 0);
            DiskImage.WriteU32(Disk, Base + 20, 0);
            WriteU64(Disk, Base + 24, (ulong)Current);
            WriteU64(Disk, Base + 32, (ulong)Backup);
            WriteU64(Disk, Base + 40, (ulong)FirstUsable);
            WriteU64(Disk, Base + 48, (ulong)LastUsable);
            WriteGuid(Disk, Base + 56, DiskGuid);
            WriteU64(Disk, Base + 72, (ulong)EntriesLba);
            DiskImage.WriteU32(Disk, Base + 80, GptEntryCount);
            DiskImage.WriteU32(Disk, Base + 84, GptEntrySize);
            DiskImage.WriteU32(Disk, Base + 88, EntriesCrc);
            DiskImage.WriteU32(Disk, Base + 16, Crc32(Disk, Base, 92));
        }

        private static void WriteGuid(byte[] Data, int Offset, Guid Value)
        {
            var Bytes = Value.ToByteArray();
            Array.Reverse(Bytes, 0, 4);
            Array.Reverse(Bytes, 4, 2);
            Array.Reverse(Bytes, 6, 2);
            Buffer.BlockCopy(Bytes, 0, Data, Offset, 16);
        }

        private static void WriteName(byte[] Data, int Offset, string Name)
        {
            var Text = Name ?? "";
            var Bytes = Encoding.Unicode.GetBytes(Text);
            var Length = Math.Min(Bytes.Length, 72);
            Buffer.BlockCopy(Bytes, 0, Data, Offset, Length);
        }

        private static void WriteU64(byte[] Data, int Offset, ulong Value)
        {
            DiskImage.WriteU32(Data, Offset, (uint)Value);
            DiskImage.WriteU32(Data, Offset + 4, (uint)(Value >> 32));
        }

        private static Guid GuidFromName(string Seed, string Name)
        {
            using (var Sha = SHA256.Create())
            {
                var Hash = Sha.ComputeHash(Encoding.UTF8.GetBytes((Seed ?? "") + "\0" + (Name ?? "")));
                var Bytes = new byte[16];
                Array.Copy(Hash, Bytes, 16);
                Bytes[6] = (byte)((Bytes[6] & 0x0F) | 0x40);
                Bytes[8] = (byte)((Bytes[8] & 0x3F) | 0x80);
                return new Guid(Bytes);
            }
        }

        private static string Get(ImageBuildNode Node, string Key, string Default) =>
            Node.Options.TryGetValue(Key, out var Value) ? Value : Default;

        private static long? Option(ImageBuildNode Node, string Key, long? Default)
        {
            if (!Node.Options.TryGetValue(Key, out var Text) || String.IsNullOrWhiteSpace(Text))
                return Default;

            var Value = PlanDocument.ParseSize(Text, out var Auto);
            return (Auto || !Value.HasValue) ? Default : Value;
        }

        private static bool ParseUInt64Option(string Text, out ulong Value)
        {
            Value = 0;
            if (String.IsNullOrWhiteSpace(Text))
                return false;
            var S = Text.Trim();
            if (S.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return UInt64.TryParse(S.Substring(2), NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture, out Value);
            return UInt64.TryParse(S, NumberStyles.Integer, CultureInfo.InvariantCulture, out Value);
        }

        private static bool ResolveDiskGuid(ImageBuildNode Root, string Seed, Guid? Inherited,
            out Guid DiskGuid, out string Error)
        {
            Error = null;
            DiskGuid = Inherited ?? GuidFromName(Seed, "disk");
            if (Root.Options.TryGetValue("disk-guid", out var Text) && !String.IsNullOrWhiteSpace(Text))
            {
                if (!Guid.TryParse(Text.Trim(), out DiskGuid))
                {
                    Error = $"Invalid disk-guid '{Text}'";
                    return false;
                }
            }
            return true;
        }

        private static long RoundUp(long Value, long Align)
        {
            if (Align <= 1)
                return Value;
            return ((Value + Align - 1) / Align) * Align;
        }

        private static uint[] CrcTable = CreateTable();

        private static uint[] CreateTable()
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

        private static uint Crc32(byte[] Data) => Crc32(Data, 0, Data.Length);

        private static uint Crc32(byte[] Data, int Offset, int Length)
        {
            var Crc = 0xFFFFFFFFu;
            for (int I = 0; I < Length; I++)
                Crc = (Crc >> 8) ^ CrcTable[(Crc ^ Data[Offset + I]) & 0xFF];
            return Crc ^ 0xFFFFFFFF;
        }
    }
}
