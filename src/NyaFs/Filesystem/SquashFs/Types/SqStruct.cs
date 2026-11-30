using System;
using NyaIO.Data;

namespace NyaFs.Filesystem.SquashFs.Types
{
    /// <summary>
    /// Base for the fixed-layout structures of a SquashFS image.  SquashFS stores
    /// every multi-byte field in the byte order of the host that created it, so the
    /// same structure can be either little- or big-endian at runtime.
    /// </summary>
    internal abstract class SqStruct : ArrayWrapper
    {
        protected readonly bool BigEndian;

        protected SqStruct(long Size, bool BigEndian = false) : base(Size)
        {
            this.BigEndian = BigEndian;
        }

        protected SqStruct(byte[] Data, long Offset, long Size, bool BigEndian = false) : base(Data, Offset, Size)
        {
            this.BigEndian = BigEndian;
        }

        protected ushort U16(long Offset) => BigEndian ? ReadUInt16BE(Offset) : ReadUInt16(Offset);

        protected uint U32(long Offset) => BigEndian ? ReadUInt32BE(Offset) : ReadUInt32(Offset);

        protected ulong U64(long Offset) => BigEndian ? ReadUInt64BE(Offset) : ReadUInt64(Offset);

        protected uint[] U32Array(long Offset, long Count)
        {
            var Result = new uint[Count];
            for (long i = 0; i < Count; i++)
                Result[i] = U32(Offset + i * 4);

            return Result;
        }

        protected void W16(long Offset, uint Value)
        {
            if (BigEndian)
                WriteUInt16BE(Offset, Value);
            else
                WriteUInt16(Offset, Value);
        }

        protected void W32(long Offset, uint Value)
        {
            if (BigEndian)
                WriteUInt32BE(Offset, Value);
            else
                WriteUInt32(Offset, Value);
        }

        protected void W64(long Offset, ulong Value)
        {
            if (BigEndian)
                WriteUInt64BE(Offset, Value);
            else
                WriteUInt64(Offset, Value);
        }

        /// <summary>
        /// Reads a SquashFS bit field.  The bit positions are defined for the
        /// little-endian layout; a big-endian image stores the field with the
        /// same bit span but most-significant-bit first (see SQUASHFS_SWAP).
        /// </summary>
        protected uint Bits(long Position, int BitCount) => ReadBits(Raw, Position, BitCount, BigEndian);

        /// <summary>
        /// Reads a field from a byte buffer using the SquashFS bit-field conventions.
        /// <paramref name="Position"/> is the field's bit position in the little-endian
        /// layout; a big-endian image stores it most-significant-bit first.
        /// </summary>
        internal static uint ReadBits(byte[] Data, long Position, int BitCount, bool BigEndian)
        {
            var ByteOffset = Position / 8;
            var BitOffset = (int)(Position % 8);

            if (!BigEndian)
                return Convert.ToUInt32((LoadLittle(Data, ByteOffset) >> BitOffset) & Mask(BitCount));

            return Convert.ToUInt32((LoadBig(Data, ByteOffset) >> (64 - BitCount - BitOffset)) & Mask(BitCount));
        }

        /// <summary>Reads up to 8 bytes as a little-endian word; missing bytes are zero.</summary>
        private static ulong LoadLittle(byte[] Data, long Offset)
        {
            ulong Value = 0;
            for (int i = 7; i >= 0; i--)
                Value = (Value << 8) | ByteAt(Data, Offset + i);
            return Value;
        }

        /// <summary>Reads up to 8 bytes as a big-endian word; missing bytes are zero.</summary>
        private static ulong LoadBig(byte[] Data, long Offset)
        {
            ulong Value = 0;
            for (int i = 0; i < 8; i++)
                Value = (Value << 8) | ByteAt(Data, Offset + i);
            return Value;
        }

        private static byte ByteAt(byte[] Data, long Offset) =>
            ((Offset >= 0) && (Offset < Data.Length)) ? Data[Offset] : (byte)0;

        private static ulong Mask(int Bits) => (Bits >= 64) ? ulong.MaxValue : ((1UL << Bits) - 1);

        /// <summary>
        /// Writes a field using the SquashFS bit-field conventions (the inverse of
        /// <see cref="ReadBits"/>).
        /// </summary>
        internal static void WriteBits(byte[] Data, long Position, int BitCount, uint Value, bool BigEndian)
        {
            var Start = Position / 8;
            var BitOffset = (int)(Position % 8);

            for (int i = 0; i < BitCount; i++)
            {
                long Bit;
                if (!BigEndian)
                    Bit = Position + i;
                else
                {
                    var p = (64 - BitCount - BitOffset) + i;
                    var ByteIndex = Start + (7 - p / 8);
                    var BitInByte = p % 8;
                    Bit = ByteIndex * 8 + BitInByte;
                }

                var Byte = (int)(Bit / 8);
                var Mask = 1 << (int)(Bit % 8);

                if (((Value >> i) & 1) != 0)
                    Data[Byte] |= (byte)Mask;
                else
                    Data[Byte] &= (byte)~Mask;
            }
        }
    }
}
