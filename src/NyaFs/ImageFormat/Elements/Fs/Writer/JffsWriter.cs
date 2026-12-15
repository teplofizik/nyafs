namespace NyaFs.ImageFormat.Elements.Fs.Writer
{
    public class JffsWriter : BaseFsWriter
    {
        public JffsWriter() : base(new Filesystem.Jffs.JffsBuilder()) { }

        public JffsWriter(LinuxFilesystem Fs) : base(CreateBuilder(Fs)) { }

        private static Filesystem.Jffs.JffsBuilder CreateBuilder(LinuxFilesystem Fs) =>
            new Filesystem.Jffs.JffsBuilder(Fs.JffsEraseBlockSize, Fs.JffsPageSize);
    }
}
