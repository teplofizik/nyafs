using System;
using System.Collections.Generic;
using System.Text;
using NyaIO.Data;

namespace NyaFs.Filesystem.SquashFs.Builder
{
    class IdTable : RawPacket
    {
        public IdTable(uint[] Id, bool BigEndian = false) : base(2 + Id.Length * 4)
        {
            // Uncompressed data
            if (BigEndian)
                WriteUInt16BE(0, Convert.ToUInt32(0x8000u + Id.Length * 4));
            else
                WriteUInt16(0, Convert.ToUInt32(0x8000u + Id.Length * 4));
            for (int i = 0; i < Id.Length; i++)
            {
                if (BigEndian)
                    WriteUInt32BE(2 + i * 4, Id[i]);
                else
                    WriteUInt32(2 + i * 4, Id[i]);
            }
        }
    }
}
