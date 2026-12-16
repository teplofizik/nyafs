using System;
using System.Collections.Generic;
using System.IO;
using NyaFs.ImageFormat.Plugins;

namespace NyaFs.ImageFormat.Composite
{
    public static partial class DiskImageBuilder
    {
        private static bool IsTrueOption(string Text)
        {
            if (string.IsNullOrWhiteSpace(Text))
                return false;
            var V = Text.Trim().ToLowerInvariant();
            return (V == "1") || (V == "true") || (V == "yes") || (V == "on");
        }

        private static bool TemplateHasContent(ImageBuildNode Child)
        {
            return (Child.Content != null) || (Child.Fs != null) ||
                   (Child.Kernel != null) || (Child.Dtb != null) ||
                   ((Child.Raw != null) && (Child.Raw.Length > 0)) ||
                   (Child.Children.Count > 0);
        }

        private static Func<Stream, string> TemplateCopyDelegate(ImageData Data, long Offset, long Length)
        {
            return Sink =>
            {
                long Pos = Offset;
                long Remaining = Length;
                var Buffer = new byte[1024 * 1024];
                while (Remaining > 0)
                {
                    int Chunk = (int)Math.Min(Buffer.Length, Remaining);
                    var Block = Data.ReadArray(Pos, Chunk);
                    if (Block == null)
                        return $"Cannot read template bytes at offset 0x{Pos:x}";
                    Sink.Write(Block, 0, Chunk);
                    Pos += Chunk;
                    Remaining -= Chunk;
                }
                return null;
            };
        }

        private static Part TemplatePartFromExisting(DiskPartition Partition, ImageData TemplateData, string Seed)
        {
            long Available = Math.Max(0L, TemplateData.Length - Partition.Offset);
            long CopyLength = Math.Min(Partition.Size, Available);
            Guid TypeGuid;
            if (!Guid.TryParse(Partition.TypeGuid, out TypeGuid))
                TypeGuid = Guid.Parse(LinuxDataGuid);
            Guid UniqueGuid;
            if (!Guid.TryParse(Partition.PartitionGuid, out UniqueGuid))
                UniqueGuid = GuidFromName(Seed, Partition.Name);

            return new Part
            {
                Name = Partition.Name,
                Offset = Partition.Offset,
                Size = Partition.Size,
                DataLength = CopyLength,
                WriteData = TemplateCopyDelegate(TemplateData, Partition.Offset, CopyLength),
                MbrType = Partition.MbrType,
                Bootable = Partition.Bootable,
                IsLogical = Partition.IsLogical,
                TypeGuid = TypeGuid,
                UniqueGuid = UniqueGuid,
                PartitionAttributes = Partition.Attributes,
                ApmStatus = Partition.ApmStatus,
                MacType = String.IsNullOrEmpty(Partition.TypeName) ? "Apple_UNIX_SVR2" : Partition.TypeName,
                BsdType = ((Partition.TypeCode >= 1) && (Partition.TypeCode <= 255)) ? (byte)Partition.TypeCode : (byte)7,
                SunType = ((Partition.TypeCode >= 1) && (Partition.TypeCode <= 255)) ? (byte)Partition.TypeCode : (byte)0x83,
                DvhType = (Partition.TypeCode != 0) ? Partition.TypeCode : 3u,
                AtariId = ((Partition.TypeName != null) && (Partition.TypeName.Length == 3)) ? Partition.TypeName : "LNX",
                Pc98Type = (Partition.TypeCode != 0) ? (ushort)Partition.TypeCode : (ushort)0x20E2
            };
        }

        private static void TemplateDefaults(Part Part, string Name, string Seed)
        {
            Part.Name = Name;
            Part.TypeGuid = Guid.Parse(LinuxDataGuid);
            Part.UniqueGuid = GuidFromName(Seed, Name);
            Part.PartitionAttributes = 0;
            Part.ApmStatus = 0x33;
            Part.Bootable = false;
            Part.IsLogical = false;
            Part.MbrType = 0x83;
            Part.MacType = "Apple_UNIX_SVR2";
            Part.BsdType = 7;
            Part.SunType = 0x83;
            Part.DvhType = 3;
            Part.AtariId = "LNX";
            Part.Pc98Type = 0x20E2;
        }

