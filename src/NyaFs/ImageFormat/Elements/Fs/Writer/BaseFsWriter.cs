using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.ImageFormat.Elements.Fs.Writer
{
    public class BaseFsWriter : Writer
    {
        string Filename = null;
        byte[] FsData = null;
        Filesystem.Universal.IFilesystemBuilder Builder;
        Func<System.IO.Stream, Filesystem.Universal.IFilesystemBuilder> StreamingBuilderFactory;

        public BaseFsWriter(Filesystem.Universal.IFilesystemBuilder Builder)
        {
            this.Builder = Builder;
        }

        public BaseFsWriter(Filesystem.Universal.IFilesystemBuilder Builder, Func<System.IO.Stream, Filesystem.Universal.IFilesystemBuilder> StreamingBuilderFactory)
        {
            this.Builder = Builder;
            this.StreamingBuilderFactory = StreamingBuilderFactory;
        }

        public BaseFsWriter(Filesystem.Universal.IFilesystemBuilder Builder, string Filename)
        {
            this.Builder = Builder;
            this.Filename = Filename;
        }

        public override bool SupportsStreaming => (StreamingBuilderFactory != null) || (Builder is Filesystem.Universal.IFilesystemStreamBuilder);

        public override void WriteFs(LinuxFilesystem Fs)
        {
            if (Builder == null)
                throw new InvalidOperationException(
                    "This filesystem is too large to be built as a byte[]; use the streaming writer (WriteFsTo)");

            ProcessDirectory(Builder, Fs.Fs.Root);

            var Data = Builder.GetFilesystemImage();
            if (Filename != null)
            {
                FsData = null;
                System.IO.File.WriteAllBytes(Filename, Data);
            }
            else
                FsData = Data;
        }

        public override bool WriteFsTo(System.IO.Stream Output, LinuxFilesystem Fs)
        {
            if ((StreamingBuilderFactory != null) && Output.CanSeek)
                Builder = StreamingBuilderFactory(Output);

            ProcessDirectory(Builder, Fs.Fs.Root);

            if (Builder is Filesystem.Universal.IFilesystemStreamBuilder StreamBuilder)
            {
                StreamBuilder.WriteFilesystemImage(Output);
                return true;
            }

            var Data = Builder.GetFilesystemImage();
            if (Data == null)
                return false;

            Output.Write(Data, 0, Data.Length);
            return true;
        }

        /// <summary>Populate a builder from a filesystem tree without producing an image.</summary>
        public static void Populate(Filesystem.Universal.IFilesystemBuilder Builder, LinuxFilesystem Fs)
        {
            if (Builder == null) throw new ArgumentNullException(nameof(Builder));
            if (Fs == null) throw new ArgumentNullException(nameof(Fs));

            ProcessDirectory(Builder, Fs.Fs.Root);
        }

        private static void ProcessDirectory(Filesystem.Universal.IFilesystemBuilder Builder, Filesystem.Universal.Items.Dir Dir)
        {
            ProcessDirectory(Builder, Dir, new Dictionary<ulong, string>());
        }

        private static void ProcessDirectory(Filesystem.Universal.IFilesystemBuilder Builder, Filesystem.Universal.Items.Dir Dir, Dictionary<ulong, string> Hardlinks)
        {
            Builder.Directory(Dir.Filename, Dir.User, Dir.Group, Dir.Mode);
            Attach(Builder, Dir);
            SetTimes(Builder, Dir);
            foreach (var I in Dir.Items)
            {
                // Hard links: the first name of an inode is written normally, every later name only
                // adds a directory entry. Builders without IFilesystemHardlinkBuilder keep writing a
                // full duplicate, which is the historical behaviour.
                if ((I.ItemType != Filesystem.Universal.Types.FilesystemItemType.Directory) &&
                    I.HardlinkId.HasValue && (Builder is Filesystem.Universal.IFilesystemHardlinkBuilder Hlb))
                {
                    if (Hardlinks.TryGetValue(I.HardlinkId.Value, out string FirstPath))
                    {
                        Hlb.HardLink(I.Filename, FirstPath, I.User, I.Group, I.Mode);
                        continue;
                    }

                    Hardlinks[I.HardlinkId.Value] = I.Filename;
                }

                switch (I.ItemType)
                {
                    case Filesystem.Universal.Types.FilesystemItemType.Directory:
                        ProcessDirectory(Builder, I as Filesystem.Universal.Items.Dir, Hardlinks);
                        break;
                    case Filesystem.Universal.Types.FilesystemItemType.File:
                        Builder.File(I.Filename, (I as Filesystem.Universal.Items.File).Content, I.User, I.Group, I.Mode);
                        Attach(Builder, I);
                        SetTimes(Builder, I);
                        break;
                    case Filesystem.Universal.Types.FilesystemItemType.SymLink:
                        Builder.SymLink(I.Filename, (I as Filesystem.Universal.Items.SymLink).Target, I.User, I.Group, I.Mode);
                        Attach(Builder, I);
                        SetTimes(Builder, I);
                        break;
                    case Filesystem.Universal.Types.FilesystemItemType.Character:
                        {
                            var C = I as Filesystem.Universal.Items.Char;
                            Builder.Char(I.Filename, C.Major, C.Minor, I.User, I.Group, I.Mode);
                            Attach(Builder, I);
                            SetTimes(Builder, I);
                        }
                        break;
                    case Filesystem.Universal.Types.FilesystemItemType.Block:
                        {
                            var B = I as Filesystem.Universal.Items.Block;
                            Builder.Block(I.Filename, B.Major, B.Minor, I.User, I.Group, I.Mode);
                            Attach(Builder, I);
                            SetTimes(Builder, I);
                        }
                        break;
                    case Filesystem.Universal.Types.FilesystemItemType.Fifo:
                        Builder.Fifo(I.Filename, I.User, I.Group, I.Mode);
                        Attach(Builder, I);
                        SetTimes(Builder, I);
                        break;
                    case Filesystem.Universal.Types.FilesystemItemType.Socket:
                        Builder.Socket(I.Filename, I.User, I.Group, I.Mode);
                        Attach(Builder, I);
                        SetTimes(Builder, I);
                        break;
                }
            }
        }

        private static void SetTimes(Filesystem.Universal.IFilesystemBuilder Builder, Filesystem.Universal.FilesystemItem I)
        {
            if (Builder is Filesystem.Universal.IFilesystemTimeBuilder Tb)
                Tb.SetItemTimes(I.Filename, I.Created, I.Modified);
        }

        private static void Attach(Filesystem.Universal.IFilesystemBuilder Builder, Filesystem.Universal.FilesystemItem I)
        {
            if ((I.Xattrs.Count == 0) || !(Builder is Filesystem.Universal.IXattrBuilder Xb))
                return;

            foreach (var X in I.Xattrs)
                Xb.Xattr(I.Filename, X.Key, X.Value);
        }

        public override bool HasRawStreamData => (FsData != null);

        public override byte[] RawStream => FsData;
    }
}
