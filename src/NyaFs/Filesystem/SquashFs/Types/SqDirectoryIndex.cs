using System;
using System.Collections.Generic;
using System.Text;
using NyaIO.Data;

namespace NyaFs.Filesystem.SquashFs.Types
{
    class SqDirectoryIndex : SqStruct
    {
        private static int ReadU32(byte[] Data, long Offset, bool BigEndian) =>
            Convert.ToInt32(BigEndian ? Data.ReadUInt32BE(Offset) : Data.ReadUInt32(Offset));

        public SqDirectoryIndex(byte[] Data, long Offset, bool BigEndian = false)
            : base(Data, Offset, 0x0C + 1 + ReadU32(Data, Offset + 8, BigEndian), BigEndian)
        {

        }

        /// <summary>
        /// This stores a byte offset from the first directory header to the current header, as if the uncompressed directory metadata blocks were laid out in memory consecutively.
        /// u32 index (0x00)
        /// </summary>
        internal uint Index
        {
            get { return U32(0x00); }
            set { W32(0x00, value); }
        }

        /// <summary>
        /// Start offset of a directory table metadata block
        /// u32 start (0x04)
        /// </summary>
        internal uint Start
        {
            get { return U32(0x04); }
            set { W32(0x04, value); }
        }

        /// <summary>
        /// One less than the size of the entry name
        /// u32 name_size (0x08)
        /// </summary>
        internal uint NameSize
        {
            get { return U32(0x08); }
            set { W32(0x08, value); }
        }

        /// <summary>
        /// Name of first entry
        /// char[name_size+1] name (0x0C)
        /// </summary>
        internal string Name => ReadString(0x0C, NameSize + 1);

        /// <summary>
        /// Total size of index entry
        /// </summary>
        public long TotalSize => 0x0C + NameSize + 1;
    }
}
