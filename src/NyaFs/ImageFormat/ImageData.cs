using System;
using System.IO;
using NyaIO.Data;

namespace NyaFs.ImageFormat
{
    /// <summary>
    /// Read-only, non-copying view over an image range.
    /// Detectors and loaders receive this so they can read magic/headers at offsets
    /// (including sub-images inside composite containers).
    ///
    /// For images larger than a byte[] can hold the view is backed by an
    /// <see cref="NyaFs.Filesystem.Universal.IRandomAccessStore"/> (a memory-mapped file):
    /// <see cref="Raw"/> materializes the window on demand and throws when it does not fit.
    /// </summary>
    public class ImageData : IDisposable
    {
        /// <summary>Largest range that can still be materialized as a byte[].</summary>
        public const long MaterializeLimit = Int32.MaxValue - 0x10000;

        private byte[] RawData;
        private readonly NyaFs.Filesystem.Universal.IRandomAccessStore StoreData;
        private readonly bool OwnsStore;

        /// <summary>Offset into <see cref="Raw"/> (legacy memory views); a store view always has 0.</summary>
        public readonly long Offset;

        public readonly long Length;
        public readonly string SourceName;

        /// <summary>Optional logical sector size hint for container readers (e.g. 4096 for MBR 4Kn).</summary>
        public int SectorSizeHint = 0;

        /// <summary>Backing array when the view is memory-backed (legacy) or already materialized.</summary>
        public byte[] Raw
        {
            get
            {
                if (RawData != null)
                    return RawData;
                if (Length > MaterializeLimit)
                    throw new IOException($"Image range of {Length} bytes is too large to materialize in memory");

                return RawData = ReadArray(0, Length);
            }
        }

        /// <summary>Backing array without materializing a store view (may be null).</summary>
        public byte[] RawOrNull => RawData;

        private byte[] Materialized;

        /// <summary>
        /// Payload of this view as one array (cached). Unlike <see cref="Raw"/> — which is the
        /// backing array and ignores <see cref="Offset"/> — this returns exactly
        /// <c>[Offset, Offset + Length)</c>, so byte[]-based readers can use it for sub-images.
        /// </summary>
        public byte[] Materialize()
        {
            if (Materialized != null)
                return Materialized;

            if (RawData != null)
            {
                if ((Offset == 0) && (Length == RawData.Length))
                    return Materialized = RawData;

                return Materialized = ReadArray(0, Length);
            }

            // Store view: Raw already materializes this window (Offset is always 0).
            return Materialized = Raw;
        }

        /// <summary>Backing store for ranges that are not memory-backed (may be null).</summary>
        public NyaFs.Filesystem.Universal.IRandomAccessStore Store => StoreData;

        /// <summary>True when <see cref="Raw"/> can be obtained without exceeding the byte[] limit.</summary>
        public bool CanMaterialize => (RawData != null) || (Length <= MaterializeLimit);

        public ImageData(byte[] Raw) : this(Raw, 0, Raw.Length, null)
        {
        }

        public ImageData(byte[] Raw, string SourceName) : this(Raw, 0, Raw.Length, SourceName)
        {
        }

        public ImageData(byte[] Raw, long Offset) : this(Raw, Offset, Raw.Length - Offset, null)
        {
        }

        public ImageData(byte[] Raw, long Offset, long Length, string SourceName = null)
        {
            this.RawData = Raw;
            this.Offset = Offset;
            this.Length = Length;
            this.SourceName = SourceName;
        }

        /// <summary>Store-backed view; <paramref name="Offset"/>/<paramref name="Length"/> select the window.</summary>
        public ImageData(NyaFs.Filesystem.Universal.IRandomAccessStore Store, long Offset = 0, long Length = -1, string SourceName = null)
            : this(Store, Offset, Length, SourceName, false)
        {
        }

        private ImageData(NyaFs.Filesystem.Universal.IRandomAccessStore Store, long Offset, long Length, string SourceName, bool OwnsStore)
        {
            if (Store == null)
                throw new ArgumentNullException(nameof(Store));

            var Available = (Length < 0) ? Store.Length - Offset : Math.Min(Length, Store.Length - Offset);
            if (Available < 0) Available = 0;
            if ((Offset == 0) && (Available == Store.Length))
            {
                this.StoreData = Store;
                this.OwnsStore = OwnsStore;
            }
            else
            {
                this.StoreData = new NyaFs.Filesystem.Universal.WindowStore(Store, Offset, Available);
            }

            this.Offset = 0;
            this.Length = StoreData.Length;
            this.SourceName = SourceName;
        }

