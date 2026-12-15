namespace NyaFs.Filesystem.Universal
{
    /// <summary>
    /// Optional capability of a filesystem builder: add a second directory entry that points at
    /// an inode which was already created for another path.
    ///
    /// The universal writer calls <see cref="HardLink"/> for every repeated
    /// <see cref="FilesystemItem.HardlinkId"/> after the first name has been written normally.
    /// The builder must not allocate data blocks or duplicate extended attributes: the entry and
    /// the inode link count are the only on-disk changes, so both names share content, xattrs and
    /// timestamps.
    ///
    /// <paramref name="TargetPath"/> is the path whose item was written first; it is the same
    /// string that was passed to <see cref="IFilesystemBuilder"/>. Directories are never passed
    /// here. Builders throw (rather than silently creating a copy) when the target does not
    /// exist, when it is a directory, or when the new name already exists.
    /// </summary>
    public interface IFilesystemHardlinkBuilder
    {
        void HardLink(string Path, string TargetPath, uint User, uint Group, uint Mode);
    }
}
