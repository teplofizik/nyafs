using System;

namespace NyaFs.Filesystem.Ntfs
{
    /// <summary>
    /// LZNT1 decompressor used by NTFS compressed non-resident attributes.
    /// Follows MS-XCA / Linux fs/ntfs3/lznt.c and ntfs-3g libntfs-3g/compress.c:
    /// a compression unit is a sequence of 4096-byte sub-blocks, each with a
    /// 2-byte header. All bounds are checked so malformed streams cannot read
    /// or write outside the buffers.
    /// </summary>
    internal static class NtfsLznt1
    {
        internal const int ChunkSize = 4096;

        // Maximum backward displacement at each token index.
        private static readonly int[] MaxOffset =
            { 0x10, 0x20, 0x40, 0x80, 0x100, 0x200, 0x400, 0x800, 0x1000 };

        /// <summary>
        /// Decompresses one LZNT1 chunk (the payload after the 2-byte chunk header)
        /// into <paramref name="Destination"/> (at most <see cref="ChunkSize"/> bytes).
        /// Returns the number of decompressed bytes, or -1 for a malformed stream.
        /// </summary>
        internal static int DecompressChunk(byte[] Source, int Offset, int Count, byte[] Destination)
        {
            if ((Source == null) || (Destination == null) || (Destination.Length < ChunkSize))
                return -1;
            if ((Offset < 0) || (Count < 0) || (Offset > Source.Length - Count))
                return -1;

            int In = Offset;
            int End = Offset + Count;
            int Out = 0;

            while ((Out < ChunkSize) && (In < End))
            {
                byte Tag = Source[In++];
                for (int Bit = 0; (Bit < 8) && (Out < ChunkSize); Bit++)
                {
                    if ((Tag & (1 << Bit)) == 0)
                    {
                        if (In >= End)
                            return Out;
                        Destination[Out++] = Source[In++];
                    }
                    else
                    {
                        if (In + 2 > End)
                            return -1;

                        ushort Pair = (ushort)(Source[In] | (Source[In + 1] << 8));
                        In += 2;

                        int Index = 0;
                        while ((Index < MaxOffset.Length - 1) && (MaxOffset[Index] < Out))
                            Index++;

                        int Split = 12 - Index;
                        int Back = 1 + (Pair >> Split);
                        int Length = 3 + (Pair & ((1 << Split) - 1));

                        if ((Back > Out) || (Out + Length > ChunkSize))
                            return -1;

                        for (int K = 0; K < Length; K++)
                        {
                            Destination[Out] = Destination[Out - Back];
                            Out++;
                        }
                    }
                }
            }

            return Out;
        }

        /// <summary>
        /// Decompresses a compressed compression unit into <paramref name="Destination"/>.
        /// <paramref name="UnitLimit"/> is the number of bytes the unit covers (clipped to
        /// the file size) and <paramref name="WriteLimit"/> is the number of bytes that may
        /// be written (clipped to the initialized size). Missing/malformed data stays zero.
        /// </summary>
        internal static void DecompressUnit(byte[] Input, int InputLength, byte[] Destination,
            int DestinationOffset, int UnitLimit, int WriteLimit)
        {
            if ((Input == null) || (Destination == null) || (InputLength < 0) ||
                (DestinationOffset < 0) || (UnitLimit <= 0) || (WriteLimit <= 0))
                return;

            if (InputLength > Input.Length)
                InputLength = Input.Length;
            if (DestinationOffset > Destination.Length)
                return;
            if (UnitLimit > Destination.Length - DestinationOffset)
                UnitLimit = Destination.Length - DestinationOffset;
            if (WriteLimit > UnitLimit)
                WriteLimit = UnitLimit;

            var Chunk = new byte[ChunkSize];
            int In = 0;
            int Out = 0;

            while ((Out < UnitLimit) && (In + 2 <= InputLength))
            {
                ushort Header = (ushort)(Input[In] | (Input[In + 1] << 8));
                if (Header == 0)
                    break;

                int Signature = (Header >> 12) & 7;
                if (Signature != 3)
                    break;

                int ChunkLength = (Header & 0x0FFF) + 3;
                if (ChunkLength < 3 || In + ChunkLength > InputLength)
                    break;

                if ((Header & 0x8000) != 0)
                {
                    int Produced = DecompressChunk(Input, In + 2, ChunkLength - 2, Chunk);
                    if (Produced < 0)
                        break;
                    if (Produced < ChunkSize)
                        Array.Clear(Chunk, Produced, ChunkSize - Produced);
                }
                else
                {
                    // An uncompressed sub-block is always full size: 2-byte header + 4096 bytes.
                    if (ChunkLength != ChunkSize + 2)
                        break;
                    Array.Copy(Input, In + 2, Chunk, 0, ChunkSize);
                }

                int Available = Math.Min(ChunkSize, UnitLimit - Out);
                int ToWrite = Math.Min(Available, Math.Max(0, WriteLimit - Out));
                if (ToWrite > 0)
                    Array.Copy(Chunk, 0, Destination, DestinationOffset + Out, ToWrite);

                In += ChunkLength;
                if (Out > Int32.MaxValue - ChunkSize)
                    break;
                Out += ChunkSize;
            }
        }
    }
}
