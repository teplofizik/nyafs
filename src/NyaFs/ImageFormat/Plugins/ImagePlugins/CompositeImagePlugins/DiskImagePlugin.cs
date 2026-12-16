using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.ImageFormat.Composite;
using NyaFs.ImageFormat.Plugins;
using NyaFs.ImageFormat.Plugins.Base;

namespace NyaFs.ImageFormat.Plugins.ImagePlugins.CompositeImagePlugins
{
    /// <summary>
    /// Generic raw MBR/GPT disk image. Partitions are returned as Unknown so the
    /// normal pipeline detects the filesystem/kernel inside each one.
    /// </summary>
    public class DiskImagePlugin : CompositeImagePlugin
    {
        public DiskImagePlugin() : base("image.disk", "disk")
        {
        }

        private static string TableDescription(string TableType)
        {
            switch (TableType)
            {
                case "gpt": return "GPT";
                case "mbr": return "MBR";
                case "mac": return "Apple Partition Map";
                case "bsd": return "BSD disklabel";
                case "sun": return "Sun disklabel";
                case "dvh": return "SGI DVH";
                case "amiga": return "Amiga RDB";
                case "atari": return "Atari partition table";
                case "pc98": return "PC-98 partition table";
                case "aix": return "AIX LVM";
                default: return "disk";
            }
        }

        public override bool SupportWrite => true;
        public override bool PreserveUnknownChildren => true;

        // A dropped partition keeps its table entry but is blanked (0x00).
        public override bool SupportChildDrop => true;

        public override FilesystemOption[] Options => new[]
        {
            new FilesystemOption("sector-size", FilesystemOptionType.Enum, "auto",
                "Logical sector size override (MBR 4Kn)",
                new[] { "auto", "512", "1024", "2048", "4096" })
        };

        private static bool ParseDisk(ImageData Image, out DiskImage Disk) =>
            DiskImage.TryParse(Image, Image?.SectorSizeHint ?? 0, out Disk);

        public override bool DetectImage(ImageData Image)
        {
            if (Image.Length < DiskImage.SectorSize)
                return false;
            return ParseDisk(Image, out _);
        }

        internal static Dictionary<string, string> PartitionOptions(string TableType, DiskPartition Partition)
        {
            var Options = new Dictionary<string, string>();
            switch (TableType)
            {
                case "mbr":
                    Options["mbr-type"] = "0x" + Partition.MbrType.ToString("X2");
                    if (Partition.Bootable)
                        Options["mbr-bootable"] = "true";
                    if (Partition.IsLogical)
                        Options["mbr-logical"] = "true";
                    break;
                case "gpt":
                    Options["type-guid"] = Partition.TypeGuid;
                    Options["partition-guid"] = Partition.PartitionGuid;
                    if (Partition.Attributes != 0)
                        Options["partition-attributes"] = "0x" + Partition.Attributes.ToString("X");
                    break;
                case "mac":
                    if (!string.IsNullOrEmpty(Partition.TypeName))
                        Options["mac-type"] = Partition.TypeName;
                    if (Partition.ApmStatus != 0x33)
                        Options["mac-status"] = "0x" + Partition.ApmStatus.ToString("X");
                    break;
                case "bsd":
                    Options["bsd-type"] = Partition.TypeCode.ToString();
                    break;
                case "sun":
                    Options["sun-type"] = "0x" + Partition.TypeCode.ToString("X2");
                    break;
                case "dvh":
                    Options["dvh-type"] = Partition.TypeCode.ToString();
                    break;
                case "atari":
                    if (!string.IsNullOrEmpty(Partition.TypeName))
                        Options["atari-id"] = Partition.TypeName;
                    if (Partition.IsLogical)
                        Options["atari-logical"] = "true";
                    break;
                case "pc98":
                    Options["pc98-type"] = "0x" + Partition.TypeCode.ToString("X4");
                    break;
            }
            return Options;
        }

        public override IEnumerable<KeyValuePair<string, string>> ReadOptions(ImageData Image)
        {
            if (!ParseDisk(Image, out var Disk))
                yield break;

            yield return new KeyValuePair<string, string>("table", Disk.TableType);
            yield return new KeyValuePair<string, string>("total", Image.Length.ToString());
            if (Disk.SectorBytes != DiskImage.SectorSize)
                yield return new KeyValuePair<string, string>("sector-size", Disk.SectorBytes.ToString());
            if ((Disk.TableType == "mac") && (Disk.BlockSize != DiskImage.SectorSize))
                yield return new KeyValuePair<string, string>("block-size", Disk.BlockSize.ToString());
            if ((Disk.TableType == "gpt") && !String.IsNullOrEmpty(Disk.DiskGuid))
                yield return new KeyValuePair<string, string>("disk-guid", Disk.DiskGuid);
            if ((Disk.TableType == "mac") && !String.IsNullOrEmpty(Disk.ApmFreeName))
                yield return new KeyValuePair<string, string>("mac-free-name", Disk.ApmFreeName);
            if ((Disk.TableType == "sun") && (Disk.SunHeads > 0) && (Disk.SunSectors > 0))
            {
                yield return new KeyValuePair<string, string>("sun-heads", Disk.SunHeads.ToString());
                yield return new KeyValuePair<string, string>("sun-sectors", Disk.SunSectors.ToString());
            }
            if (Disk.TableType == "atari")
            {
                if (Disk.AtariXgm)
                {
                    yield return new KeyValuePair<string, string>("atari-xgm", "true");
                    yield return new KeyValuePair<string, string>("atari-xgm-primary", Disk.AtariXgmPrimaryCount.ToString());
                }
                if ((Disk.AtariBslStart != 0) || (Disk.AtariBslCount != 0))
                {
                    yield return new KeyValuePair<string, string>("atari-bsl-start", Disk.AtariBslStart.ToString());
                    yield return new KeyValuePair<string, string>("atari-bsl-count", Disk.AtariBslCount.ToString());
                }
            }
        }

