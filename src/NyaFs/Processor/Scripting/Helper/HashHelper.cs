using System;
using System.IO;
using System.Security.Cryptography;
using NyaFs.ImageFormat;

namespace NyaFs.Processor.Scripting.Helper
{
    /// <summary>Hash algorithms supported by the hash command and inspect/ls options.</summary>
    public enum HashKind
    {
        Sha256,
        Sha1,
        Md5
    }

    /// <summary>
    /// Streaming hash helpers.  Works on netstandard2.0 (no Convert.ToHexString /
    /// IncrementalHash dependency) and can hash <see cref="ImageData"/> without
    /// materializing mapped files.
    /// </summary>
    public static class HashHelper
    {
        public static bool TryParse(string Value, out HashKind Kind)
        {
            switch ((Value ?? "").ToLowerInvariant())
            {
                case "":
                case "sha256":
                case "sha-256":
                    Kind = HashKind.Sha256;
                    return true;

                case "sha1":
                case "sha-1":
                    Kind = HashKind.Sha1;
                    return true;

                case "md5":
                    Kind = HashKind.Md5;
                    return true;
            }

            Kind = HashKind.Sha256;
            return false;
        }

        public static string Name(HashKind Kind)
        {
            switch (Kind)
            {
                case HashKind.Md5: return "md5";
                case HashKind.Sha1: return "sha1";
                default: return "sha256";
            }
        }

        public static int HexLength(HashKind Kind)
        {
            switch (Kind)
            {
                case HashKind.Md5: return 32;
                case HashKind.Sha1: return 40;
                default: return 64;
            }
        }

        public static HashKind FromHexLength(int Length)
        {
            switch (Length)
            {
                case 32: return HashKind.Md5;
                case 40: return HashKind.Sha1;
                default: return HashKind.Sha256;
            }
        }

        public static string HashBytes(byte[] Data, HashKind Kind)
        {
            using (var Algorithm = Create(Kind))
                return ToHex(Algorithm.ComputeHash(Data ?? Array.Empty<byte>()));
        }

        public static string HashFile(string Path, HashKind Kind)
        {
            using (var Stream = File.OpenRead(Path))
                return HashStream(Stream, Kind);
        }

        public static string HashStream(Stream Input, HashKind Kind)
        {
            using (var Algorithm = Create(Kind))
            {
                var Buffer = new byte[1024 * 1024];
                int Read;

                while ((Read = Input.Read(Buffer, 0, Buffer.Length)) > 0)
                    Algorithm.TransformBlock(Buffer, 0, Read, Buffer, 0);

                Algorithm.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return ToHex(Algorithm.Hash);
            }
        }

        /// <summary>
        /// Hash an image/sub-image.  In-memory payloads are hashed directly; mapped
        /// (large) payloads are streamed through <see cref="ImageData.CopyTo"/>.
        /// </summary>
        public static string HashImageData(ImageData Data, HashKind Kind)
        {
            if (Data == null)
                return null;

            // CopyTo respects a window's Offset/Length (RawOrNull exposes the
            // whole backing array), and it streams mapped files in 1 MiB chunks.
            using (var Sink = new HashingSink(Kind))
            {
                Data.CopyTo(Sink);
                return Sink.Finish();
            }
        }

        public static string ToHex(byte[] Data) =>
            BitConverter.ToString(Data ?? Array.Empty<byte>()).Replace("-", "").ToLowerInvariant();

        private static HashAlgorithm Create(HashKind Kind)
        {
            switch (Kind)
            {
                case HashKind.Md5: return MD5.Create();
                case HashKind.Sha1: return SHA1.Create();
                default: return SHA256.Create();
            }
        }

        /// <summary>Write-only stream that feeds data into a hash algorithm.</summary>
        private sealed class HashingSink : Stream
        {
            private readonly HashAlgorithm Algorithm;

            public HashingSink(HashKind Kind)
            {
                Algorithm = Create(Kind);
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush() { }
            public override int Read(byte[] Buffer, int Offset, int Count) => throw new NotSupportedException();
            public override long Seek(long Offset, SeekOrigin Origin) => throw new NotSupportedException();
            public override void SetLength(long Value) => throw new NotSupportedException();

            public override void Write(byte[] Buffer, int Offset, int Count)
            {
                Algorithm.TransformBlock(Buffer, Offset, Count, Buffer, Offset);
            }

            public override void WriteByte(byte Value)
            {
                var One = new[] { Value };
                Write(One, 0, 1);
            }

            public string Finish()
            {
                Algorithm.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return ToHex(Algorithm.Hash);
            }

            protected override void Dispose(bool Disposing)
            {
                if (Disposing)
                    Algorithm.Dispose();

                base.Dispose(Disposing);
            }
        }
    }
}