        /// <summary>Open a file without loading it into memory when it is too large.</summary>
        public static ImageData OpenFile(string Filename, long InMemoryLimit = 1L << 30)
        {
            var Size = new FileInfo(Filename).Length;
            if (Size <= InMemoryLimit)
                return new ImageData(File.ReadAllBytes(Filename), Filename);

            var Store = new NyaFs.Filesystem.Universal.ReadOnlyFileStore(Filename);
            return new ImageData(Store, 0, Size, Filename, true);
        }

        public void Dispose()
        {
            if (OwnsStore)
                StoreData?.Dispose();
        }

        public byte ReadByte(long Index)
        {
            if (RawData != null)
                return RawData[Offset + Index];

            var B = new byte[1];
            StoreData.Read(Index, B, 0, 1);
            return B[0];
        }

        public uint ReadUInt16(long Index) => RawData != null ? RawData.ReadUInt16(Offset + Index) : ReadUInt16(Index, false);

        public uint ReadUInt16BE(long Index) => RawData != null ? RawData.ReadUInt16BE(Offset + Index) : ReadUInt16(Index, true);

        public uint ReadUInt32(long Index) => RawData != null ? RawData.ReadUInt32(Offset + Index) : ReadUInt32(Index, false);

        public uint ReadUInt32BE(long Index) => RawData != null ? RawData.ReadUInt32BE(Offset + Index) : ReadUInt32(Index, true);

        private uint ReadUInt16(long Index, bool BigEndian)
        {
            var B = new byte[2];
            StoreData.Read(Index, B, 0, 2);
            return BigEndian
                ? (uint)((B[0] << 8) | B[1])
                : (uint)(B[0] | (B[1] << 8));
        }

        private uint ReadUInt32(long Index, bool BigEndian)
        {
            var B = new byte[4];
            StoreData.Read(Index, B, 0, 4);
            return BigEndian
                ? (uint)((B[0] << 24) | (B[1] << 16) | (B[2] << 8) | B[3])
                : (uint)(B[0] | (B[1] << 8) | (B[2] << 16) | (B[3] << 24));
        }

        public byte[] ReadArray(long Index, long Size)
        {
            if (Size < 0)
                throw new ArgumentOutOfRangeException(nameof(Size));
            if (Size > Int32.MaxValue)
                throw new IOException($"Cannot read {Size} bytes into a single array");

            var Res = new byte[Size];
            if (RawData != null)
                Array.Copy(RawData, Offset + Index, Res, 0, Size);
            else
                StoreData.Read(Index, Res, 0, (int)Size);
            return Res;
        }

        /// <summary>Sub-view of this range (relative to its start).</summary>
        public ImageData Window(long Index, long Size = -1, string SourceName = null)
        {
            var Available = Length - Index;
            var Count = (Size < 0) ? Available : Math.Min(Size, Available);
            if (Count < 0)
                Count = 0;

            if (RawData != null)
                return new ImageData(RawData, Offset + Index, Count, SourceName ?? this.SourceName);

            return new ImageData(StoreData, Index, Count, SourceName ?? this.SourceName);
        }

        /// <summary>Random-access store over this view (read-only for store-backed views).</summary>
        public NyaFs.Filesystem.Universal.IRandomAccessStore ToStore()
        {
            if (RawData != null)
                return new NyaFs.Filesystem.Universal.WindowStore(
                    new NyaFs.Filesystem.Universal.MemoryStore(RawData), Offset, Length);

            return new NyaFs.Filesystem.Universal.WindowStore(StoreData, 0, Length);
        }

        public void CopyTo(Stream Output)
        {
            var Buffer = new byte[Math.Min(Length, 1L << 20)];
            long Pos = 0;
            while (Pos < Length)
            {
                var N = (int)Math.Min(Buffer.Length, Length - Pos);
                if (RawData != null)
                    Array.Copy(RawData, Offset + Pos, Buffer, 0, N);
                else
                    StoreData.Read(Pos, Buffer, 0, N);
                Output.Write(Buffer, 0, N);
                Pos += N;
            }
        }
    }
}