        public override ContainedImage[] GetImages(ImageData Image)
        {
            if (!ParseDisk(Image, out var Disk))
                return new ContainedImage[0];

            // Small/memory-backed images keep returning a plain byte[] payload (legacy
            // behaviour); larger ones expose a range view so nothing is copied.
            var Raw = Image.RawOrNull;

            var Result = new List<ContainedImage>();
            foreach (var Partition in Disk.Partitions)
            {
                if (Partition.IsMetadata)
                    continue;

                // Truncated SD images may end before the declared partition slot.
                // Keep the slot visible but do not feed partial filesystem data.
                var Truncated = (Partition.Offset + Partition.Size) > Image.Length;
                var Alt = ((Partition.ChsStartLba > 0) && (Partition.ChsStartLba != Partition.StartLba))
                    ? Partition.ChsStartLba * Partition.BlockSize
                    : -1;
                var Options = PartitionOptions(Disk.TableType, Partition);

                if (Raw != null)
                {
                    var Content = Partition.Read(Raw);
                    if (Content == null)
                        continue;

                    Result.Add(new ContainedImage(Partition.Name, ImageKind.Unknown,
                        Truncated ? "truncated" : null,
                        Partition.Offset, Partition.Size, Truncated ? null : Content,
                        AltOffset: Alt, Options: Options));
                }
                else
                {
                    var View = Partition.Open(Image);
                    if (View == null)
                        continue;

                    Result.Add(new ContainedImage(Partition.Name, ImageKind.Unknown,
                        Truncated ? "truncated" : null,
                        Partition.Offset, Partition.Size, null,
                        ContentData: Truncated ? null : View, AltOffset: Alt, Options: Options));
                }
            }
            return Result.ToArray();
        }

        private struct DiskRange
        {
            public long Offset;
            public long Size;
        }

        private static string DescribeLayout(DiskImage Disk, long DiskLength)
        {
            var Sb = new StringBuilder();
            Sb.Append(TableDescription(Disk.TableType)).Append(" disk image (sector-size=")
                .Append(Disk.SectorBytes);

            var UserParts = new List<DiskPartition>();
            foreach (var P in Disk.Partitions)
                if (!P.IsMetadata)
                    UserParts.Add(P);

            Sb.Append(", partitions=").Append(UserParts.Count);
            if ((Disk.TableType == "gpt") && !String.IsNullOrEmpty(Disk.DiskGuid))
                Sb.Append(", disk-guid=").Append(Disk.DiskGuid);
            Sb.Append(')');

            foreach (var P in UserParts)
            {
                Sb.Append("\n  ").Append(String.IsNullOrEmpty(P.Name) ? ("partition" + (P.Index + 1)) : P.Name)
                    .Append(": offset=0x").Append(P.Offset.ToString("x"))
                    .Append(" size=0x").Append(P.Size.ToString("x"));
                if (Disk.TableType == "mbr")
                {
                    Sb.Append(" type=0x").Append(P.MbrType.ToString("X2"));
                    if (P.Bootable)
                        Sb.Append(" bootable");
                    if (P.IsLogical)
                        Sb.Append(" logical");
                }
                else if (Disk.TableType == "gpt")
                {
                    if (!String.IsNullOrEmpty(P.TypeGuid))
                        Sb.Append(" type=").Append(P.TypeGuid);
                    if (P.Attributes != 0)
                        Sb.Append(" attributes=0x").Append(P.Attributes.ToString("X"));
                }
            }

            // Free ranges inside the usable area (exact GPT bounds, approximate
            // table-metadata reserve for the other tables).
            long Start = Disk.SectorBytes;
            long End = DiskLength;
            if (Disk.TableType == "gpt")
            {
                if (Disk.FirstUsableLba > 0)
                    Start = Disk.FirstUsableLba * Disk.SectorBytes;
                if (Disk.LastUsableLba >= Disk.FirstUsableLba)
                    End = Math.Min(End, (Disk.LastUsableLba + 1) * Disk.SectorBytes);
            }
            else if (Disk.TableType == "mac")
            {
                foreach (var P in Disk.Partitions)
                    if (P.IsMetadata)
                        Start = Math.Max(Start, P.Offset + P.Size);
            }
            else if (Disk.TableType == "aix")
                Start = 114 * 512;
            else if (Disk.TableType == "amiga")
                Start = 16 * 512;

            Start = Math.Min(Start, End);
            var Occupied = new List<DiskPartition>(UserParts);
            Occupied.Sort((A, B) => A.Offset.CompareTo(B.Offset));
            var Free = new List<DiskRange>();
            long Pos = Start;
            foreach (var P in Occupied)
            {
                long PStart = Math.Max(P.Offset, Start);
                long PEnd = Math.Min(P.Offset + P.Size, End);
                if (PEnd <= PStart)
                    continue;
                if (PStart > Pos)
                    Free.Add(new DiskRange { Offset = Pos, Size = PStart - Pos });
                if (PEnd > Pos)
                    Pos = PEnd;
            }
            if (Pos < End)
                Free.Add(new DiskRange { Offset = Pos, Size = End - Pos });

            Sb.Append("\n  free-ranges=").Append(Free.Count);
            foreach (var R in Free)
                Sb.Append("\n  free: offset=0x").Append(R.Offset.ToString("x"))
                    .Append(" size=0x").Append(R.Size.ToString("x"));
            return Sb.ToString();
        }

