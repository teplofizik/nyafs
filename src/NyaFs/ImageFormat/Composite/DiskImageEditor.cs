using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using NyaFs.ImageFormat.Plugins;
using NyaFs.ImageFormat.Plugins.ImagePlugins.CompositeImagePlugins;

namespace NyaFs.ImageFormat.Composite
{
    /// <summary>One direct edit request for a loaded MBR/GPT disk plan.</summary>
    internal sealed class DiskEditRequest
    {
        public string Action = "";
        public string Name = "";
        public string SizeText;
        public string OffsetText;
        public string AlignText;
        public string FilePath;
        public readonly Dictionary<string, string> Options =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Applies direct partition edits (add/remove/resize/move) to a loaded disk
    /// build plan. The image is rebuilt through the template builder so GPT/MBR
    /// metadata (CRCs, GUIDs, attributes, EBR chain, boot code) stays valid, and
    /// the plan's root/partition nodes are synchronized with the new layout.
    /// </summary>
    internal static class DiskImageEditor
    {
        internal static bool Apply(ImageBuildNode Root, PluginRegistry Plugins, DiskEditRequest Request,
            out string Error, out ImageBuildNode RemovedNode, out string Message)
        {
            Error = null;
            Message = null;
            RemovedNode = null;

            if ((Root == null) || (Root.Raw == null))
            {
                Error = "No loaded disk image is available";
                return false;
            }
            if (!String.Equals(Root.Format, "disk", StringComparison.OrdinalIgnoreCase) ||
                Root.Options.ContainsKey("plan.layout"))
            {
                Error = "disk commands work only on a loaded disk image (not on a layout template)";
                return false;
            }

            int SectorHint = 0;
            if (Root.Options.TryGetValue("sector-size", out var SectorText) &&
                !String.IsNullOrWhiteSpace(SectorText))
            {
                if (!Int32.TryParse(SectorText.Trim(), out SectorHint) || (SectorHint <= 0))
                {
                    Error = $"Invalid disk sector-size option '{SectorText}'";
                    return false;
                }
            }

            long OriginalLength = Root.Raw.Length;
            byte[] NewBytes;
            long NewOffset = 0;
            long NewSize = 0;
            string AddedName = null;
            using (var CurrentData = new ImageData(Root.Raw))
            {
                if (!DiskImage.TryParse(CurrentData, SectorHint, out var Disk))
                {
                    Error = "Loaded image is not a valid disk with a supported partition table";
                    return false;
                }

                string Table = Disk.TableType;
                if ((Table != "mbr") && (Table != "gpt"))
                {
                    Error = $"Direct disk commands support only MBR and GPT tables (loaded table is '{Table}'); " +
                        "use layout export/template for other tables";
                    return false;
                }

                int SectorBytes = Disk.SectorBytes;
                if ((SectorBytes < 512) || ((OriginalLength % SectorBytes) != 0))
                {
                    Error = "Disk size is not aligned to its logical sector size";
                    return false;
                }

                var Parts = new List<DiskPartition>();
                foreach (var P in Disk.Partitions)
                    if (!P.IsMetadata)
                        Parts.Add(P);

                string Action = (Request.Action ?? "").Trim().ToLowerInvariant();
                DiskPartition Target = null;
                if (Action != "add")
                {
                    Target = FindPartition(Parts, Request.Name);
                    if (Target == null)
                    {
                        Error = $"Disk partition '{Request.Name}' is not found";
                        return false;
                    }
                }

                var TempRoot = new ImageBuildNode
                {
                    Name = "disk",
                    Path = "",
                    Kind = ImageKind.Unknown,
                    Format = "disk"
                };
                TempRoot.Options["sector-size"] = SectorBytes.ToString();
                long Total = OriginalLength;
                TempRoot.Options["total"] = Total.ToString();
                if (Root.Options.TryGetValue("seed", out var SeedValue) &&
                    !String.IsNullOrWhiteSpace(SeedValue))
                    TempRoot.Options["seed"] = SeedValue;

                var Directive = new ImageBuildNode
                {
                    Name = Target != null ? Target.Name : Request.Name,
                    Path = Target != null ? Target.Name : Request.Name,
                    Kind = ImageKind.Unknown
                };

                if (Action == "remove")
                {
                    Directive.Options["remove"] = "true";
                }
                else if (Action == "resize")
                {
                    if (!TryParseSize(Request.SizeText, out NewSize) || (NewSize <= 0))
                    {
                        Error = $"Invalid size '{Request.SizeText}'";
                        return false;
                    }
                    NewSize = RoundUp(NewSize, SectorBytes);
                    Directive.Size = NewSize;
                }
                else if (Action == "move")
                {
                    if (!TryParseSize(Request.OffsetText, out NewOffset) || (NewOffset < 0))
                    {
                        Error = $"Invalid offset '{Request.OffsetText}'";
                        return false;
                    }
                    if ((NewOffset % SectorBytes) != 0)
                    {
                        Error = $"Offset 0x{NewOffset:x} is not aligned to sector size {SectorBytes}";
                        return false;
                    }
                    Directive.Offset = NewOffset;
                }
                else if (Action == "add")
                {
                    string Name = (Request.Name ?? "").Trim();
                    if (Name.Length == 0)
                    {
                        Error = "Partition name is required";
                        return false;
                    }
                    if (FindPartition(Parts, Name) != null)
                    {
                        Error = $"Partition '{Name}' already exists";
                        return false;
                    }

                    bool Logical = false;
                    bool Bootable = false;
                    if (!ValidateAddOptions(Table, Request, Directive, ref Logical, ref Bootable, out Error))
                        return false;

                    if (Table == "mbr")
                    {
                        int ExistingPrimary = 0;
                        int ExistingLogical = 0;
                        foreach (var P in Parts)
                        {
                            if (P.IsLogical)
                                ExistingLogical++;
                            else
                                ExistingPrimary++;
                        }

                        if (Logical)
                        {
                            if (ExistingLogical >= 128)
                            {
                                Error = "MBR supports at most 128 logical partitions";
                                return false;
                            }
                            if (ExistingPrimary >= 4)
                            {
                                Error = "MBR logical partitions need a primary slot for the extended partition (max 3 primary)";
                                return false;
                            }
                        }
                        else
                        {
                            int MaxPrimary = (ExistingLogical > 0) ? 3 : 4;
                            if (ExistingPrimary >= MaxPrimary)
                            {
                                Error = (ExistingLogical > 0)
                                    ? "MBR supports at most 3 primary partitions when logical partitions are present"
                                    : "MBR supports at most 4 primary partitions; use logical=true or add to a GPT disk";
                                return false;
                            }
                        }
                    }
                    else
                    {
                        if (!Directive.Options.ContainsKey("partition-guid"))
                            Directive.Options["partition-guid"] = Guid.NewGuid().ToString();
                    }

                    string SizeText = Request.SizeText;
                    if (String.IsNullOrWhiteSpace(SizeText) && !String.IsNullOrWhiteSpace(Request.FilePath))
                        SizeText = "auto";
                    if (String.IsNullOrWhiteSpace(SizeText))
                    {
                        Error = "New partition needs a size (or file=...)";
                        return false;
                    }
                    if (!TryParseSize(SizeText, out NewSize))
                    {
                        if (!String.Equals((SizeText ?? "").Trim(), "auto", StringComparison.OrdinalIgnoreCase))
                        {
                            Error = $"Invalid size '{SizeText}'";
                            return false;
                        }
                        if (String.IsNullOrWhiteSpace(Request.FilePath))
                        {
                            Error = "Size 'auto' requires file=<path>";
                            return false;
                        }
                        long FileBytes;
                        try { FileBytes = new FileInfo(Request.FilePath).Length; }
                        catch (Exception E)
                        {
                            Error = $"Cannot read content file '{Request.FilePath}': {E.Message}";
                            return false;
                        }
                        NewSize = FileBytes;
                    }
                    if (NewSize <= 0)
                    {
                        Error = "New partition size must be positive";
                        return false;
                    }
                    if (!String.IsNullOrWhiteSpace(Request.FilePath))
                    {
                        long FileBytes;
                        try { FileBytes = new FileInfo(Request.FilePath).Length; }
                        catch (Exception E)
                        {
                            Error = $"Cannot read content file '{Request.FilePath}': {E.Message}";
                            return false;
                        }
                        if (FileBytes > NewSize)
                        {
                            Error = $"Content file '{Request.FilePath}' ({FileBytes} bytes) is larger than the partition ({NewSize} bytes)";
                            return false;
                        }
                    }
                    NewSize = RoundUp(NewSize, SectorBytes);

                    List<KeyValuePair<long, long>> Occupied;
                    long UsableStart;
                    long UsableEnd;
                    if (!GetUsableArea(Disk, OriginalLength, SectorBytes, out UsableStart, out UsableEnd, out Error))
                        return false;
                    Occupied = CollectOccupied(Parts, Table, SectorBytes);

                    long Align = 1024 * 1024;
                    if (!String.IsNullOrWhiteSpace(Request.AlignText))
                    {
                        if (!TryParseSize(Request.AlignText, out Align) || (Align <= 0))
                        {
                            Error = $"Invalid align '{Request.AlignText}'";
                            return false;
                        }
                        if ((Align < SectorBytes) || ((Align % SectorBytes) != 0))
                        {
                            Error = $"Align 0x{Align:x} must be a multiple of sector size {SectorBytes}";
                            return false;
                        }
                    }

                    bool NeedEbr = (Table == "mbr") && Logical;
                    if (!String.IsNullOrWhiteSpace(Request.OffsetText))
                    {
                        if (!TryParseSize(Request.OffsetText, out NewOffset) || (NewOffset < 0))
                        {
                            Error = $"Invalid offset '{Request.OffsetText}'";
                            return false;
                        }
                        if ((NewOffset % SectorBytes) != 0)
                        {
                            Error = $"Offset 0x{NewOffset:x} is not aligned to sector size {SectorBytes}";
                            return false;
                        }
                        long NeedStart = NeedEbr ? NewOffset - SectorBytes : NewOffset;
                        if (NeedStart < UsableStart)
                        {
                            Error = $"Partition '{Name}' starts inside disk table metadata (usable start 0x{UsableStart:x})";
                            return false;
                        }
                        if (NewOffset + NewSize > UsableEnd)
                        {
                            Error = $"Partition '{Name}' extends beyond the usable disk area (end 0x{UsableEnd:x})";
                            return false;
                        }
                        if (!IsFree(Occupied, NeedStart, NewOffset + NewSize))
                        {
                            Error = $"Partition '{Name}' range 0x{NeedStart:x}..0x{NewOffset + NewSize:x} overlaps an existing partition";
                            return false;
                        }
                    }
                    else
                    {
                        if (!TryFindFreeOffset(Occupied, UsableStart, UsableEnd, NewSize, Align,
                            NeedEbr, SectorBytes, out NewOffset))
                        {
                            Error = $"No free space for partition '{Name}' (size 0x{NewSize:x})";
                            return false;
                        }
                    }

                    Directive.Offset = NewOffset;
                    Directive.Size = NewSize;
                    if (!String.IsNullOrWhiteSpace(Request.FilePath))
                    {
                        Directive.Content = new PlanContent { File = Path.GetFullPath(Request.FilePath) };
                    }
                }
                else
                {
                    Error = $"Unknown disk action '{Request.Action}'";
                    return false;
                }

                TempRoot.Children.Add(Directive);

                byte[] Built;
                using (var Output = new MemoryStream())
                {
                    if (!DiskImageBuilder.BuildTemplateFromData(Output, TempRoot, Plugins,
                        CurrentData, false, out Error))
                        return false;
                    Built = Output.ToArray();
                }
                NewBytes = Built;
            }

            if (!DiskImage.TryParse(NewBytes, SectorHint > 0 ? SectorHint : 0, out var ResultDisk))
            {
                // MBR 4Kn needs the explicit sector size from the old disk.
                if (!DiskImage.TryParse(NewBytes, out ResultDisk))
                {
                    Error = "Internal error: rebuilt disk image cannot be parsed";
                    return false;
                }
            }

            var NewParts = new List<DiskPartition>();
            foreach (var P in ResultDisk.Partitions)
                if (!P.IsMetadata)
                    NewParts.Add(P);

            // Determine the operation/result details before mutating the plan.
            string ActionName = (Request.Action ?? "").Trim().ToLowerInvariant();
            if (ActionName == "remove")
            {
                foreach (var Child in Root.Children)
                {
                    if (String.Equals(Child.Name, Request.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        RemovedNode = Child;
                        break;
                    }
                }
                if (RemovedNode != null)
                    Root.Children.Remove(RemovedNode);
                else
                {
                    // Name might have been reassigned (e.g. case or inspector unique name);
                    // find a plan child that vanished from the new partition set.
                    foreach (var Child in Root.Children)
                    {
                        if (FindPartition(NewParts, Child.Name) == null)
                        {
                            RemovedNode = Child;
                            break;
                        }
                    }
                    if (RemovedNode != null)
                        Root.Children.Remove(RemovedNode);
                }
            }

            Root.Raw = NewBytes;
            if (Root.Options.ContainsKey("total"))
                Root.Options["total"] = NewBytes.Length.ToString();

            // Synchronize existing partition nodes with the new geometry/content.
            foreach (var Child in Root.Children)
            {
                var P = FindPartition(NewParts, Child.Name);
                if (P == null)
                    continue;
                SyncNode(Child, P, NewBytes);
            }

            if (ActionName == "add")
            {
                // Locate the newly created partition by its offset/size.
                DiskPartition Added = null;
                foreach (var P in NewParts)
                {
                    if ((P.Offset == NewOffset) && (P.Size == NewSize))
                    {
                        Added = P;
                        break;
                    }
                }
                if (Added == null)
                {
                    Error = "Internal error: added partition was not found in the rebuilt disk";
                    return false;
                }
                AddedName = Added.Name;
                var Child = new ImageBuildNode
                {
                    Name = Added.Name,
                    Path = Added.Name,
                    Container = "disk",
                    Kind = ImageKind.Unknown,
                    Offset = Added.Offset,
                    Size = Added.Size,
                    Raw = Added.Read(NewBytes)
                };
                foreach (var Option in DiskImagePlugin.PartitionOptions(ResultDisk.TableType, Added))
                    Child.Options[Option.Key] = Option.Value;
                Root.Children.Add(Child);
            }

            // Rebuild Align/size info for the message.
            if (ActionName == "remove")
                Message = $"Removed disk partition '{Request.Name}'";
            else if (ActionName == "resize")
                Message = $"Resized disk partition '{Request.Name}' to 0x{NewSize:x} bytes";
            else if (ActionName == "move")
                Message = $"Moved disk partition '{Request.Name}' to 0x{NewOffset:x}";
            else if (ActionName == "add")
                Message = $"Added disk partition '{AddedName}' at 0x{NewOffset:x} size 0x{NewSize:x}";
            return true;
        }

        private static DiskPartition FindPartition(List<DiskPartition> Parts, string Name)
        {
            if (String.IsNullOrEmpty(Name))
                return null;
            foreach (var P in Parts)
                if (String.Equals(P.Name, Name, StringComparison.OrdinalIgnoreCase))
                    return P;
            return null;
        }

        private static void SyncNode(ImageBuildNode Node, DiskPartition Partition, byte[] DiskBytes)
        {
            Node.Offset = Partition.Offset;
            Node.Size = Partition.Size;
            Node.Raw = Partition.Read(DiskBytes);
        }

        private static bool GetUsableArea(DiskImage Disk, long DiskLength, int SectorBytes,
            out long Start, out long End, out string Error)
        {
            Error = null;
            long DiskSectors = DiskLength / SectorBytes;
            if (Disk.TableType == "gpt")
            {
                long First = (Disk.FirstUsableLba > 0) ? Disk.FirstUsableLba : 2;
                long Last = (Disk.LastUsableLba >= Disk.FirstUsableLba) ? Disk.LastUsableLba : (DiskSectors - 1);
                Start = First * SectorBytes;
                End = Math.Min(DiskLength, (Last + 1) * SectorBytes);
            }
            else
            {
                Start = SectorBytes;
                End = DiskSectors * SectorBytes;
            }
            if (End <= Start)
            {
                Error = "Disk has no usable area";
                return false;
            }
            return true;
        }

        private static List<KeyValuePair<long, long>> CollectOccupied(List<DiskPartition> Parts,
            string Table, int SectorBytes)
        {
            var Result = new List<KeyValuePair<long, long>>();
            foreach (var P in Parts)
            {
                Result.Add(new KeyValuePair<long, long>(P.Offset, P.Offset + P.Size));
                if ((Table == "mbr") && P.IsLogical && (P.Offset >= SectorBytes))
                {
                    // The EBR sector immediately before a logical partition is occupied metadata.
                    Result.Add(new KeyValuePair<long, long>(P.Offset - SectorBytes, P.Offset));
                }
            }
            Result.Sort((A, B) => A.Key.CompareTo(B.Key));
            return Result;
        }

        private static bool IsFree(List<KeyValuePair<long, long>> Occupied, long Start, long End)
        {
            if (End <= Start)
                return false;
            foreach (var R in Occupied)
            {
                if ((Start < R.Value) && (End > R.Key))
                    return false;
            }
            return true;
        }

        private static bool TryFindFreeOffset(List<KeyValuePair<long, long>> Occupied,
            long UsableStart, long UsableEnd, long Size, long Align, bool NeedEbr,
            int SectorBytes, out long Offset)
        {
            Offset = 0;
            long Cursor = UsableStart;
            foreach (var R in Occupied)
            {
                long GapStart = Cursor;
                long GapEnd = Math.Min(R.Key, UsableEnd);
                if (GapEnd > GapStart && TryPlaceInGap(GapStart, GapEnd, Size, Align, NeedEbr,
                    SectorBytes, out Offset))
                    return true;
                if (R.Value > Cursor)
                    Cursor = R.Value;
                if (Cursor >= UsableEnd)
                    break;
            }
            if ((Cursor < UsableEnd) && TryPlaceInGap(Cursor, UsableEnd, Size, Align, NeedEbr,
                SectorBytes, out Offset))
                return true;
            return false;
        }

        private static bool TryPlaceInGap(long GapStart, long GapEnd, long Size, long Align,
            bool NeedEbr, int SectorBytes, out long Offset)
        {
            Offset = 0;
            long NeedBefore = NeedEbr ? SectorBytes : 0;
            long MinOffset = GapStart + NeedBefore;
            long Candidate;
            if ((Align <= 1) || ((MinOffset % Align) == 0))
                Candidate = MinOffset;
            else
                Candidate = MinOffset + (Align - (MinOffset % Align));
            if ((Candidate < MinOffset) || (Candidate + Size > GapEnd))
                return false;
            Offset = Candidate;
            return true;
        }

        private static bool ValidateAddOptions(string Table, DiskEditRequest Request,
            ImageBuildNode Directive, ref bool Logical, ref bool Bootable, out string Error)
        {
            Error = null;
            foreach (var Option in Request.Options)
            {
                string Key = Option.Key.ToLowerInvariant();
                string Value = (Option.Value ?? "").Trim();
                if (Table == "mbr")
                {
                    switch (Key)
                    {
                        case "mbr-type":
                            {
                                ulong Type;
                                if (!ParseUnsigned(Value, out Type) || (Type > 0xFF))
                                {
                                    Error = $"Invalid mbr-type '{Value}'";
                                    return false;
                                }
                                Directive.Options["mbr-type"] = "0x" + Type.ToString("X2");
                                break;
                            }
                        case "mbr-bootable":
                        case "bootable":
                            if (!ParseBool(Value, out Bootable))
                            {
                                Error = $"Invalid boolean '{Value}' for {Option.Key}";
                                return false;
                            }
                            Directive.Options["mbr-bootable"] = Bootable ? "true" : "false";
                            break;
                        case "mbr-logical":
                        case "logical":
                            if (!ParseBool(Value, out Logical))
                            {
                                Error = $"Invalid boolean '{Value}' for {Option.Key}";
                                return false;
                            }
                            Directive.Options["mbr-logical"] = Logical ? "true" : "false";
                            break;
                        default:
                            Error = $"Unknown MBR partition option '{Option.Key}' (supported: mbr-type, bootable, logical, mbr-bootable, mbr-logical)";
                            return false;
                    }
                }
                else
                {
                    switch (Key)
                    {
                        case "type-guid":
                            if (!Guid.TryParse(Value, out var TypeGuid))
                            {
                                Error = $"Invalid type-guid '{Value}'";
                                return false;
                            }
                            Directive.Options["type-guid"] = TypeGuid.ToString();
                            break;
                        case "partition-guid":
                            if (!Guid.TryParse(Value, out var PartGuid))
                            {
                                Error = $"Invalid partition-guid '{Value}'";
                                return false;
                            }
                            Directive.Options["partition-guid"] = PartGuid.ToString();
                            break;
                        case "partition-attributes":
                        case "gpt-attributes":
                        case "attributes":
                            {
                                ulong Attributes;
                                if (!ParseUnsigned(Value, out Attributes))
                                {
                                    Error = $"Invalid partition attributes '{Value}'";
                                    return false;
                                }
                                Directive.Options["partition-attributes"] = "0x" + Attributes.ToString("X");
                                break;
                            }
                        default:
                            Error = $"Unknown GPT partition option '{Option.Key}' (supported: type-guid, partition-guid, partition-attributes/attributes)";
                            return false;
                    }
                }
            }
            return true;
        }

        private static bool TryParseSize(string Text, out long Value)
        {
            Value = 0;
            if (String.IsNullOrWhiteSpace(Text))
                return false;
            long? Parsed = PlanDocument.ParseSize(Text.Trim(), out var Auto);
            if (Auto || !Parsed.HasValue)
                return false;
            Value = Parsed.Value;
            return true;
        }

        private static bool ParseUnsigned(string Text, out ulong Value)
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

        private static bool ParseBool(string Text, out bool Value)
        {
            Value = false;
            var S = (Text ?? "").Trim().ToLowerInvariant();
            if ((S == "1") || (S == "true") || (S == "yes") || (S == "on"))
            {
                Value = true;
                return true;
            }
            if ((S == "0") || (S == "false") || (S == "no") || (S == "off"))
            {
                Value = false;
                return true;
            }
            return false;
        }

        private static long RoundUp(long Value, long Align)
        {
            if (Align <= 1)
                return Value;
            return ((Value + Align - 1) / Align) * Align;
        }
    }
}
