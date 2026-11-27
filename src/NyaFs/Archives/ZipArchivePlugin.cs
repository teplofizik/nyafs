using NyaFs.ImageFormat;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace NyaFs.Archives
{
    /// <summary>ZIP archive reader (PKZIP local header / end-of-central-directory).</summary>
    public sealed class ZipArchivePlugin : ArchivePlugin
    {
        public ZipArchivePlugin() : base("archive.zip", "zip")
        {
        }

        public override string DisplayName => "ZIP archive";
        public override string[] Aliases => new[] { "ziparchive", "zip-archive" };
        public override string[] Extensions => new[] { ".zip" };
        public override int Priority => 100;
        public override string Description => "PKZIP archive";

        public override bool DetectArchive(ImageData Data)
        {
            if ((Data == null) || (Data.Length < 4))
                return false;

            var Magic = Data.ReadUInt32(0);
            return (Magic == 0x04034B50u) || (Magic == 0x06054B50u);
        }

        public override IArchive Open(byte[] Data, out string Error)
        {
            Error = null;

            try
            {
                return new Reader(Data);
            }
            catch (Exception E)
            {
                Error = "cannot open ZIP archive: " + E.Message;
                return null;
            }
        }

        private sealed class Reader : IArchive
        {
            private readonly MemoryStream Stream;
            private readonly ZipArchive Zip;
            private readonly List<ArchiveEntry> Items = new List<ArchiveEntry>();

            public Reader(byte[] Data)
            {
                Stream = new MemoryStream(Data, false);
                Zip = new ZipArchive(Stream, ZipArchiveMode.Read, false);
                foreach (var Entry in Zip.Entries)
                {
                    var Name = Entry.FullName.Replace('\\', '/').TrimStart('/');
                    var IsDirectory = String.IsNullOrEmpty(Entry.Name) || Name.EndsWith("/", StringComparison.Ordinal);
                    if (String.IsNullOrEmpty(Name))
                        continue;

                    Items.Add(new ArchiveEntry
                    {
                        Name = IsDirectory ? Name.TrimEnd('/') : Name,
                        Size = Entry.Length,
                        IsDirectory = IsDirectory,
                        Reader = IsDirectory ? null : new Func<byte[]>(() => ReadEntry(Entry))
                    });
                }
            }

            public IEnumerable<ArchiveEntry> Entries => Items;

            private static byte[] ReadEntry(ZipArchiveEntry Entry)
            {
                if (Entry.Length > Int32.MaxValue)
                    return null;

                try
                {
                    using (var Input = Entry.Open())
                    using (var Output = new MemoryStream((int)Entry.Length))
                    {
                        Input.CopyTo(Output);
                        return Output.ToArray();
                    }
                }
                catch
                {
                    return null;
                }
            }

            public void Dispose()
            {
                Zip.Dispose();
                Stream.Dispose();
            }
        }
    }
}
