using NyaFs.ImageFormat;
using NyaFs.ImageFormat.Plugins.Base;
using System;
using System.Collections.Generic;

namespace NyaFs.Archives
{
    /// <summary>
    /// One file/directory inside an archive. Content is read lazily so `archive list`
    /// does not have to materialise every entry.
    /// </summary>
    public sealed class ArchiveEntry
    {
        public string Name = "";
        public long Size;
        public bool IsDirectory;
        public Func<byte[]> Reader;

        public byte[] ReadContent() => (Reader == null) ? null : Reader();
    }

    public interface IArchive : IDisposable
    {
        IEnumerable<ArchiveEntry> Entries { get; }
    }

    /// <summary>
    /// Archive container plugin (zip/tar/...). Archives are not image formats: they are
    /// opened by the `archive` command, which then feeds selected entries to the normal
    /// image pipeline.
    /// </summary>
    public abstract class ArchivePlugin : NyaPlugin
    {
        public readonly string Format;

        protected ArchivePlugin(string Name, string Format) : base(Name, "archive")
        {
            this.Format = Format;
        }

        public virtual string DisplayName => Format;
        public virtual string[] Aliases => Array.Empty<string>();
        public virtual string[] Extensions => Array.Empty<string>();
        public override int Priority => 0;
        public virtual string Description => "";

        public abstract bool DetectArchive(ImageData Data);
        public abstract IArchive Open(byte[] Data, out string Error);
    }
}
