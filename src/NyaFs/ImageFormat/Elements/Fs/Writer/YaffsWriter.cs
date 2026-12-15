namespace NyaFs.ImageFormat.Elements.Fs.Writer
{
    public class YaffsWriter : BaseFsWriter
    {
        public YaffsWriter() : base(new Filesystem.Yaffs.YaffsBuilder()) { }

        public YaffsWriter(Filesystem.Yaffs.YaffsBuilder Builder) : base(Builder) { }
    }
}
