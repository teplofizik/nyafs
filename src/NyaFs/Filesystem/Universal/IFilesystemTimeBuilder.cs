using System;

namespace NyaFs.Filesystem.Universal
{
    /// <summary>
    /// Optional capability of a filesystem builder: store timestamps for an item identified by
    /// its path. The path is the same string that was passed to <see cref="IFilesystemBuilder"/>,
    /// so a builder can normalise it exactly like it normalises item paths.
    ///
    /// Both values are passed as they came from the universal tree; a value of
    /// <see cref="DateTime.MinValue"/> (or any other value &lt;= the Unix epoch) means "not
    /// supplied" and the builder must keep its existing default for that field.
    /// </summary>
    public interface IFilesystemTimeBuilder
    {
        void SetItemTimes(string Path, DateTime Created, DateTime Modified);
    }
}
