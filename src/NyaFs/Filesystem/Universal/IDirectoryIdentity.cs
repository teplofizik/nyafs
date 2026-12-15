namespace NyaFs.Filesystem.Universal
{
    /// <summary>
    /// Optional reader capability: a stable identity of the directory behind a path.
    /// Used to stop recursive imports when directory entries point back to an
    /// already visited directory (corrupt or vendor specific filesystems).
    /// </summary>
    public interface IDirectoryIdentity
    {
        /// <summary>
        /// Returns an identity for the directory at <paramref name="Path"/>, or null
        /// when the path is not a directory or cannot be resolved.
        /// </summary>
        string GetDirectoryIdentity(string Path);
    }
}
