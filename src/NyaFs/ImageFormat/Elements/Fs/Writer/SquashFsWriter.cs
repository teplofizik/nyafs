using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.ImageFormat.Elements.Fs.Writer
{
    public class SquashFsWriter : BaseFsWriter
    {
        public SquashFsWriter(Filesystem.SquashFs.Types.SqCompressionType Compression) : base(new Filesystem.SquashFs.SquashFsBuilder(Compression)) { }

        public SquashFsWriter(Filesystem.SquashFs.Types.SqCompressionType Compression, uint BlockSize) : base(new Filesystem.SquashFs.SquashFsBuilder(Compression, BlockSize)) { }

        public SquashFsWriter(Filesystem.SquashFs.Types.SqCompressionType Compression, uint BlockSize, bool BigEndian) : base(new Filesystem.SquashFs.SquashFsBuilder(Compression, BlockSize, BigEndian)) { }

        public SquashFsWriter(Filesystem.SquashFs.Types.SqCompressionType Compression, uint BlockSize, bool BigEndian, string Filename) : base(new Filesystem.SquashFs.SquashFsBuilder(Compression, BlockSize, BigEndian), Filename) { }

        public SquashFsWriter(Filesystem.SquashFs.Types.SqCompressionType Compression, string Filename) : base(new Filesystem.SquashFs.SquashFsBuilder(Compression), Filename) { }

        public SquashFsWriter(Filesystem.SquashFs.Types.SqCompressionType Compression, uint BlockSize, string Filename) : base(new Filesystem.SquashFs.SquashFsBuilder(Compression, BlockSize), Filename) { }
    }
}
