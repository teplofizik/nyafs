using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NyaIO.Data;

namespace NyaFs.Filesystem.SquashFs.Types
{
    class SqFragmentBlockEntry : SqStruct
    {
        public string Path = "";

        public SqFragmentBlockEntry(string Path, ulong Start, uint Size, bool Compressed, bool BigEndian = false) : base(0x10, BigEndian)
        { 
            this.Path = Path;
            this.Start = Start;
            this.Size = Size;
            this.IsCompressed = Compressed;
        }

        public SqFragmentBlockEntry(byte[] Data, long Offset, bool BigEndian = false) : base(Data, Offset, 0x10, BigEndian)
        {

        }

        /// <summary>
        /// The offset within the archive where the fragment block starts
        /// u64 start (0x00) 
        /// </summary>
        public ulong Start
        {
            get { return U64(0); }
            set { W64(0, value); }
        }

        /// <summary>
        /// The offset within the archive where the fragment block starts
        /// u32 size (0x08) 
        /// </summary>
        public uint Size
        {
            get { return U32(0x08) & 0xffffff; }
            set { W32(0x08, (U32(0x08) & 0x01000000) | (value & 0xffffff)); }
        }

        public bool IsCompressed
        {
            get { return (U32(0x08) & 0x01000000) == 0; }
            set { 
                if(value)
                    W32(0x08, U32(0x08) & ~0x01000000u);
                else
                    W32(0x08, U32(0x08) | 0x01000000);
            }
        }
    }
}
