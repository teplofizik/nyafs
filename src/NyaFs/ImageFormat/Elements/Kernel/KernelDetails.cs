using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace NyaFs.ImageFormat.Elements.Kernel
{
    /// <summary>
    /// Useful facts recovered from a raw (already decompressed) Linux kernel image:
    /// the boot banner, vermagic and the embedded kernel configuration.
    /// </summary>
    public class KernelDetails
    {
        private static readonly byte[] BannerMarker = Encoding.ASCII.GetBytes("Linux version ");
        private static readonly byte[] ConfigStart = Encoding.ASCII.GetBytes("IKCFG_ST");
        private static readonly byte[] ConfigEnd = Encoding.ASCII.GetBytes("IKCFG_ED");
        private static readonly byte[][] VermagicMarkers = new byte[][]
        {
            Encoding.ASCII.GetBytes("mod_unload"),
            Encoding.ASCII.GetBytes("modversions")
        };

        private static readonly byte[][] CpioMagics = new byte[][]
        {
            Encoding.ASCII.GetBytes("070701"),
            Encoding.ASCII.GetBytes("070702")
        };

        private const int MaxInitramfsAttempts = 64;
        private const int MaxInitramfsSize = 512 * 1024 * 1024;

        /// <summary>Full "Linux version ..." line (without the trailing newline).</summary>
        public string Banner { get; private set; }

        /// <summary>Kernel release, e.g. "5.4.61" or "4.9-ndm-5".</summary>
        public string Version { get; private set; }

        /// <summary>Everything after the version in the banner: build user/host, compiler, date.</summary>
        public string Build { get; private set; }

        /// <summary>Kernel/module ABI string, e.g. "5.4.61 SMP preempt mod_unload ARMv7 p2v8".</summary>
        public string VerMagic { get; private set; }

        /// <summary>Built-in command line (CONFIG_CMDLINE) when it is available.</summary>
        public string CommandLine { get; private set; }

        /// <summary>Decoded .config text (empty when CONFIG_IKCONFIG is disabled).</summary>
        public string Config { get; private set; }

        /// <summary>Raw gzip stream of the embedded .config (empty when unavailable).</summary>
        public byte[] ConfigGz { get; private set; }

        /// <summary>Parsed CONFIG_* values (empty when no config is embedded).</summary>
        public Dictionary<string, string> ConfigValues { get; private set; } = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>Short list of notable features derived from vermagic and the config.</summary>
        public List<string> Features { get; } = new List<string>();

        /// <summary>Compression of the embedded initramfs ("none", "gzip", ...), null if absent.</summary>
        public string InitramfsCompression { get; private set; }

        /// <summary>Offset of the embedded initramfs in the raw kernel payload.</summary>
        public long InitramfsOffset { get; private set; } = -1;

        /// <summary>Size of the decompressed cpio archive.</summary>
        public long InitramfsSize { get; private set; }

        /// <summary>Number of non-trailer entries in the embedded initramfs.</summary>
        public int InitramfsFiles { get; private set; }

        /// <summary>Decompressed cpio archive embedded into the kernel, or null.</summary>
        public byte[] Initramfs { get; private set; }

        public bool HasInitramfs => Initramfs != null;

        public bool HasVersion => !String.IsNullOrEmpty(Version);
        public bool HasBanner => !String.IsNullOrEmpty(Banner);
        public bool HasConfig => !String.IsNullOrEmpty(Config);
        public int ConfigLineCount => HasConfig ? Config.Split('\n').Length : 0;

        /// <summary>Options worth showing as "kernel features" when a config is embedded.</summary>
        public static readonly string[] NotableOptions = new string[]
        {
            "CONFIG_PREEMPT", "CONFIG_PREEMPT_RT", "CONFIG_PREEMPT_VOLUNTARY", "CONFIG_PREEMPT_NONE",
            "CONFIG_SMP", "CONFIG_MODULES", "CONFIG_MODULE_UNLOAD", "CONFIG_MODVERSIONS",
            "CONFIG_HZ", "CONFIG_RANDOMIZE_BASE", "CONFIG_ARM64_4K_PAGES", "CONFIG_ARM64_16K_PAGES", "CONFIG_ARM64_64K_PAGES",
            "CONFIG_STACKPROTECTOR", "CONFIG_STACKPROTECTOR_STRONG", "CONFIG_FORTIFY_SOURCE",
            "CONFIG_SECCOMP", "CONFIG_SECCOMP_FILTER", "CONFIG_USER_NS", "CONFIG_NAMESPACES", "CONFIG_CGROUPS",
            "CONFIG_KVM", "CONFIG_IKCONFIG", "CONFIG_IKCONFIG_PROC", "CONFIG_INITRAMFS_SOURCE",
            "CONFIG_STRICT_KERNEL_RWX", "CONFIG_STRICT_MODULE_RWX", "CONFIG_DEBUG_INFO", "CONFIG_KALLSYMS"
        };

        public static KernelDetails Scan(byte[] Image, string NameHint = null)
        {
            if ((Image == null) || (Image.Length == 0))
                return null;

            var Result = new KernelDetails();
            Result.ExtractBanner(Image);
            Result.ExtractVermagic(Image);
            Result.ExtractConfig(Image);
            Result.ExtractInitramfs(Image);
            Result.ExtractNameHint(NameHint);
            Result.BuildFeatures();
            return Result;
        }

        private void ExtractNameHint(string Name)
        {
            if (!String.IsNullOrEmpty(Version) || String.IsNullOrEmpty(Name))
                return;

            // Some vendor uImage names carry the release: "MIPS OpenWrt Linux-5.15.118".
            var Start = FindReleaseToken(Name);
            if (Start < 0)
                return;

            var End = Start;
            while ((End < Name.Length) && (Char.IsDigit(Name[End]) || (Name[End] == '.')))
                End++;

            if (End > Start)
                Version = Name.Substring(Start, End - Start);
        }

        private void ExtractBanner(byte[] Image)
        {
            var Offset = -1;
            while ((Offset = Find(Image, BannerMarker, Offset + 1)) >= 0)
            {
                var Text = ReadLine(Image, Offset, 1024);
                var Rest = Text.Substring(BannerMarker.Length).Trim();
                var Split = Rest.IndexOf(' ');
                var Candidate = (Split > 0) ? Rest.Substring(0, Split) : Rest;

                if ((Candidate.Length == 0) || !Char.IsDigit(Candidate[0]) || (Candidate.IndexOf('.') < 0))
                    continue;

                Banner = Text;
                Version = Candidate;
                Build = (Split > 0) ? Rest.Substring(Split + 1).Trim() : "";
                return;
            }
        }

        private void ExtractVermagic(byte[] Image)
        {
            string Best = null;
            var BestScore = Int32.MinValue;

            foreach (var Marker in VermagicMarkers)
            {
                var Offset = -1;
                while ((Offset = Find(Image, Marker, Offset + 1)) >= 0)
                {
                    // VERMAGIC_STRING is not always NUL-preceded (it may sit right after
                    // a pointer table), so walk back over the printable run instead.
                    var Start = Offset;
                    var BackLimit = Math.Max(0, Offset - 120);
                    while ((Start > BackLimit) && IsPrintableByte(Image[Start - 1]))
                        Start--;

                    var End = Offset;
                    var EndLimit = Math.Min(Image.Length, Offset + 160);
                    while ((End < EndLimit) && (Image[End] != 0))
                        End++;

                    var Length = End - Start;
                    if ((Length < 4) || (Length > 160))
                        continue;

                    var Text = Encoding.ASCII.GetString(Image, Start, Length).Trim();
                    if (!IsPrintable(Text))
                        continue;

                    if (Text.StartsWith("vermagic=", StringComparison.Ordinal))
                        Text = Text.Substring("vermagic=".Length).Trim();

                    // Drop anything that slipped in before the release token (e.g. pointers
                    // rendered as printable bytes).
                    var VersionStart = FindReleaseToken(Text);
                    if (VersionStart > 0)
                        Text = Text.Substring(VersionStart).Trim();

                    if (!LooksLikeVermagic(Text))
                        continue;

                    var Score = 0;
                    if (!String.IsNullOrEmpty(Version) && Text.StartsWith(Version, StringComparison.Ordinal))
                        Score += 5;
                    if (Text.IndexOf(" SMP", StringComparison.Ordinal) >= 0)
                        Score += 2;
                    if (Marker.Length == VermagicMarkers[0].Length)
                        Score += 1;

                    if (Score > BestScore)
                    {
                        BestScore = Score;
                        Best = Text;
                    }
                }
            }

            VerMagic = Best;
        }

        private void ExtractConfig(byte[] Image)
        {
            var Start = Find(Image, ConfigStart, 0);
            if (Start < 0)
                return;

            var End = Find(Image, ConfigEnd, Start + ConfigStart.Length);
            if (End < 0)
                return;

            var DataOffset = Start + ConfigStart.Length;
            var DataLength = End - DataOffset;
            if ((DataLength <= 0) || (DataLength > 64 * 1024 * 1024))
                return;

            var Compressed = new byte[DataLength];
            Buffer.BlockCopy(Image, DataOffset, Compressed, 0, DataLength);

            try
            {
                using (var Input = new MemoryStream(Compressed))
                using (var Gzip = new GZipStream(Input, CompressionMode.Decompress))
                using (var Output = new MemoryStream())
                {
                    var Buffer = new byte[81920];
                    var Total = 0;
                    int Read;
                    while ((Read = Gzip.Read(Buffer, 0, Buffer.Length)) > 0)
                    {
                        Total += Read;
                        if (Total > 32 * 1024 * 1024)
                            break;
                        Output.Write(Buffer, 0, Read);
                    }

                    var Text = Encoding.UTF8.GetString(Output.ToArray());
                    if (Text.Length == 0)
                        return;

                    Config = Text;
                    ConfigGz = Compressed;
                    ParseConfig(Text);
                }
            }
            catch
            {
                // Not a valid gzip payload; keep the rest of the details.
            }
        }

        private void ExtractInitramfs(byte[] Image)
        {
            byte[] Best = null;
            var BestFiles = 0;
            var BestOffset = -1L;
            var BestCompression = (string)null;

            // Uncompressed newc/crc archives. Code strings ("070701") fail validation quickly,
            // so this stays cheap even on large kernels.
            foreach (var Magic in CpioMagics)
            {
                var Offset = -1;
                var Attempts = 0;
                while ((Offset = Find(Image, Magic, Offset + 1)) >= 0)
                {
                    if (++Attempts > MaxInitramfsAttempts)
                        break;

                    long End;
                    int Files;
                    bool DefaultOnly;
                    if (!TryValidateCpio(Image, Offset, out End, out Files, out DefaultOnly) || DefaultOnly)
                        continue;

                    var Length = (int)(End - Offset);
                    if ((Length > 0) && ((Best == null) || (Length > Best.Length)))
                    {
                        Best = new byte[Length];
                        Buffer.BlockCopy(Image, Offset, Best, 0, Length);
                        BestFiles = Files;
                        BestOffset = Offset;
                        BestCompression = "none";
                    }
                }
            }

            if (Best == null)
            {
                foreach (var Compression in InitramfsCompressions())
                {
                    foreach (var Magic in CompressionMagics(Compression))
                    {
                        var Offset = -1;
                        var Attempts = 0;
                        while ((Offset = Find(Image, Magic, Offset + 1)) >= 0)
                        {
                            if (++Attempts > MaxInitramfsAttempts)
                                break;

                            if (!PlausibleCompressionHeader(Image, Offset, Compression))
                                continue;

                            byte[] Data;
                            try { Data = DecompressAt(Image, Offset, Compression); }
                            catch { continue; }

                            if (Data == null)
                                continue;

                            long End;
                            int Files;
                            bool DefaultOnly;
                            if (!TryValidateCpio(Data, 0, out End, out Files, out DefaultOnly) || DefaultOnly)
                                continue;

                            var Length = (int)End;
                            if (Length <= 0)
                                continue;

                            if ((Best == null) || (Length > Best.Length))
                            {
                                Best = new byte[Length];
                                Buffer.BlockCopy(Data, 0, Best, 0, Length);
                                BestFiles = Files;
                                BestOffset = Offset;
                                BestCompression = Helper.FitHelper.GetCompression(Compression);
                            }
                        }
                    }

                    if (Best != null)
                        break;
                }
            }

            if (Best != null)
            {
                Initramfs = Best;
                InitramfsSize = Best.Length;
                InitramfsFiles = BestFiles;
                InitramfsOffset = BestOffset;
                InitramfsCompression = BestCompression;
            }
        }

        private List<Types.CompressionType> InitramfsCompressions()
        {
            var Res = new List<Types.CompressionType>();
            var Configured = false;

            Action<string, Types.CompressionType> Add = (Key, Compression) =>
            {
                if (IsSet(Key))
                {
                    Res.Add(Compression);
                    Configured = true;
                }
            };

            Add("CONFIG_INITRAMFS_COMPRESSION_GZIP", Types.CompressionType.IH_COMP_GZIP);
            Add("CONFIG_INITRAMFS_COMPRESSION_BZIP2", Types.CompressionType.IH_COMP_BZIP2);
            Add("CONFIG_INITRAMFS_COMPRESSION_LZMA", Types.CompressionType.IH_COMP_LZMA);
            Add("CONFIG_INITRAMFS_COMPRESSION_XZ", Types.CompressionType.IH_COMP_XZ);
            Add("CONFIG_INITRAMFS_COMPRESSION_LZO", Types.CompressionType.IH_COMP_LZO);
            Add("CONFIG_INITRAMFS_COMPRESSION_LZ4", Types.CompressionType.IH_COMP_LZ4);
            Add("CONFIG_INITRAMFS_COMPRESSION_ZSTD", Types.CompressionType.IH_COMP_ZSTD);

            if (IsSet("CONFIG_INITRAMFS_COMPRESSION_NONE"))
                Configured = true;

            if (Configured)
                return Res;

            Res.Add(Types.CompressionType.IH_COMP_GZIP);
            Res.Add(Types.CompressionType.IH_COMP_XZ);
            Res.Add(Types.CompressionType.IH_COMP_LZMA);
            Res.Add(Types.CompressionType.IH_COMP_LZ4);
            Res.Add(Types.CompressionType.IH_COMP_ZSTD);
            Res.Add(Types.CompressionType.IH_COMP_BZIP2);
            Res.Add(Types.CompressionType.IH_COMP_LZO);
            return Res;
        }

        private static byte[][] CompressionMagics(Types.CompressionType Compression)
        {
            switch (Compression)
            {
                case Types.CompressionType.IH_COMP_GZIP: return new[] { new byte[] { 0x1F, 0x8B, 0x08 } };
                case Types.CompressionType.IH_COMP_BZIP2: return new[] { Encoding.ASCII.GetBytes("BZh") };
                case Types.CompressionType.IH_COMP_LZMA: return new[] { new byte[] { 0x5D, 0x00, 0x00 } };
                case Types.CompressionType.IH_COMP_XZ: return new[] { new byte[] { 0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00 } };
                case Types.CompressionType.IH_COMP_LZO: return new[] { new byte[] { 0x89, 0x4C, 0x5A, 0x4F, 0x00, 0x0D, 0x0A, 0x1A, 0x0A } };
                case Types.CompressionType.IH_COMP_LZ4: return new[]
                {
                    new byte[] { 0x04, 0x22, 0x4D, 0x18 },
                    new byte[] { 0x02, 0x21, 0x4C, 0x18 }
                };
                case Types.CompressionType.IH_COMP_ZSTD: return new[] { new byte[] { 0x28, 0xB5, 0x2F, 0xFD } };
                default: return new byte[0][];
            }
        }

        private static bool PlausibleCompressionHeader(byte[] Image, int Offset, Types.CompressionType Compression)
        {
            if (Compression != Types.CompressionType.IH_COMP_LZMA)
                return true;

            if (Offset + 13 > Image.Length)
                return false;

            long Dictionary = Image[Offset + 1]
                | ((long)Image[Offset + 2] << 8)
                | ((long)Image[Offset + 3] << 16)
                | ((long)Image[Offset + 4] << 24);

            if ((Dictionary <= 0) || (Dictionary > (256L * 1024 * 1024)))
                return false;

            long Size = 0;
            for (var I = 0; I < 8; I++)
                Size |= (long)Image[Offset + 5 + I] << (8 * I);

            return (Size == -1) || (Size <= MaxInitramfsSize);
        }

        private static byte[] DecompressAt(byte[] Image, int Offset, Types.CompressionType Compression)
        {
            if (Compression == Types.CompressionType.IH_COMP_GZIP)
            {
                using (var Input = new MemoryStream(Image, Offset, Image.Length - Offset, false))
                using (var Gzip = new GZipStream(Input, CompressionMode.Decompress))
                using (var Output = new MemoryStream())
                {
                    var Buffer = new byte[81920];
                    var Total = 0;
                    int Read;
                    while ((Read = Gzip.Read(Buffer, 0, Buffer.Length)) > 0)
                    {
                        Total += Read;
                        if (Total > MaxInitramfsSize)
                            return null;
                        Output.Write(Buffer, 0, Read);
                    }

                    return Output.ToArray();
                }
            }

            var Slice = new byte[Image.Length - Offset];
            Buffer.BlockCopy(Image, Offset, Slice, 0, Slice.Length);
            return Helper.FitHelper.GetDecompressedData(Slice, Compression);
        }

        private static bool TryValidateCpio(byte[] Data, int Offset, out long End, out int Files, out bool DefaultOnly)
        {
            End = 0;
            Files = 0;
            DefaultOnly = false;

            long Position = Offset;
            var Names = new HashSet<string>(StringComparer.Ordinal);

            while (Position + 110 <= Data.Length)
            {
                if (!HasMagic(Data, Position, "070701") && !HasMagic(Data, Position, "070702"))
                    return false;

                try
                {
                    var Info = new NyaFs.Filesystem.Cpio.Types.CpioFileInfo(Data, Position);
                    if (!Info.IsCorrectMagic)
                        return false;

                    var NameSize = Info.NameSize;
                    if ((NameSize == 0) || (NameSize > 65536))
                        return false;

                    var Path = Info.Path;
                    var Next = Position + Info.FullFileBlockSize;

                    if (Info.IsTrailer)
                    {
                        End = Next;
                        DefaultOnly = IsDefaultInitramfs(Names);
                        return Files > 0;
                    }

                    if (String.IsNullOrEmpty(Path))
                        return false;

                    if ((Next <= Position) || (Next > Data.Length))
                        return false;

                    Names.Add(NormalizeCpioPath(Path));
                    Files++;
                    Position = Next;
                }
                catch
                {
                    return false;
                }
            }

            return false;
        }

        private static bool IsDefaultInitramfs(HashSet<string> Names)
        {
            if (Names.Count == 0)
                return true;

            foreach (var Name in Names)
            {
                if ((Name != ".") && (Name != "dev") && (Name != "dev/console") && (Name != "root"))
                    return false;
            }

            return true;
        }

        private static string NormalizeCpioPath(string Path)
        {
            var Res = Path.Replace('\\', '/').Trim();
            while (Res.StartsWith("./", StringComparison.Ordinal))
                Res = Res.Substring(2);
            Res = Res.TrimStart('/');
            while (Res.EndsWith("/", StringComparison.Ordinal))
                Res = Res.Substring(0, Res.Length - 1);
            return Res;
        }

        private static bool HasMagic(byte[] Data, long Offset, string Magic)
        {
            if ((Offset < 0) || (Offset + Magic.Length > Data.Length))
                return false;

            for (var I = 0; I < Magic.Length; I++)
                if (Data[Offset + I] != Magic[I])
                    return false;

            return true;
        }

        private void ParseConfig(string Text)
        {
            foreach (var RawLine in Text.Split('\n'))
            {
                var Line = RawLine.TrimEnd('\r');
                if (!Line.StartsWith("CONFIG_", StringComparison.Ordinal))
                    continue;

                var Split = Line.IndexOf('=');
                if (Split <= 0)
                    continue;

                var Key = Line.Substring(0, Split);
                var Value = Line.Substring(Split + 1).Trim();
                ConfigValues[Key] = Value;
            }

            string CmdLine;
            if (ConfigValues.TryGetValue("CONFIG_CMDLINE", out CmdLine))
            {
                CmdLine = CmdLine.Trim();
                if ((CmdLine.Length >= 2) && (CmdLine[0] == '"') && (CmdLine[CmdLine.Length - 1] == '"'))
                    CmdLine = CmdLine.Substring(1, CmdLine.Length - 2);
                if (CmdLine.Length > 0)
                    CommandLine = CmdLine;
            }

            if (String.IsNullOrEmpty(Version))
            {
                // The .config starts with "# Linux/<arch> <release> Kernel Configuration"
                // even when the banner string is absent (e.g. packed MIPS/PPC zImages).
                var Start = Text.IndexOf("# Linux/", StringComparison.Ordinal);
                if (Start >= 0)
                {
                    var End = Text.IndexOf(" Kernel Configuration", Start, StringComparison.Ordinal);
                    if (End > Start)
                    {
                        var Middle = Text.Substring(Start + "# Linux/".Length, End - Start - "# Linux/".Length).Trim();
                        var Split = Middle.IndexOf(' ');
                        if (Split > 0)
                            Version = Middle.Substring(Split + 1).Trim();
                    }
                }
            }
        }

        private void BuildFeatures()
        {
            var Seen = new HashSet<string>(StringComparer.Ordinal);
            Action<string> Add = (Feature) =>
            {
                if (!String.IsNullOrEmpty(Feature) && Seen.Add(Feature))
                    Features.Add(Feature);
            };

            if (HasConfig)
            {
                Action<string, string> On = (Key, Name) =>
                {
                    string Value;
                    if (ConfigValues.TryGetValue(Key, out Value) && (Value == "y"))
                        Add(Name);
                };

                if (IsSet("CONFIG_PREEMPT_RT")) Add("PREEMPT_RT");
                else if (IsSet("CONFIG_PREEMPT")) Add("PREEMPT");
                else if (IsSet("CONFIG_PREEMPT_VOLUNTARY")) Add("PREEMPT_VOLUNTARY");
                else if (IsSet("CONFIG_PREEMPT_NONE")) Add("PREEMPT_NONE");

                On("CONFIG_SMP", "SMP");
                On("CONFIG_MODULES", "MODULES");
                On("CONFIG_MODULE_UNLOAD", "MODULE_UNLOAD");
                On("CONFIG_MODVERSIONS", "MODVERSIONS");
                On("CONFIG_RANDOMIZE_BASE", "KASLR");
                On("CONFIG_STACKPROTECTOR_STRONG", "STACKPROTECTOR_STRONG");
                if (!IsSet("CONFIG_STACKPROTECTOR_STRONG"))
                    On("CONFIG_STACKPROTECTOR", "STACKPROTECTOR");
                On("CONFIG_FORTIFY_SOURCE", "FORTIFY_SOURCE");
                On("CONFIG_SECCOMP", "SECCOMP");
                On("CONFIG_USER_NS", "USER_NS");
                On("CONFIG_NAMESPACES", "NAMESPACES");
                On("CONFIG_CGROUPS", "CGROUPS");
                On("CONFIG_KVM", "KVM");
                On("CONFIG_IKCONFIG_PROC", "IKCONFIG_PROC");
                On("CONFIG_STRICT_KERNEL_RWX", "STRICT_KERNEL_RWX");

                string Hz;
                if (ConfigValues.TryGetValue("CONFIG_HZ", out Hz) && (Hz.Length > 0))
                    Add("HZ=" + Hz);

                if (IsSet("CONFIG_ARM64_4K_PAGES")) Add("4K_PAGES");
                else if (IsSet("CONFIG_ARM64_16K_PAGES")) Add("16K_PAGES");
                else if (IsSet("CONFIG_ARM64_64K_PAGES")) Add("64K_PAGES");
            }

            if (!HasConfig && !String.IsNullOrEmpty(VerMagic))
            {
                foreach (var Token in VerMagic.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if ((Token == "SMP") || (Token == "preempt") || (Token == "mod_unload") || (Token == "modversions"))
                        Add(Token);
                }
            }
        }

        private bool IsSet(string Key)
        {
            string Value;
            return ConfigValues.TryGetValue(Key, out Value) && (Value == "y");
        }

        private static bool LooksLikeVermagic(string Text)
        {
            if ((Text.Length < 4) || (Text.Length > 160))
                return false;

            var First = Text[0];
            if (!Char.IsDigit(First) && !Char.IsLetter(First))
                return false;

            return Text.IndexOf(' ') > 0;
        }

        private static bool IsPrintable(string Text)
        {
            foreach (var C in Text)
                if ((C < 32) || (C > 126))
                    return false;

            return true;
        }

        private static bool IsPrintableByte(byte Value) => (Value >= 32) && (Value <= 126);

        private static int FindReleaseToken(string Text)
        {
            for (var I = 0; I + 2 < Text.Length; I++)
            {
                if (Char.IsDigit(Text[I]) && (Text[I + 1] == '.') && Char.IsDigit(Text[I + 2]))
                    return I;
            }

            return -1;
        }

        private static string ReadLine(byte[] Data, int Offset, int MaxLength)
        {
            var End = Offset;
            var Limit = Math.Min(Data.Length, Offset + MaxLength);
            while ((End < Limit) && (Data[End] != 0) && (Data[End] != '\n') && (Data[End] != '\r'))
                End++;

            return Encoding.UTF8.GetString(Data, Offset, End - Offset).TrimEnd();
        }

        private static int Find(byte[] Data, byte[] Pattern, int Start)
        {
            if ((Start < 0) || (Pattern.Length == 0) || (Data.Length < Pattern.Length))
                return -1;

            var Last = Data.Length - Pattern.Length;
            for (var I = Start; I <= Last; I++)
            {
                var J = 0;
                while ((J < Pattern.Length) && (Data[I + J] == Pattern[J]))
                    J++;

                if (J == Pattern.Length)
                    return I;
            }

            return -1;
        }
    }
}
