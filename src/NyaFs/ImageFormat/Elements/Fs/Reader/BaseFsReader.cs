using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NyaFs.ImageFormat.Elements.Fs.Reader
{
    public class BaseFsReader : Reader
    {
        protected Filesystem.Universal.IFilesystemReader FsReader;
        Types.FsType FsType;
        long FsSize;
        bool SourceRaw;

        public BaseFsReader(Types.FsType FsType, Filesystem.Universal.IFilesystemReader FsReader, long FsSize = 0, bool SourceRaw = false)
        {
            this.FsType = FsType;
            this.FsReader = FsReader;
            this.FsSize = FsSize;
            this.SourceRaw = SourceRaw;
        }

        /// <summary>
        /// Читаем в файловую систему из cpio-файла
        /// </summary>
        /// <param name="Dst"></param>
        public override void ReadToFs(LinuxFilesystem Dst)
        {
            var Visited = new HashSet<string>(StringComparer.Ordinal);
            var RootIdentity = (FsReader as Filesystem.Universal.IDirectoryIdentity)?.GetDirectoryIdentity("/");
            if (RootIdentity != null)
                Visited.Add(RootIdentity);

            ImportDir(Dst.Fs.Root, "/", 0, Visited);

            // Preserve the root directory's own owner/permissions when the reader can report them.
            if ((FsReader is Filesystem.Universal.IRootFsInfo RootInfo) &&
                RootInfo.TryGetRootFsItem(out uint RootUser, out uint RootGroup, out uint RootMode))
            {
                Dst.Fs.Root.User = RootUser;
                Dst.Fs.Root.Group = RootGroup;
                Dst.Fs.Root.Mode = RootMode;
            }

            if (FsReader is Filesystem.Universal.IRootXattrs RootXattrs)
            {
                var Xattrs = RootXattrs.GetRootXattrs();
                if (Xattrs != null)
                {
                    foreach (var X in Xattrs)
                        Dst.Fs.Root.Xattrs[X.Key] = X.Value;
                }
            }

            if (Dst.Info.Type == Types.ImageType.IH_TYPE_INVALID)
                Dst.Info.Type = Types.ImageType.IH_TYPE_RAMDISK;

            Dst.FilesystemType = FsType;
            Dst.FsSize = FsSize;
            Dst.UbiFsRaw = SourceRaw;
            Dst.ReadComplete = !(FsReader is Filesystem.Universal.IReadCompleteness Completeness) || Completeness.IsComplete;

            if (FsReader is Filesystem.CramFs.ICramFsEndian Endian)
            {
                Dst.CramFsBigEndian = Endian.BigEndian;
                Dst.CramFsWideInodes = Endian.WideInodes;
            }
        }

        private void ImportDir(Filesystem.Universal.Items.Dir Dir, string Path, int Depth, HashSet<string> Visited)
        {
            // Corrupt or deliberately back-linked directory entries can make the
            // recursive walk unbounded. Real filesystem trees are far shallower.
            if (Depth > 64)
                return;

            var Elements = FsReader.ReadDir(Path);
            if (Elements == null)
                return;

            foreach (var E in Elements)
            {
                Filesystem.Universal.FilesystemItem Created = null;

                switch (E.NodeType)
                {
                    case Filesystem.Universal.Types.FilesystemItemType.Directory:
                        {
                            var SubDir = new Filesystem.Universal.Items.Dir(E.Path, E.User, E.Group, E.HexMode);
                            Dir.Items.Add(SubDir);
                            Created = SubDir;

                            var Identity = (FsReader as Filesystem.Universal.IDirectoryIdentity)?.GetDirectoryIdentity(E.Path);
                            if ((Identity == null) || Visited.Add(Identity))
                                ImportDir(SubDir, E.Path, Depth + 1, Visited);
                        }
                        break;
                    case Filesystem.Universal.Types.FilesystemItemType.File:
                        {
                            var Data = FsReader.Read(E.Path) ?? new byte[0];
                            Created = new Filesystem.Universal.Items.File(E.Path, E.User, E.Group, E.HexMode, Data);
                            Dir.Items.Add(Created);
                        }
                        break;
                    case Filesystem.Universal.Types.FilesystemItemType.SymLink:
                        {
                            Created = new Filesystem.Universal.Items.SymLink(E.Path, E.User, E.Group, E.HexMode, FsReader.ReadLink(E.Path));
                            Dir.Items.Add(Created);
                        }
                        break;
                    case Filesystem.Universal.Types.FilesystemItemType.Fifo:
                        {
                            Created = new Filesystem.Universal.Items.Fifo(E.Path, E.User, E.Group, E.HexMode);
                            Dir.Items.Add(Created);
                        }
                        break;
                    case Filesystem.Universal.Types.FilesystemItemType.Socket:
                        {
                            Created = new Filesystem.Universal.Items.Socket(E.Path, E.User, E.Group, E.HexMode);
                            Dir.Items.Add(Created);
                        }
                        break;
                    case Filesystem.Universal.Types.FilesystemItemType.Character:
                        {
                            var DevInfo = FsReader.ReadDevice(E.Path);
                            var Char = new Filesystem.Universal.Items.Char(E.Path, E.User, E.Group, E.HexMode);
                            Char.Major = DevInfo?.Major ?? 0;
                            Char.Minor = DevInfo?.Minor ?? 0;
                            Created = Char;
                            Dir.Items.Add(Char);
                        }
                        break;
                    case Filesystem.Universal.Types.FilesystemItemType.Block:
                        {
                            var DevInfo = FsReader.ReadDevice(E.Path);
                            var Block = new Filesystem.Universal.Items.Block(E.Path, E.User, E.Group, E.HexMode);
                            Block.Major = DevInfo?.Major ?? 0;
                            Block.Minor = DevInfo?.Minor ?? 0;
                            Created = Block;
                            Dir.Items.Add(Block);
                        }
                        break;
                }

                if ((Created != null) && (E.Created != DateTime.MinValue))
                    Created.Created = E.Created;

                if ((Created != null) && (E.Modified != DateTime.MinValue))
                    Created.Modified = E.Modified;

                if ((Created != null) && (E.Xattrs != null))
                {
                    foreach (var X in E.Xattrs)
                        Created.Xattrs[X.Key] = X.Value;
                }

                // Two names that share an inode (nlink > 1) are hard links of one file. The writer
                // re-creates the second name as a link instead of duplicating the content.
                // Directories always have nlink >= 2 (own "." plus ".." in each child), so they are
                // never grouped here.
                if ((Created != null) && (E.InodeId.HasValue) &&
                    (E.LinkCount > 1) && (E.NodeType != Filesystem.Universal.Types.FilesystemItemType.Directory))
                {
                    Created.HardlinkId = E.InodeId;
                }
            }
        }
    }
}