        private static bool ApplyTemplateOptions(ImageBuildNode Child, Part Part, out string Error)
        {
            Error = null;

            if (Child.Options.ContainsKey("mbr-type"))
            {
                long? V = Option(Child, "mbr-type", null);
                if (!V.HasValue)
                {
                    Error = $"Partition '{Part.Name}' has an invalid mbr-type";
                    return false;
                }
                Part.MbrType = (byte)(V.Value & 0xFF);
            }
            if (Child.Options.ContainsKey("mac-type"))
                Part.MacType = Get(Child, "mac-type", "Apple_UNIX_SVR2");
            if (Child.Options.ContainsKey("bsd-type"))
            {
                long? V = Option(Child, "bsd-type", null);
                if (!V.HasValue || (V.Value < 1) || (V.Value > 255))
                {
                    Error = $"Partition '{Part.Name}' has an invalid bsd-type";
                    return false;
                }
                Part.BsdType = (byte)V.Value;
            }
            if (Child.Options.ContainsKey("sun-type"))
            {
                long? V = Option(Child, "sun-type", null);
                if (!V.HasValue || (V.Value < 1) || (V.Value > 255))
                {
                    Error = $"Partition '{Part.Name}' has an invalid sun-type";
                    return false;
                }
                Part.SunType = (byte)V.Value;
            }
            if (Child.Options.ContainsKey("dvh-type"))
            {
                long? V = Option(Child, "dvh-type", null);
                if (!V.HasValue || (V.Value < 1) || (V.Value > 0xFFFFFFFFL) || (V.Value == 6))
                {
                    Error = $"Partition '{Part.Name}' has an invalid dvh-type";
                    return false;
                }
                Part.DvhType = (uint)V.Value;
            }
            if (Child.Options.ContainsKey("pc98-type"))
            {
                long? V = Option(Child, "pc98-type", null);
                if (!V.HasValue || (V.Value < 0) || (V.Value > 0xFFFF))
                {
                    Error = $"Partition '{Part.Name}' has an invalid pc98-type";
                    return false;
                }
                Part.Pc98Type = (ushort)V.Value;
            }
            if (Child.Options.ContainsKey("atari-id"))
                Part.AtariId = Get(Child, "atari-id", "LNX").Trim().ToUpperInvariant();
            if (Child.Options.ContainsKey("mbr-bootable"))
                Part.Bootable = IsTrueOption(Get(Child, "mbr-bootable", "false"));
            if (Child.Options.ContainsKey("mbr-logical") || Child.Options.ContainsKey("logical"))
                Part.IsLogical = IsTrueOption(Get(Child, "mbr-logical", Get(Child, "logical", "false")));
            if (Child.Options.ContainsKey("atari-logical"))
                Part.IsLogical = IsTrueOption(Get(Child, "atari-logical", "false"));
            if (Child.Options.ContainsKey("mac-status"))
            {
                var StatusText = Get(Child, "mac-status", null);
                if (!ParseUInt64Option(StatusText, out var StatusValue) || (StatusValue > UInt32.MaxValue))
                {
                    Error = $"Partition '{Part.Name}' has invalid mac-status";
                    return false;
                }
                Part.ApmStatus = (uint)StatusValue;
            }
            if (Child.Options.ContainsKey("partition-attributes") ||
                Child.Options.ContainsKey("gpt-attributes"))
            {
                var AttributesText = Get(Child, "partition-attributes", Get(Child, "gpt-attributes", null));
                if (!ParseUInt64Option(AttributesText, out var Attributes))
                {
                    Error = $"Partition '{Part.Name}' has invalid partition-attributes";
                    return false;
                }
                Part.PartitionAttributes = Attributes;
            }
            if (Child.Options.ContainsKey("type-guid"))
            {
                var Text = Get(Child, "type-guid", "");
                if (!Guid.TryParse(Text, out var GuidValue))
                {
                    Error = $"Partition '{Part.Name}' has an invalid type-guid";
                    return false;
                }
                Part.TypeGuid = GuidValue;
            }
            if (Child.Options.ContainsKey("partition-guid"))
            {
                var Text = Get(Child, "partition-guid", "");
                if (!Guid.TryParse(Text, out var GuidValue))
                {
                    Error = $"Partition '{Part.Name}' has an invalid partition-guid";
                    return false;
                }
                Part.UniqueGuid = GuidValue;
            }

            return true;
        }

