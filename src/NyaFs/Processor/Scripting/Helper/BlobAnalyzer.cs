using System;
using NyaFs.ImageFormat;

namespace NyaFs.Processor.Scripting.Helper
{
    /// <summary>Cheap content statistics for an unknown blob / sub-image.</summary>
    public sealed class BlobStats
    {
        /// <summary>Shannon entropy in bits per byte (0..8).</summary>
        public double Entropy;

        /// <summary>Number of printable ASCII runs of at least 4 bytes.</summary>
        public int Strings;

        /// <summary>Fraction of printable bytes (including TAB/CR/LF).</summary>
        public double Printable;

        /// <summary>First bytes as lowercase hex (up to 16).</summary>
        public string Magic;

        /// <summary>Number of bytes actually examined (a bounded sample).</summary>
        public long Sampled;
    }

    /// <summary>
    /// Entropy / strings / magic statistics used by <c>inspect --analyze</c>.
    /// Large images are sampled (default 16 MiB) so this stays cheap.
    /// </summary>
    public static class BlobAnalyzer
    {
        public const int DefaultSampleLimit = 16 * 1024 * 1024;
        private const int MagicSize = 16;
        private const int MinStringLength = 4;

        public static BlobStats Analyze(ImageData Data, int SampleLimit = DefaultSampleLimit)
        {
            if (Data == null)
                return null;

            var Limit = Math.Max(1, SampleLimit);
            var Length = (int)Math.Min(Data.Length, Limit);
            var Bytes = Data.ReadArray(0, Length);

            var Stats = new BlobStats { Sampled = Length };
            if (Bytes.Length == 0)
                return Stats;

            var Counts = new long[256];
            long Printable = 0;
            int Run = 0;

            foreach (var B in Bytes)
            {
                Counts[B]++;

                var IsPrintable = ((B >= 32) && (B <= 126)) || (B == 9) || (B == 10) || (B == 13);
                if (IsPrintable)
                    Printable++;

                if ((B >= 32) && (B <= 126))
                {
                    Run++;
                }
                else
                {
                    if (Run >= MinStringLength)
                        Stats.Strings++;

                    Run = 0;
                }
            }

            if (Run >= MinStringLength)
                Stats.Strings++;

            Stats.Printable = (double)Printable / Bytes.Length;

            double Entropy = 0;
            foreach (var Count in Counts)
            {
                if (Count == 0)
                    continue;

                var P = (double)Count / Bytes.Length;
                Entropy -= P * Math.Log(P, 2);
            }

            Stats.Entropy = Entropy;

            var MagicLength = Math.Min(MagicSize, Bytes.Length);
            var Magic = new byte[MagicLength];
            Array.Copy(Bytes, Magic, MagicLength);
            Stats.Magic = HashHelper.ToHex(Magic);

            return Stats;
        }
    }
}
