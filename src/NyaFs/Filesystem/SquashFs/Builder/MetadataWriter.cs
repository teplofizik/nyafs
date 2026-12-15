using System;
using System.Collections.Generic;
using System.Text;
using NyaIO.Data;

namespace NyaFs.Filesystem.SquashFs.Builder
{
    class MetadataWriter
    {
        IByteSink Dst;
        uint BlockSize;
        ulong Offset;
        bool AddHeader;
        public bool FullBlocks = false;

        FragmentBlock TempMetablock;
        Compression.BaseCompressor Compressor;
        bool BigEndian;

        public MetadataWriter(IByteSink Dst, ulong Offset, uint BlockSize, Compression.BaseCompressor Compressor, bool AddHeader = true, bool BigEndian = false)
        {
            this.AddHeader = AddHeader;
            this.Dst = Dst;
            this.Offset = Offset;
            this.BlockSize = BlockSize;
            this.Compressor = Compressor;
            this.BigEndian = BigEndian;

            TempMetablock = new FragmentBlock(0, BlockSize);
        }

        public long CurrentBlockFreeSize => TempMetablock.FreeSize;

        private byte[] CompressBlock(byte[] Data)
        {
            var Compressed = Compressor?.Compress(Data) ?? Data;

            if (AddHeader)
            {
                if (Compressed.Length >= Data.Length)
                {
                    if (Data.Length > UInt16.MaxValue)
                        Log.Error(0, "Block size is greater than allowed!");

                    var Res = new byte[Data.Length + 2];
                    if (BigEndian)
                        Res.WriteUInt16BE(0, Convert.ToUInt32(Data.Length) | 0x8000);
                    else
                        Res.WriteUInt16(0, Convert.ToUInt32(Data.Length) | 0x8000);
                    Res.WriteArray(2, Data, Data.Length);

                    return Res;
                }
                else
                {
                    if (Compressed.Length > UInt16.MaxValue)
                        Log.Error(0, "Block size is greater than allowed!");

                    var Res = new byte[Compressed.Length + 2];
                    if (BigEndian)
                        Res.WriteUInt16BE(0, Convert.ToUInt32(Compressed.Length));
                    else
                        Res.WriteUInt16(0, Convert.ToUInt32(Compressed.Length));
                    Res.WriteArray(2, Compressed, Compressed.Length);

                    return Res;
                }
            }
            else
            {
                return Compressed;
            }
        }

        private void CheckFilled()
        {
            if (TempMetablock.IsFilled)
            {
                var Data = FullBlocks ? TempMetablock.FullData : TempMetablock.Data;
                var Compressed = CompressBlock(Data);
                //System.Diagnostics.Debug.WriteLine($"Metadata: {Dst.Count:x06} l {Compressed.Length:x04} ({Compressed.Length}): " +
                //    $"{Compressed[0]:x02} {Compressed[1]:x02} {Compressed[2]:x02} {Compressed[3]:x02}  unc:{Data.Length}"); // DEBUG
                Dst.AddRange(Compressed);

                TempMetablock = new FragmentBlock(Dst.Count, BlockSize);
            }
        }

        public MetadataRef Write(byte[] Data)
        {
            long Offset = 0;
            var Ref = TempMetablock.Write(Data, ref Offset);

            while (Offset < Data.Length)
            {
                CheckFilled();

                TempMetablock.Write(Data, ref Offset);
            }
            CheckFilled();

            Ref.MetadataOffset += this.Offset;
            return Ref;
        }

        public void Flush()
        {
            if (TempMetablock.DataSize > 0)
            {
                var Data = FullBlocks ? TempMetablock.FullData : TempMetablock.Data;

                var Compressed = CompressBlock(Data);
                //System.Diagnostics.Debug.WriteLine($"Metadata Flush: {Dst.Count:x06} l {Compressed.Length:x04} ({Compressed.Length}): " +
                //    $"{Compressed[0]:x02} {Compressed[1]:x02} {Compressed[2]:x02} {Compressed[3]:x02}  unc:{Data.Length}"); // DEBUG
                Dst.AddRange(Compressed);

                TempMetablock = new FragmentBlock(Dst.Count, BlockSize);
            }
        }
    }
}