        private static bool ResolveTemplateContent(ImageBuildNode Child, PluginRegistry Plugins,
            string BaseDir, string BlobDir, out byte[] Data, out string FilePath,
            out long DataLength, out bool Skip, out Func<Stream, string> WriteData, out string Error)
        {
            Data = null;
            FilePath = null;
            DataLength = 0;
            Skip = false;
            WriteData = null;
            Error = null;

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
                return true;
            }
            if (Handled)
            {
                Error = StreamError;
                return false;
            }
            if (PlanContentFile.TryGet(Child, BaseDir, out FilePath, out DataLength, out Skip, out var FileError))
            {
                if (!String.IsNullOrEmpty(FileError))
                {
                    Error = FileError;
                    return false;
                }
                return true;
            }
            if (!PlanNodeSerializer.TrySerialize(Child, Plugins, BaseDir, BlobDir,
                out Data, out Skip, out var Err))
            {
                Error = Err;
                return false;
            }
            DataLength = Data?.Length ?? 0;
            return true;
        }

        private static void WriteGap(Stream Output, ImageData TemplateData, long Start, long Count)
        {
            if (Count <= 0)
                return;

            if (TemplateData == null)
            {
                WriteZeros(Output, Count);
                return;
            }

            long Available = Math.Max(0L, TemplateData.Length - Start);
            long Copy = Math.Min(Count, Available);
            long Pos = Start;
            var Buffer = new byte[1024 * 1024];
            while (Copy > 0)
            {
                int Chunk = (int)Math.Min(Buffer.Length, Copy);
                var Block = TemplateData.ReadArray(Pos, Chunk);
                if (Block == null)
                    break;
                Output.Write(Block, 0, Chunk);
                Pos += Chunk;
                Copy -= Chunk;
            }
            long Written = Pos - Start;
            if (Written < Count)
                WriteZeros(Output, Count - Written);
        }

        private static bool BuildTemplateToInternal(Stream Output, ImageBuildNode Root,
            PluginRegistry Plugins, bool ValidateOnly, out string Error)
        {
            Error = null;
            Root.Options.TryGetValue("plan.base", out var BaseDir);
            Root.Options.TryGetValue("plan.blobs", out var BlobDir);

            string TemplateText = Get(Root, "template", null);
            if (String.IsNullOrWhiteSpace(TemplateText))
            {
                Error = "Template path is empty";
                return false;
            }
            var TemplatePath = PlanContentResolver.ResolvePath(TemplateText.Trim(), BaseDir);
            if (!File.Exists(TemplatePath))
            {
                Error = $"Template not found: {TemplatePath}";
                return false;
            }

            using (var TemplateData = ImageData.OpenFile(TemplatePath))
            {
                return BuildTemplateFromData(Output, Root, Plugins, TemplateData, ValidateOnly, out Error);
            }
        }

