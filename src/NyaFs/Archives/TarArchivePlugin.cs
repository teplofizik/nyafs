using NyaFs.Filesystem.Tar.Types;
using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Helper;
using NyaFs.ImageFormat.Types;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.Archives
{
    /// <summary>
    /// TAR archive reader (ustar/GNU long names/PAX), including compressed tar
    /// (gzip, bzip2, xz, zstd, lzma, lzo) through the compressor plugins.
    /// </summary>
    public sealed class TarArchivePlugin : ArchivePlugin
    {
        public TarArchivePlugin() : base("archive.tar", "tar")
        {
        }

        public override string DisplayName => "TAR archive";
        public override string[] Aliases => new[] { "tararchive", "tar-archive", "tarball", "tgz" };
        public override string[] Extensions => new[]
        {
            ".tar", ".tar.gz", ".tgz", ".tar.bz2", ".tbz2", ".tbz",
            ".tar.xz", ".txz", ".tar.zst", ".tzst", ".tar.lzma", ".tlz"
        };
        public override int Priority => 90;
        public override string Description => "ustar/GNU/PAX tar (optionally compressed)";

        public override bool DetectArchive(ImageData Data)
        {
            if ((Data == null) || (Data.Length < 512))
                return false;

            if (IsTar(Data.ReadArray(0, Data.Length)))
                return true;

            var Compression = FitHelper.DetectCompression(Data);
            if (Compression == CompressionType.IH_COMP_NONE)
                return false;

            try
            {
                return IsTar(FitHelper.GetDecompressedData(Data.ReadArray(0, Data.Length), Compression));
            }
            catch
            {
                return false;
            }
        }

        public override IArchive Open(byte[] Data, out string Error)
        {
            Error = null;

            try
            {
                var Raw = Data;
                if (!IsTar(Raw))
                {
                    var Compression = FitHelper.DetectCompression(new ImageData(Raw));
                    if (Compression == CompressionType.IH_COMP_NONE)
                    {
                        Error = "TAR magic is missing";
                        return null;
                    }
                    Raw = FitHelper.GetDecompressedData(Raw, Compression);
                }

                if (!IsTar(Raw))
                {
                    Error = "decompressed data is not a TAR archive";
                    return null;
                }

                return new Reader(Raw);
            }
            catch (Exception E)
            {
                Error = "cannot open TAR archive: " + E.Message;
                return null;
            }
        }

        private static bool IsTar(byte[] Data) =>
            (Data != null) && (Data.Length >= 262) &&
            (Data[257] == (byte)'u') && (Data[258] == (byte)'s') &&
            (Data[259] == (byte)'t') && (Data[260] == (byte)'a') && (Data[261] == (byte)'r');

        private sealed class Reader : IArchive
        {
            private readonly List<ArchiveEntry> Items = new List<ArchiveEntry>();

            public Reader(byte[] Raw)
            {
                long Offset = 0;
                string LongName = null;
                string LongLink = null;
                string PaxPath = null;
                string PaxLink = null;

                while (Offset + TarHeader.HeaderSize <= Raw.Length)
                {
                    var Header = new TarHeader(Raw, Offset);
                    if (Header.IsEmpty)
                        break;

                    var Type = (TarFileType)Header.TypeFlagByte;
                    long Size = Header.Size;
                    long DataOffset = Offset + TarHeader.HeaderSize;
                    long Next = DataOffset + Align512(Size);

                    if (Type == TarFileType.GnuLongName)
                    {
                        LongName = ReadText(Raw, DataOffset, Size);
                        Offset = Next;
                        continue;
                    }
                    if (Type == TarFileType.GnuLongLink)
                    {
                        LongLink = ReadText(Raw, DataOffset, Size);
                        Offset = Next;
                        continue;
                    }
                    if ((Header.TypeFlagByte == (byte)'x') || (Header.TypeFlagByte == (byte)'g'))
                    {
                        ParsePax(Raw, DataOffset, Size, ref PaxPath, ref PaxLink);
                        Offset = Next;
                        continue;
                    }

                    var Name = Normalize(PaxPath ?? LongName ?? Header.FullName);
                    LongName = null;
                    LongLink = null;
                    PaxPath = null;
                    PaxLink = null;

                    if (Name.Length > 0)
                    {
                        var IsDirectory = (Type == TarFileType.Directory) || Name.EndsWith("/", StringComparison.Ordinal);
                        var IsFile = (Type == TarFileType.Regular) || (Type == TarFileType.Contiguous) ||
                            (Header.TypeFlagByte == 0);

                        if (IsFile || IsDirectory)
                        {
                            var EntryName = IsDirectory ? Name.TrimEnd('/') : Name;
                            var EntrySize = IsFile ? Size : 0;
                            var EntryOffset = DataOffset;

                            Items.Add(new ArchiveEntry
                            {
                                Name = EntryName,
                                Size = EntrySize,
                                IsDirectory = IsDirectory,
                                Reader = (!IsFile || (EntrySize > Int32.MaxValue)) ? null :
                                    new Func<byte[]>(() => Slice(Raw, EntryOffset, (int)EntrySize))
                            });
                        }
                    }

                    Offset = Next;
                }
            }

            public IEnumerable<ArchiveEntry> Entries => Items;

            public void Dispose()
            {
            }

            private static byte[] Slice(byte[] Data, long Offset, int Size)
            {
                if ((Offset < 0) || (Size < 0) || (Offset + Size > Data.Length))
                    return null;

                var Result = new byte[Size];
                Buffer.BlockCopy(Data, (int)Offset, Result, 0, Size);
                return Result;
            }

            private static long Align512(long Size) => (Size + 511) & ~511L;

            private static string ReadText(byte[] Data, long Offset, long Size)
            {
                if ((Offset < 0) || (Size < 0) || (Size > Int32.MaxValue) || (Offset + Size > Data.Length))
                    return "";

                var Bytes = new byte[Size];
                Buffer.BlockCopy(Data, (int)Offset, Bytes, 0, Bytes.Length);
                var End = Array.IndexOf(Bytes, (byte)0);
                if (End < 0)
                    End = Bytes.Length;
                return Encoding.UTF8.GetString(Bytes, 0, End);
            }

            private static string Normalize(string Path)
            {
                if (String.IsNullOrEmpty(Path))
                    return "";

                Path = Path.Replace('\\', '/');
                while (Path.StartsWith("./", StringComparison.Ordinal))
                    Path = Path.Substring(2);
                if (Path.StartsWith("/", StringComparison.Ordinal))
                    Path = Path.Substring(1);
                return Path.TrimEnd('/');
            }

            private static void ParsePax(byte[] Data, long Offset, long Size, ref string Path, ref string Link)
            {
                if ((Offset < 0) || (Size <= 0) || (Size > Int32.MaxValue) || (Offset + Size > Data.Length))
                    return;

                var Body = new byte[Size];
                Buffer.BlockCopy(Data, (int)Offset, Body, 0, Body.Length);

                int Pos = 0;
                while (Pos < Body.Length)
                {
                    int Space = Array.IndexOf(Body, (byte)' ', Pos);
                    if (Space < 0)
                        break;

                    int Length;
                    if (!Int32.TryParse(Encoding.ASCII.GetString(Body, Pos, Space - Pos), out Length) ||
                        (Length <= 0) || (Pos + Length > Body.Length))
                        break;

                    int End = Pos + Length;
                    int Equals = Array.IndexOf(Body, (byte)'=', Space + 1);
                    if ((Equals < 0) || (Equals >= End))
                    {
                        Pos = End;
                        continue;
                    }

                    var Key = Encoding.ASCII.GetString(Body, Space + 1, Equals - Space - 1);
                    var ValueEnd = End;
                    while ((ValueEnd > Equals + 1) &&
                        ((Body[ValueEnd - 1] == 0) || (Body[ValueEnd - 1] == (byte)'\n')))
                        ValueEnd--;

                    var Value = Encoding.UTF8.GetString(Body, Equals + 1, ValueEnd - Equals - 1);
                    if (Key == "path")
                        Path = Value;
                    else if (Key == "linkpath")
                        Link = Value;

                    Pos = End;
                }
            }
        }
    }
}

