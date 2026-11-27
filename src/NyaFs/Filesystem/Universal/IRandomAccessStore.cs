using System;
using System.IO;

namespace NyaFs.Filesystem.Universal
{
    /// <summary>
    /// Random-access storage used by builders that cannot keep the whole image in a
    /// byte[] (ext2/3/4 and other metadata-heavy filesystems).
    /// </summary>
    public interface IRandomAccessStore : IDisposable
    {
        long Length { get; }
        void Read(long Offset, byte[] Buffer, int BufferOffset, int Count);
        void Write(long Offset, byte[] Buffer, int BufferOffset, int Count);
    }

    public sealed class MemoryStore : IRandomAccessStore
    {
        private byte[] Data;

        public MemoryStore(long Length) { Data = new byte[Length]; }
        public MemoryStore(byte[] Data) { this.Data = Data; }

        public long Length => Data.LongLength;

        public void Read(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if ((Offset < 0) || (Offset + Count > Data.LongLength))
                throw new ArgumentOutOfRangeException(nameof(Offset));
            Array.Copy(Data, Offset, Buffer, BufferOffset, Count);
        }

        public void Write(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if ((Offset < 0) || (Offset + Count > Data.LongLength))
                throw new ArgumentOutOfRangeException(nameof(Offset));
            Array.Copy(Buffer, BufferOffset, Data, Offset, Count);
        }

        public byte[] ToArray() => (byte[])Data.Clone();
        public void Dispose() { }
    }

    public sealed class StreamStore : IRandomAccessStore
    {
        private readonly Stream Stream;
        private readonly long LengthValue;
        private readonly long BaseOffset;

        public StreamStore(Stream Stream, long Length, long BaseOffset = 0)
        {
            this.Stream = Stream ?? throw new ArgumentNullException(nameof(Stream));
            if (!Stream.CanSeek || !Stream.CanWrite)
                throw new ArgumentException("StreamStore requires a seekable writable stream", nameof(Stream));
            this.LengthValue = Length;
            this.BaseOffset = BaseOffset;
            Stream.SetLength(BaseOffset + Length);
        }

        public long Length => LengthValue;

        public void Read(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            Stream.Seek(BaseOffset + Offset, SeekOrigin.Begin);
            var Read = 0;
            while (Read < Count)
            {
                var N = Stream.Read(Buffer, BufferOffset + Read, Count - Read);
                if (N <= 0) throw new EndOfStreamException();
                Read += N;
            }
        }

        public void Write(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            Stream.Seek(BaseOffset + Offset, SeekOrigin.Begin);
            Stream.Write(Buffer, BufferOffset, Count);
        }

        public void Dispose() { Stream.Flush(); }
    }
    /// <summary>
    /// Read-only, 64-bit random access over a region of an existing file (memory-mapped).
    /// Used to load images larger than a byte[] can hold without materializing them.
    /// </summary>
    public sealed class ReadOnlyFileStore : IRandomAccessStore
    {
        private readonly FileStream Stream;
        private readonly System.IO.MemoryMappedFiles.MemoryMappedFile Map;
        private readonly System.IO.MemoryMappedFiles.MemoryMappedViewAccessor View;
        private readonly long BaseOffset;
        private readonly long LengthValue;

        public ReadOnlyFileStore(string Filename) : this(Filename, 0, -1) { }

        public ReadOnlyFileStore(string Filename, long Offset, long Length)
        {
            if (!File.Exists(Filename))
                throw new FileNotFoundException("Image file not found", Filename);
            if (Offset < 0)
                throw new ArgumentOutOfRangeException(nameof(Offset));

            Stream = new FileStream(Filename, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (Offset > Stream.Length)
                throw new ArgumentOutOfRangeException(nameof(Offset));

            BaseOffset = Offset;
            var Available = Stream.Length - Offset;
            LengthValue = (Length < 0) ? Available : Math.Min(Length, Available);

            Map = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(
                Stream, null, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read,
                System.IO.HandleInheritability.None, true);
            View = Map.CreateViewAccessor(0, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read);
        }

        public long Length => LengthValue;

        public void Read(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if ((Offset < 0) || (Offset + Count > LengthValue))
                throw new ArgumentOutOfRangeException(nameof(Offset));

            View.ReadArray(BaseOffset + Offset, Buffer, BufferOffset, Count);
        }

        public void Write(long Offset, byte[] Buffer, int BufferOffset, int Count) =>
            throw new NotSupportedException("Read-only store");

        public void Dispose()
        {
            View.Dispose();
            Map.Dispose();
            Stream.Dispose();
        }
    }

    /// <summary>
    /// Offset/length window over another store (read/write operations are forwarded).
    /// </summary>
    public sealed class WindowStore : IRandomAccessStore
    {
        private readonly IRandomAccessStore Base;
        private readonly long BaseOffset;
        private readonly long LengthValue;

        public WindowStore(IRandomAccessStore Base, long Offset, long Length = -1)
        {
            this.Base = Base ?? throw new ArgumentNullException(nameof(Base));
            if (Offset < 0)
                throw new ArgumentOutOfRangeException(nameof(Offset));

            BaseOffset = Offset;
            var Available = Base.Length - Offset;
            LengthValue = (Length < 0) ? Available : Math.Min(Length, Available);
        }

        public long Length => LengthValue;

        public void Read(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if ((Offset < 0) || (Offset + Count > LengthValue))
                throw new ArgumentOutOfRangeException(nameof(Offset));

            Base.Read(BaseOffset + Offset, Buffer, BufferOffset, Count);
        }

        public void Write(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            if ((Offset < 0) || (Offset + Count > LengthValue))
                throw new ArgumentOutOfRangeException(nameof(Offset));

            Base.Write(BaseOffset + Offset, Buffer, BufferOffset, Count);
        }

        public void Dispose() { }
    }

    public sealed class FileStore : IRandomAccessStore
    {
        private readonly FileStream Stream;

        public FileStore(string Filename, long Length)
        {
            Stream = new FileStream(Filename, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
            Stream.SetLength(Length);
        }

        public long Length => Stream.Length;

        public void Read(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            Stream.Seek(Offset, SeekOrigin.Begin);
            var Read = 0;
            while (Read < Count)
            {
                var N = Stream.Read(Buffer, BufferOffset + Read, Count - Read);
                if (N <= 0)
                    throw new EndOfStreamException();
                Read += N;
            }
        }

        public void Write(long Offset, byte[] Buffer, int BufferOffset, int Count)
        {
            Stream.Seek(Offset, SeekOrigin.Begin);
            Stream.Write(Buffer, BufferOffset, Count);
        }

        public void CopyTo(Stream Output)
        {
            Stream.Seek(0, SeekOrigin.Begin);
            Stream.CopyTo(Output);
        }

        public void Dispose() => Stream.Dispose();
    }
}