        /// <summary>
        /// Template-mode builder operating on already opened template bytes/range view.
        /// Used by template layouts and by the direct `disk` edit commands.
        /// </summary>
        internal static bool BuildTemplateFromData(Stream Output, ImageBuildNode Root,
            PluginRegistry Plugins, ImageData TemplateData, bool ValidateOnly, out string Error)
        {
            Error = null;
            Root.Options.TryGetValue("plan.base", out var BaseDir);
            Root.Options.TryGetValue("plan.blobs", out var BlobDir);
            {
                int RequestedSector = 0;
                if (Root.Options.ContainsKey("sector-size") && !String.IsNullOrWhiteSpace(Get(Root, "sector-size", null)))
                {
                    var V = Option(Root, "sector-size", null);
                    if (!V.HasValue || (V.Value < 512) || (V.Value > 4096) || !IsPowerOfTwo(V.Value))
                    {
                        Error = "disk sector-size must be 512, 1024, 2048 or 4096";
                        return false;
                    }
                    RequestedSector = (int)V.Value;
                }

                if (!DiskImage.TryParse(TemplateData, RequestedSector, out var TemplateDisk))
                {
                    Error = "Template is not a valid disk image with a supported partition table";
                    return false;
                }

                string LayoutTable = null;
                if (Root.Options.ContainsKey("table") && !String.IsNullOrWhiteSpace(Get(Root, "table", null)))
                {
                    LayoutTable = NormalizeTable(Get(Root, "table", null));
                    if (LayoutTable == null)
                    {
                        Error = "disk table must be 'mbr', 'gpt', 'mac', 'bsd', 'sun', 'dvh', 'amiga', 'atari', 'pc98' or 'aix'";
                        return false;
                    }
                    if (LayoutTable != TemplateDisk.TableType)
                    {
                        Error = $"Template disk table is '{TemplateDisk.TableType}', layout requests '{LayoutTable}'";
                        return false;
                    }
                }

                string Table = TemplateDisk.TableType;
                int SectorBytes = TemplateDisk.SectorBytes;

                if ((Table == "mac") && (Root.Options.ContainsKey("block-size")) &&
                    !String.IsNullOrWhiteSpace(Get(Root, "block-size", null)))
                {
                    var B = Option(Root, "block-size", null);
                    if (!B.HasValue || (B.Value != TemplateDisk.BlockSize))
                    {
                        Error = $"Template Apple Partition Map block size is {TemplateDisk.BlockSize}";
                        return false;
                    }
                }
                else if ((Table == "mac") && !Root.Options.ContainsKey("block-size") &&
                    (TemplateDisk.BlockSize != Sector))
                {
                    Root.Options["block-size"] = TemplateDisk.BlockSize.ToString();
                }
                if ((Table == "mac") && !String.IsNullOrEmpty(TemplateDisk.ApmFreeName) &&
                    !Root.Options.ContainsKey("mac-free-name"))
                    Root.Options["mac-free-name"] = TemplateDisk.ApmFreeName;

                if ((Table == "sun") && (TemplateDisk.SunHeads > 0) && (TemplateDisk.SunSectors > 0))
                {
                    if (!Root.Options.ContainsKey("sun-heads"))
                        Root.Options["sun-heads"] = TemplateDisk.SunHeads.ToString();
                    if (!Root.Options.ContainsKey("sun-sectors"))
                        Root.Options["sun-sectors"] = TemplateDisk.SunSectors.ToString();
                }
                if ((Table == "atari") &&
                    ((TemplateDisk.AtariBslStart != 0) || (TemplateDisk.AtariBslCount != 0)))
                {
                    if (!Root.Options.ContainsKey("atari-bsl-start") &&
                        !Root.Options.ContainsKey("atari-bsl-count"))
                    {
                        Root.Options["atari-bsl-start"] = TemplateDisk.AtariBslStart.ToString();
                        Root.Options["atari-bsl-count"] = TemplateDisk.AtariBslCount.ToString();
                    }
                }

                long Total = Option(Root, "total", null) ?? TemplateData.Length;
                Total = RoundUp(Total, SectorBytes);
                var Align = Option(Root, "align", 1024 * 1024) ?? (1024 * 1024);
                var Seed = Get(Root, "seed", "nya");

                var Existing = new List<DiskPartition>();
                foreach (var P in TemplateDisk.Partitions)
                    if (!P.IsMetadata)
                        Existing.Add(P);

                var Slots = new Part[Existing.Count];
                var Matched = new bool[Existing.Count];
                for (int I = 0; I < Existing.Count; I++)
                    Slots[I] = TemplatePartFromExisting(Existing[I], TemplateData, Seed);

                long Cursor = 1024 * 1024;
                foreach (var P in Existing)
                    Cursor = Math.Max(Cursor, P.Offset + P.Size);

                var NewParts = new List<Part>();

                foreach (var Child in Root.Children)
                {
                    int Match = -1;
                    for (int I = 0; I < Existing.Count; I++)
                    {
                        if (!Matched[I] && String.Equals(Existing[I].Name, Child.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            Match = I;
                            break;
                        }
                    }

                    bool Remove = IsTrueOption(Get(Child, "remove", Get(Child, "removed", Get(Child, "drop", null))));
                    if (Remove)
                    {
                        if (Match >= 0)
                        {
                            Matched[Match] = true;
                            Slots[Match] = null;
                        }
                        continue;
                    }

                    byte[] Data = null;
                    string FilePath = null;
                    long DataLength = 0;
                    bool Skip = false;
                    Func<Stream, string> WriteData = null;
                    bool HasContent = TemplateHasContent(Child);
                    if (HasContent)
                    {
                        if (!ResolveTemplateContent(Child, Plugins, BaseDir, BlobDir,
                            out Data, out FilePath, out DataLength, out Skip, out WriteData, out Error))
                            return false;
                        if (Skip)
                        {
                            Data = new byte[0];
                            FilePath = null;
                            DataLength = 0;
                            WriteData = null;
                        }
                    }

                    long Offset;
                    if (Child.Offset.HasValue)
                        Offset = Child.Offset.Value;
                    else if (Match >= 0)
                        Offset = Existing[Match].Offset;
                    else
                        Offset = RoundUp(Cursor, Align);

                    long Size;
                    if (Child.Size.HasValue)
                        Size = Child.Size.Value;
                    else if ((Match >= 0) && !Child.SizeAuto)
                        Size = Existing[Match].Size;
                    else if ((Match >= 0) && !HasContent)
                        Size = Existing[Match].Size;
                    else
                        Size = RoundUp(DataLength, SectorBytes);

                    if (Size < DataLength)
                    {
                        Error = $"Partition '{Child.Name}' is too small for its content ({Size} < {DataLength} bytes)";
                        return false;
                    }
                    Size = RoundUp(Size, SectorBytes);
                    if ((Offset % SectorBytes) != 0)
                    {
                        Error = $"Partition '{Child.Name}' offset 0x{Offset:x} is not sector aligned";
                        return false;
                    }

                    Part Target;
                    if (Match >= 0)
                    {
                        Target = Slots[Match];
                        Target.Name = String.IsNullOrEmpty(Child.Name) ? Existing[Match].Name : Child.Name;
                        Target.Offset = Offset;
                        Target.Size = Size;
                        if (HasContent)
                        {
                            Target.Data = Data;
                            Target.FilePath = FilePath;
                            Target.DataLength = DataLength;
                            Target.WriteData = WriteData;
                        }
                        else
                        {
                            long CopyLength = Math.Min(Existing[Match].Size, Size);
                            CopyLength = Math.Min(CopyLength, Math.Max(0L, TemplateData.Length - Existing[Match].Offset));
                            Target.Data = null;
                            Target.FilePath = null;
                            Target.DataLength = CopyLength;
                            Target.WriteData = TemplateCopyDelegate(TemplateData, Existing[Match].Offset, CopyLength);
                        }
                    }
                    else
                    {
                        Target = new Part
                        {
                            Offset = Offset,
                            Size = Size
                        };
                        TemplateDefaults(Target, String.IsNullOrEmpty(Child.Name) ? ("partition" + (NewParts.Count + 1)) : Child.Name, Seed);
                        if (HasContent)
                        {
                            Target.Data = Data;
                            Target.FilePath = FilePath;
                            Target.DataLength = DataLength;
                            Target.WriteData = WriteData;
                        }
                        else
                        {
                            if (!Child.Size.HasValue)
                            {
                                Error = $"New partition '{Child.Name}' needs content or an explicit size";
                                return false;
                            }
                            Target.Data = new byte[0];
                            Target.DataLength = 0;
                        }
                        NewParts.Add(Target);
                    }

                    if (!ApplyTemplateOptions(Child, Target, out Error))
                        return false;

                    if (Match >= 0)
                        Matched[Match] = true;

                    Cursor = Math.Max(Cursor, Offset + Size);
                }

                var Parts = new List<Part>();
                for (int I = 0; I < Slots.Length; I++)
                    if (Slots[I] != null)
                        Parts.Add(Slots[I]);
                Parts.AddRange(NewParts);

                Guid? InheritedGuid = null;
                if ((Table == "gpt") && !String.IsNullOrEmpty(TemplateDisk.DiskGuid) &&
                    Guid.TryParse(TemplateDisk.DiskGuid, out var ParsedGuid))
                    InheritedGuid = ParsedGuid;
                if (!ResolveDiskGuid(Root, Seed, InheritedGuid, out var ResolvedDiskGuid, out Error))
                    return false;

                return WriteTemplatePartsTo(Output, Root, Table, SectorBytes, Total, ResolvedDiskGuid,
                    Parts, ValidateOnly, TemplateData, out Error);
            }
        }

        private static bool WriteTemplatePartsTo(Stream Output, ImageBuildNode Root, string Table,
            int SectorBytes, long Total, Guid DiskGuid, List<Part> Parts, bool ValidateOnly,
            ImageData TemplateData, out string Error)
        {
            Error = null;
            long Cursor = 0;
            foreach (var P in Parts)
                Cursor = Math.Max(Cursor, P.Offset + P.Size);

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
                    int Base = I * GptEntrySize;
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
                if ((TemplateData != null) && (TemplateData.Length >= SectorBytes))
                {
                    var OldBoot = TemplateData.ReadArray(0, SectorBytes);
                    if (OldBoot != null)
                        Buffer.BlockCopy(OldBoot, 0, Protective, 0, SectorBytes);
                }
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

                WriteGap(Output, TemplateData, Pos, FirstUsable * SectorBytes - Pos);
                Pos = FirstUsable * SectorBytes;

                foreach (var Part in Sorted)
                {
                    if (Part.Offset < Pos)
                    {
                        Error = $"Partition '{Part.Name}' overlaps the previous data";
                        return false;
                    }
                    WriteGap(Output, TemplateData, Pos, Part.Offset - Pos);
                    if (!WritePart(Output, Part, out Error))
                        return false;
                    Pos = Part.Offset + Part.DataLength;
                    WriteZeros(Output, Part.Offset + Part.Size - Pos);
                    Pos = Part.Offset + Part.Size;
                }

                WriteGap(Output, TemplateData, Pos, BackupEntriesLba * SectorBytes - Pos);
                Pos = BackupEntriesLba * SectorBytes;
                Output.Write(Entries, 0, Entries.Length);
                Pos += Entries.Length;

                var BackupHeader = new byte[SectorBytes];
                WriteGptHeader(BackupHeader, 0, TotalSectors - 1, 1, FirstUsable, LastUsable,
                    DiskGuid, BackupEntriesLba, EntriesCrc);
                WriteGap(Output, TemplateData, Pos, (TotalSectors - 1) * SectorBytes - Pos);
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

            if ((Table == "mbr") && (TemplateData != null) && (TemplateData.Length >= 512))
            {
                int BootBytes = (int)Math.Min(SectorBytes,
                    Math.Min(TemplateData.Length, Header.Length));
                var OldBoot = TemplateData.ReadArray(0, BootBytes);
                if (OldBoot != null)
                {
                    var Entries = new byte[64];
                    Buffer.BlockCopy(Header, 446, Entries, 0, 64);
                    Buffer.BlockCopy(OldBoot, 0, Header, 0, BootBytes);
                    Buffer.BlockCopy(Entries, 0, Header, 446, 64);
                    Header[510] = 0x55;
                    Header[511] = 0xAA;
                }
            }

            if (!ValidateTableExtras(ExtraWrites, Sorted, Header.Length, Total, out HeaderError))
            {
                Error = HeaderError;
                return false;
            }

            if (ValidateOnly)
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
                WriteTemplateGapWithExtras(Output, TemplateData, WritePos, Part.Offset - WritePos,
                    ExtraWrites, ref ExtraIndex);
                if (!WritePart(Output, Part, out Error))
                    return false;
                WritePos = Part.Offset + Part.DataLength;
                WriteZeros(Output, Part.Offset + Part.Size - WritePos);
                WritePos = Part.Offset + Part.Size;
            }

            WriteTemplateGapWithExtras(Output, TemplateData, WritePos, Total - WritePos,
                ExtraWrites, ref ExtraIndex);
            return true;
        }

        private static void WriteTemplateGapWithExtras(Stream Output, ImageData TemplateData,
            long Start, long Length, List<TableExtraWrite> Extras, ref int ExtraIndex)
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
                WriteGap(Output, TemplateData, Pos, E.Offset - Pos);
                Output.Write(E.Data, 0, E.Data.Length);
                Pos = E.Offset + E.Data.Length;
                ExtraIndex++;
            }
            WriteGap(Output, TemplateData, Pos, End - Pos);
        }
    }
}