        public override string ReadDescription(ImageData Image) =>
            ParseDisk(Image, out var Disk)
                ? DescribeLayout(Disk, Image.Length)
                : null;

        public override bool ValidateLayout(ImageBuildNode Root, PluginRegistry Plugins, out string Error) =>
            DiskImageBuilder.ValidateLayout(Root, Plugins, out Error);

        public override bool SupportLayout => true;

        public override ImageBuildNode CreatePlan(PlanDocument Document, out string Error)
        {
            Error = null;

            bool HasTemplate = Document.Options.TryGetValue("template", out var TemplateValue) &&
                !string.IsNullOrWhiteSpace(TemplateValue);
            var TableText = Document.Options.TryGetValue("table", out var TableValue) &&
                !string.IsNullOrWhiteSpace(TableValue) ? TableValue.Trim() : null;
            string Table = null;
            if (TableText != null)
            {
                Table = DiskImageBuilder.NormalizeTable(TableText);
                if (Table == null)
                {
                    Error = "Disk layout 'table' must be 'mbr', 'gpt', 'mac', 'bsd', 'sun', 'dvh', 'amiga', 'atari', 'pc98' or 'aix'";
                    return null;
                }
            }
            else if (!HasTemplate)
            {
                Table = "gpt";
            }

            if (Table == "mbr")
            {
                int PrimaryCount = 0;
                int LogicalCount = 0;
                foreach (var Child in Document.Children)
                {
                    string LogicalText = null;
                    if (!Child.Options.TryGetValue("mbr-logical", out LogicalText))
                        Child.Options.TryGetValue("logical", out LogicalText);
                    var Value = (LogicalText ?? "").Trim().ToLowerInvariant();
                    bool IsLogical = (Value == "1") || (Value == "true") || (Value == "yes") || (Value == "on");
                    if (IsLogical)
                        LogicalCount++;
                    else
                        PrimaryCount++;
                }

                if (PrimaryCount > 4)
                {
                    Error = "MBR supports at most 4 primary partitions; use 'table: gpt'";
                    return null;
                }
                if ((LogicalCount > 0) && (PrimaryCount > 3))
                {
                    Error = "MBR supports at most 3 primary partitions plus an extended partition; use 'table: gpt'";
                    return null;
                }
                if (LogicalCount > 128)
                {
                    Error = "MBR supports at most 128 logical partitions";
                    return null;
                }
            }

            var Root = new ImageBuildNode
            {
                Name = "disk",
                Path = "",
                Kind = ImageKind.Unknown,
                Format = Format
            };

            foreach (var Option in Document.Options)
                if (!string.IsNullOrWhiteSpace(Option.Value))
                    Root.Options[Option.Key] = Option.Value.Trim();
            if (Table != null)
                Root.Options["table"] = Table;

            foreach (var Child in Document.Children)
                Root.Children.Add(PlanNodes.FromElement(Child, ""));

            return Root;
        }

        public override byte[] Build(BaseImageBlob Blob, out string Error) =>
            DiskImageWriter.Build(Blob, out Error);

        public override byte[] Build(BaseImageBlob Blob, PluginRegistry Plugins, out string Error)
        {
            var Root = Blob?.BuildPlan?.Root;
            if ((Root != null) && (Root.Raw == null))
                return DiskImageBuilder.Build(Root, Plugins, out Error);

            return Build(Blob, out Error);
        }

        public override bool SupportsStreaming => true;

        public override bool BuildTo(System.IO.Stream Output, BaseImageBlob Blob,
            PluginRegistry Plugins, out string Error)
        {
            var Root = Blob?.BuildPlan?.Root;
            if ((Root != null) && (Root.Raw == null))
                return DiskImageBuilder.BuildTo(Output, Root, Plugins, out Error);

            var Data = Build(Blob, Plugins, out Error);
            if (Data == null)
                return false;

            Output.Write(Data, 0, Data.Length);
            return true;
        }
    }
}