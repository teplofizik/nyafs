using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Filesystem.Universal;
using NyaFs.Filesystem.Universal.Types;

namespace NyaFs.Filesystem.Ufs
{
    /// <summary>
    /// Field offsets inside the BSD Fast Filesystem superblock (<c>struct fs</c>).
    ///
    /// The superblock layout is frozen by the on-disk format; the values below were
    /// verified against images written by FreeBSD <c>makefs -t ffs -o version=1</c>
    /// (32/48/64/128 MiB) and against the way SleuthKit reads them.
    /// </summary>
    internal static class UfsSuperblock
    {
        public const int Offset = 8192;              // SBLOCK_UFS1
        public const int Size = 1376;                // sizeof(struct fs)
        public const int Sbsize = 2048;              // fs_sbsize used by newfs/makefs

        public const int FirstField = 0x000;
        public const int Sblkno = 0x008;
        public const int Cblkno = 0x00C;
        public const int Iblkno = 0x010;
        public const int Dblkno = 0x014;
        public const int OldTime = 0x020;
        public const int OldSize = 0x024;
        public const int OldDsize = 0x028;
        public const int Ncg = 0x02C;
        public const int Bsize = 0x030;
        public const int Fsize = 0x034;
        public const int Frag = 0x038;
        public const int MinFree = 0x03C;
        public const int RotDelay = 0x040;
        public const int Rps = 0x044;
        public const int Bmask = 0x048;
        public const int Fmask = 0x04C;
        public const int Bshift = 0x050;
        public const int Fshift = 0x054;
        public const int MaxContig = 0x058;
        public const int MaxBpg = 0x05C;
        public const int FragShift = 0x060;
        public const int FsToDbShift = 0x064;
        public const int SbSizeField = 0x068;
        public const int NIndir = 0x074;
        public const int Inopb = 0x078;
        public const int OldNsPf = 0x07C;
        public const int Optim = 0x080;
        public const int OldNpsect = 0x084;
        public const int OldInterleave = 0x088;
        public const int OldTrackSkew = 0x08C;
        public const int FsId = 0x090;
        public const int OldCsAddr = 0x098;
        public const int CsSize = 0x09C;
        public const int CgSize = 0x0A0;
        public const int OldNsect = 0x0A8;
        public const int OldSpc = 0x0AC;
        public const int OldNcyl = 0x0B0;
        public const int OldCpg = 0x0B4;
        public const int Ipg = 0x0B8;
        public const int Fpg = 0x0BC;
        public const int OldCsTotal = 0x0C0;
        public const int Fmod = 0x0D0;
        public const int Clean = 0x0D1;
        public const int Ronly = 0x0D2;
        public const int OldFlags = 0x0D3;
        public const int FsMnt = 0x0D4;              // MAXMNTLEN = 88
        public const int VolName = 0x12C;            // MAXVOLLEN = 32
        public const int CgRotor = 0x158;
        // ... variable-size region (pointers / spare) is left as zero ...
        public const int SbLockActuAlloc = 0x3E0;
        public const int SbLockLoc = 0x3E8;
        public const int CsTotal = 0x3F0;            // struct csum_total (6 x int64)
        public const int Time = 0x430;
        public const int Size64 = 0x438;
        public const int Dsize64 = 0x440;
        public const int CsAddr = 0x448;
        public const int PendingBlocks = 0x450;
        public const int PendingInodes = 0x458;
        public const int SnapInum = 0x45C;           // FSMAXSNAP = 20
        public const int AvgFileSize = 0x4AC;
        public const int AvgFpDir = 0x4B0;
        public const int SaveCgSize = 0x4B4;
        public const int Mtime = 0x4B8;
        public const int SujFree = 0x4BC;
        public const int Flags = 0x520;
        public const int ContigSumSize = 0x524;
        public const int MaxSymlinkLen = 0x528;
        public const int OldInodeFmt = 0x52C;
        public const int MaxFileSize = 0x530;
        public const int QbMask = 0x538;
        public const int QfMask = 0x540;
        public const int State = 0x548;
        public const int OldPostBlFormat = 0x54C;
        public const int OldNrPos = 0x550;
        public const int Magic = 0x55C;
    }

    /// <summary>
    /// Field offsets inside a BSD cylinder group (<c>struct cg</c>, MAXFRAG = 8).
    /// The offsets of the maps are stored in the header itself, so a reader only
    /// needs <see cref="IusedOff"/> and <see cref="FreeOff"/>.
    /// </summary>
    internal static class UfsCylinderGroup
    {
        public const int FirstField = 0x000;
        public const int Magic = 0x004;
        public const int OldTime = 0x008;
        public const int Cgx = 0x00C;
        public const int OldNcyl = 0x010;
        public const int OldNiblk = 0x012;
        public const int NDblk = 0x014;
        public const int Cs = 0x018;                 // struct csum (4 x int32)
        public const int Rotor = 0x028;
        public const int FRotor = 0x02C;
        public const int IRotor = 0x030;
        public const int FrSum = 0x034;              // MAXFRAG = 8 entries
        public const int BtotOff = 0x054;
        public const int Boff = 0x058;
        public const int IusedOff = 0x05C;
        public const int FreeOff = 0x060;
        public const int NextFreeOff = 0x064;
        public const int ClusterSumOff = 0x068;
        public const int ClusterOff = 0x06C;
        public const int NClusterBlks = 0x070;
        public const int Niblk = 0x074;
        public const int InitedIblk = 0x078;
        public const int Unrefs = 0x07C;
        public const int Space = 0x0A8;              // cg_space[] start (as written by makefs)

        /// <summary>Used-inode map offset for 64 inodes per group (header + legacy cylinder tables).</summary>
        public const int IusedBase = 174;
    }

    /// <summary>Offsets inside a UFS1 on-disk inode (<c>struct ufs1_dinode</c>, 128 bytes).</summary>
    internal static class UfsDinode
    {
        public const int Size = 128;
        public const int Mode = 0;
        public const int Nlink = 2;
        public const int OldId = 4;
        public const int SizeField = 8;              // u_int64_t
        public const int Atime = 16;
        public const int AtimeNsec = 20;
        public const int Mtime = 24;
        public const int MtimeNsec = 28;
        public const int Ctime = 32;
        public const int CtimeNsec = 36;
        public const int Db = 40;                    // 12 direct block pointers
        public const int Ib = 88;                    // 3 indirect block pointers
        public const int Flags = 100;
        public const int Blocks = 104;
        public const int Gen = 108;
        public const int Uid = 112;
        public const int Gid = 116;
        public const int ModRev = 120;

        public const int DirectCount = 12;
        public const int IndirectCount = 3;
        public const int SymlinkBlockBytes = 60;     // di_db + di_ib inline area
    }

    /// <summary>BSD directory entry (<c>struct direct</c>) constants.</summary>
    internal static class UfsDirect
    {
        public const int HeaderSize = 8;
        public const int BlockSize = 512;            // DIRBLKSIZ
        public const int MaxNameLength = 255;

        public const int DtUnknown = 0;
        public const int DtFifo = 1;
        public const int DtChr = 2;
        public const int DtDir = 4;
        public const int DtBlk = 6;
        public const int DtReg = 8;
        public const int DtLnk = 10;
        public const int DtSock = 12;
    }

    /// <summary>Parsed UFS1 inode (only the fields the reader needs).</summary>
    internal sealed class UfsInode
    {
        public long Ino;
        public ushort Mode;
        public short Nlink;
        public long Size;
        public int Atime;
        public int Mtime;
        public int Ctime;
        public uint Flags;
        public uint Blocks;
        public uint Gen;
        public uint Uid;
        public uint Gid;
        public readonly uint[] Db = new uint[UfsDinode.DirectCount];
        public readonly uint[] Ib = new uint[UfsDinode.IndirectCount];
        public readonly byte[] Raw = new byte[UfsDinode.Size];

        public bool IsDirectory => (Mode & 0xF000) == 0x4000;
        public bool IsRegular => (Mode & 0xF000) == 0x8000;
        public bool IsSymlink => (Mode & 0xF000) == 0xA000;
        public bool IsCharacter => (Mode & 0xF000) == 0x2000;
        public bool IsBlock => (Mode & 0xF000) == 0x6000;
        public bool IsFifo => (Mode & 0xF000) == 0x1000;
        public bool IsSocket => (Mode & 0xF000) == 0xC000;
    }

    /// <summary>
    /// UFS1 (Berkeley Fast Filesystem) volume reader.
    ///
    /// Supported: 4 KiB..64 KiB blocks with 512..8192 byte fragments, any number of
    /// cylinder groups, direct/single/double/triple indirect blocks, BSD directories
    /// (512-byte directory blocks), fast (inline) and extent backed symlinks,
    /// character/block devices, fifos, sockets, uid/gid/mode.
    ///
    /// Not supported: UFS2 (detected and reported as unsupported), soft updates
    /// journals, extended attributes and hard link identity.
    /// </summary>
    public class UfsReader : IFilesystemReader, IRootFsInfo, IDirectoryIdentity, IReadCompleteness
    {
        private readonly byte[] Data;

        private readonly int BSize;
        private readonly int FSize;
        private readonly int Frag;
        private readonly int NIndir;
        private readonly int InodesPerBlock;
        private readonly int InodeSize;

        private readonly long TotalFrags;
        private readonly int Ncg;
        private readonly int Ipg;
        private readonly int Fpg;
        private readonly int Iblkno;
        private readonly int MaxSymlinkLen;
        private readonly string Label;

        private readonly Dictionary<long, UfsInode> InodeCache = new Dictionary<long, UfsInode>();
        private readonly Dictionary<string, long> PathCache = new Dictionary<string, long>(StringComparer.Ordinal);

        public bool IsComplete { get; private set; } = true;

        public string VolumeName => Label;

        public static bool IsUfs1(byte[] Raw) => Detect(Raw) == 1;

        /// <summary>Returns 1 for UFS1, 2 for UFS2 and 0 when no superblock is present.</summary>
        public static int Detect(byte[] Raw)
        {
            if ((Raw == null) || (Raw.Length < UfsSuperblock.Offset + UfsSuperblock.Size))
                return 0;

            uint Magic = ReadU32(Raw, UfsSuperblock.Offset + UfsSuperblock.Magic);
            if (Magic == UfsConstants.MagicUfs1)
                return 1;
            if (Magic == UfsConstants.MagicUfs2)
                return 2;

            return 0;
        }

        public UfsReader(byte[] Raw)
        {
            if (Raw == null)
                throw new ArgumentNullException(nameof(Raw));

            Data = Raw;

            if (Raw.Length < UfsSuperblock.Offset + UfsSuperblock.Size)
                throw new InvalidOperationException("UFS superblock is missing");

            int Sb = UfsSuperblock.Offset;
            uint Magic = ReadU32(Raw, Sb + UfsSuperblock.Magic);
            if (Magic == UfsConstants.MagicUfs2)
                throw new InvalidOperationException("UFS2 volumes are not supported (UFS1 only)");
            if (Magic != UfsConstants.MagicUfs1)
                throw new InvalidOperationException("UFS1 superblock signature is missing");

            BSize = (int)ReadU32(Raw, Sb + UfsSuperblock.Bsize);
            FSize = (int)ReadU32(Raw, Sb + UfsSuperblock.Fsize);
            Frag = (int)ReadU32(Raw, Sb + UfsSuperblock.Frag);
            Ncg = (int)ReadU32(Raw, Sb + UfsSuperblock.Ncg);
            Ipg = (int)ReadU32(Raw, Sb + UfsSuperblock.Ipg);
            Fpg = (int)ReadU32(Raw, Sb + UfsSuperblock.Fpg);
            Iblkno = (int)ReadU32(Raw, Sb + UfsSuperblock.Iblkno);

            if ((BSize < 1024) || (BSize > 65536) || ((BSize & (BSize - 1)) != 0))
                throw new InvalidOperationException("UFS1 superblock has an invalid block size");
            if ((FSize < 512) || (FSize > 8192) || ((FSize & (FSize - 1)) != 0))
                throw new InvalidOperationException("UFS1 superblock has an invalid fragment size");
            if ((Frag < 1) || (Frag > 8) || (Frag != (BSize / FSize)))
                throw new InvalidOperationException("UFS1 superblock has an invalid fragments-per-block value");
            if ((Ncg <= 0) || (Ipg <= 0) || (Fpg <= 0))
                throw new InvalidOperationException("UFS1 superblock has an invalid cylinder group geometry");
            if (Iblkno <= 0)
                throw new InvalidOperationException("UFS1 superblock has an invalid inode area offset");

            int Inopb = (int)ReadU32(Raw, Sb + UfsSuperblock.Inopb);
            if ((Inopb <= 0) || ((BSize % Inopb) != 0))
                Inopb = BSize / UfsDinode.Size;

            InodeSize = BSize / Inopb;
            InodesPerBlock = Inopb;
            if ((InodeSize < UfsDinode.Size) || ((InodeSize % UfsDinode.Size) != 0))
                throw new InvalidOperationException("UFS1 volumes with variable inode size are not supported");

            NIndir = BSize / 4;

            long Size64 = (long)ReadU64(Raw, Sb + UfsSuperblock.Size64);
            if (Size64 <= 0)
                Size64 = (long)ReadU32(Raw, Sb + UfsSuperblock.OldSize);
            if (Size64 <= 0)
                throw new InvalidOperationException("UFS1 superblock has no volume size");

            long MaxFrags = (long)Raw.Length / FSize;
            TotalFrags = Math.Min(Size64, MaxFrags > 0 ? MaxFrags : Size64);
            if (TotalFrags < Size64)
                IsComplete = false;

            int SymlinkLen = (int)ReadU32(Raw, Sb + UfsSuperblock.MaxSymlinkLen);
            MaxSymlinkLen = ((SymlinkLen < 0) || (SymlinkLen > UfsDinode.SymlinkBlockBytes))
                ? UfsDinode.SymlinkBlockBytes
                : SymlinkLen;

            Label = ReadCString(Raw, Sb + UfsSuperblock.VolName, 32);
        }

        // ---------------------------------------------------------------- inode

        private long InodeOffset(long Ino)
        {
            long Cg = Ino / Ipg;
            long Local = Ino % Ipg;
            long Block = Local / InodesPerBlock;
            long FragStart = Cg * Fpg + Iblkno + Block * Frag;
            return FragStart * FSize + (Local % InodesPerBlock) * InodeSize;
        }

        internal UfsInode ReadInode(long Ino)
        {
            if (InodeCache.TryGetValue(Ino, out UfsInode Cached))
                return Cached;

            var Res = new UfsInode { Ino = Ino };

            if ((Ino < 0) || ((Ino / Ipg) >= Ncg))
            {
                IsComplete = false;
                InodeCache[Ino] = Res;
                return Res;
            }

            long Off = InodeOffset(Ino);
            if ((Off < 0) || (Off + UfsDinode.Size > Data.LongLength))
            {
                IsComplete = false;
                InodeCache[Ino] = Res;
                return Res;
            }

            Array.Copy(Data, Off, Res.Raw, 0, UfsDinode.Size);

            Res.Mode = ReadU16(Res.Raw, UfsDinode.Mode);
            Res.Nlink = ReadI16(Res.Raw, UfsDinode.Nlink);
            Res.Size = (long)ReadU64(Res.Raw, UfsDinode.SizeField);
            Res.Atime = (int)ReadU32(Res.Raw, UfsDinode.Atime);
            Res.Mtime = (int)ReadU32(Res.Raw, UfsDinode.Mtime);
            Res.Ctime = (int)ReadU32(Res.Raw, UfsDinode.Ctime);
            Res.Flags = ReadU32(Res.Raw, UfsDinode.Flags);
            Res.Blocks = ReadU32(Res.Raw, UfsDinode.Blocks);
            Res.Gen = ReadU32(Res.Raw, UfsDinode.Gen);
            Res.Uid = ReadU32(Res.Raw, UfsDinode.Uid);
            Res.Gid = ReadU32(Res.Raw, UfsDinode.Gid);

            for (int I = 0; I < UfsDinode.DirectCount; I++)
                Res.Db[I] = ReadU32(Res.Raw, UfsDinode.Db + I * 4);
            for (int I = 0; I < UfsDinode.IndirectCount; I++)
                Res.Ib[I] = ReadU32(Res.Raw, UfsDinode.Ib + I * 4);

            if (Res.Size < 0)
            {
                IsComplete = false;
                Res.Size = 0;
            }

            InodeCache[Ino] = Res;
            return Res;
        }

        // --------------------------------------------------------------- blocks

        private uint ReadPointer(ulong BlockFrag, long Index)
        {
            long Off = (long)BlockFrag * FSize + Index * 4;
            if ((BlockFrag == 0) || (Off < 0) || (Off + 4 > Data.LongLength))
                return 0;

            return ReadU32(Data, (int)Off);
        }

        /// <summary>Data fragment address of a logical file block, or 0 for a hole.</summary>
        private uint GetBlockFrag(UfsInode Inode, long LogicalBlock)
        {
            if (LogicalBlock < UfsDinode.DirectCount)
                return Inode.Db[LogicalBlock];

            long Index = LogicalBlock - UfsDinode.DirectCount;

            if (Index < NIndir)
                return ReadPointer(Inode.Ib[0], Index);

            Index -= NIndir;
            if (Index < (long)NIndir * NIndir)
            {
                ulong L1 = ReadPointer(Inode.Ib[1], Index / NIndir);
                return ReadPointer(L1, Index % NIndir);
            }

            Index -= (long)NIndir * NIndir;
            if (Index < (long)NIndir * NIndir * NIndir)
            {
                ulong L1 = ReadPointer(Inode.Ib[2], Index / ((long)NIndir * NIndir));
                ulong L2 = ReadPointer(L1, (Index / NIndir) % NIndir);
                return ReadPointer(L2, Index % NIndir);
            }

            IsComplete = false;
            return 0;
        }

        internal byte[] ReadData(UfsInode Inode)
        {
            long Size = Inode.Size;
            if (Size <= 0)
                return Array.Empty<byte>();

            if (Size > int.MaxValue)
            {
                Log.Error(0, "UFS1 file is too large to materialize: " + Size + " bytes");
                IsComplete = false;
                Size = int.MaxValue;
            }

            long MaxBytes = TotalFrags * FSize;
            if (Size > MaxBytes)
            {
                IsComplete = false;
                Size = MaxBytes;
            }

            byte[] Res = new byte[Size];
            long Blocks = (Size + BSize - 1) / BSize;

            for (long I = 0; I < Blocks; I++)
            {
                uint FragAddr = GetBlockFrag(Inode, I);
                if (FragAddr == 0)
                    continue;

                long Dst = I * BSize;
                int Len = (int)Math.Min(BSize, Size - Dst);
                long Src = (long)FragAddr * FSize;
                if ((Src < 0) || (Src >= Data.LongLength))
                {
                    IsComplete = false;
                    continue;
                }

                int Available = (int)Math.Min(Len, Data.LongLength - Src);
                if (Available < Len)
                    IsComplete = false;
                if (Available > 0)
                    Array.Copy(Data, Src, Res, Dst, Available);
            }

            return Res;
        }

        /// <summary>Content of a fast (inline) symlink, or null when the inode is not fast.</summary>
        internal byte[] ReadFastSymlink(UfsInode Inode)
        {
            if ((Inode.Size <= 0) || (Inode.Size > UfsDinode.SymlinkBlockBytes))
                return null;

            byte[] Res = new byte[Inode.Size];
            Array.Copy(Inode.Raw, UfsDinode.Db, Res, 0, (int)Inode.Size);
            return Res;
        }

        // ------------------------------------------------------------ directory

        private sealed class DirRecord
        {
            public string Name;
            public long Ino;
            public int Type;
        }

        private List<DirRecord> ReadDirRecords(UfsInode Inode)
        {
            var Res = new List<DirRecord>();
            if (!Inode.IsDirectory)
                return Res;

            byte[] Content = ReadData(Inode);
            int Pos = 0;
            while ((Pos + UfsDirect.HeaderSize) <= Content.Length)
            {
                uint Ino = ReadU32(Content, Pos);
                int RecLen = ReadU16(Content, Pos + 4);
                int Type = Content[Pos + 6];
                int NameLen = Content[Pos + 7];

                if ((RecLen < UfsDirect.HeaderSize) || ((Pos + RecLen) > Content.Length))
                {
                    IsComplete = false;
                    break;
                }

                if (NameLen > (RecLen - UfsDirect.HeaderSize))
                {
                    IsComplete = false;
                    NameLen = RecLen - UfsDirect.HeaderSize;
                }

                if ((Ino != 0) && (NameLen > 0) && (NameLen <= UfsDirect.MaxNameLength))
                {
                    string Name = Encoding.UTF8.GetString(Content, Pos + UfsDirect.HeaderSize, NameLen);
                    Res.Add(new DirRecord { Name = Name, Ino = Ino, Type = Type });
                }

                Pos += RecLen;
            }

            return Res;
        }

        // ------------------------------------------------------------ path walk

        private long Resolve(string Path)
        {
            if (string.IsNullOrEmpty(Path) || (Path == "/"))
                return UfsConstants.RootIno;

            if (PathCache.TryGetValue(Path, out long Cached))
                return Cached;

            string Normalized = Path.TrimEnd('/');
            if (Normalized.Length == 0)
                return UfsConstants.RootIno;

            long Current = UfsConstants.RootIno;
            foreach (string Part in Normalized.Substring(1).Split('/'))
            {
                if (Part.Length == 0)
                    continue;

                var Inode = ReadInode(Current);
                if (!Inode.IsDirectory)
                    return 0;

                long Next = 0;
                foreach (var Rec in ReadDirRecords(Inode))
                {
                    if ((Rec.Name == ".") || (Rec.Name == ".."))
                        continue;
                    if (Rec.Name == Part)
                    {
                        Next = Rec.Ino;
                        break;
                    }
                }

                if (Next == 0)
                    return 0;

                Current = Next;
            }

            PathCache[Path] = Current;
            return Current;
        }

        // ------------------------------------------------------ IFilesystemReader

        public byte[] Read(string Path)
        {
            long Ino = Resolve(Path);
            if (Ino == 0)
                return null;

            var Inode = ReadInode(Ino);
            if (!Inode.IsRegular)
                return null;

            return ReadData(Inode);
        }

        public string ReadLink(string Path)
        {
            long Ino = Resolve(Path);
            if (Ino == 0)
                return null;

            var Inode = ReadInode(Ino);
            if (!Inode.IsSymlink)
                return null;

            byte[] Content = (Inode.Size < MaxSymlinkLen)
                ? (ReadFastSymlink(Inode) ?? Array.Empty<byte>())
                : ReadData(Inode);

            int Len = (int)Math.Min(Content.LongLength, Math.Max(Inode.Size, 0));
            return Encoding.UTF8.GetString(Content, 0, Len);
        }

        public DeviceInfo ReadDevice(string Path)
        {
            long Ino = Resolve(Path);
            if (Ino == 0)
                return null;

            var Inode = ReadInode(Ino);
            if (!Inode.IsCharacter && !Inode.IsBlock)
                return null;

            return DecodeDevice(Inode.Db[0]);
        }

        internal static DeviceInfo DecodeDevice(uint Rdev) =>
            new DeviceInfo((Rdev >> 8) & 0xFFFFFFu, Rdev & 0xFFu);

        public FilesystemEntry[] ReadDir(string Path)
        {
            long Ino = Resolve(Path);
            if (Ino == 0)
                return null;

            var Dir = ReadInode(Ino);
            if (!Dir.IsDirectory)
                return null;

            var Res = new List<FilesystemEntry>();
            var Seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var Rec in ReadDirRecords(Dir))
            {
                if ((Rec.Name == ".") || (Rec.Name == ".."))
                    continue;
                if (!Seen.Add(Rec.Name))
                    continue;

                var Inode = ReadInode(Rec.Ino);
                if (Inode.Mode == 0)
                {
                    IsComplete = false;
                    continue;
                }

                FilesystemItemType Type = Universal.Helper.FsHelper.GetFsNodeType(Inode.Mode);
                if (Type == FilesystemItemType.Unknown)
                {
                    IsComplete = false;
                    continue;
                }

                string ChildPath = (Path == "/") ? ("/" + Rec.Name) : (Path.TrimEnd('/') + "/" + Rec.Name);
                uint Size = (uint)Math.Min(Math.Max(Inode.Size, 0), (long)uint.MaxValue);

                Res.Add(new FilesystemEntry(Type, ChildPath, Inode.Uid, Inode.Gid,
                    Inode.Mode & 0xFFFu, Size));
            }

            return Res.ToArray();
        }

        // ------------------------------------------------------------- optional

        public bool TryGetRootFsItem(out uint User, out uint Group, out uint Mode)
        {
            var Inode = ReadInode(UfsConstants.RootIno);
            if (Inode.Mode == 0)
            {
                User = 0;
                Group = 0;
                Mode = 0;
                return false;
            }

            User = Inode.Uid;
            Group = Inode.Gid;
            Mode = Inode.Mode & 0xFFFu;
            return true;
        }

        public string GetDirectoryIdentity(string Path)
        {
            long Ino = Resolve(Path);
            return (Ino == 0) ? null : ("ufs:" + Ino.ToString());
        }

        // ------------------------------------------------------------- primitives

        internal static ushort ReadU16(byte[] Raw, int Offset) =>
            (ushort)(Raw[Offset] | (Raw[Offset + 1] << 8));

        internal static short ReadI16(byte[] Raw, int Offset) =>
            (short)(Raw[Offset] | (Raw[Offset + 1] << 8));

        internal static uint ReadU32(byte[] Raw, int Offset) =>
            (uint)(Raw[Offset] | (Raw[Offset + 1] << 8) | (Raw[Offset + 2] << 16) | (Raw[Offset + 3] << 24));

        internal static ulong ReadU64(byte[] Raw, int Offset) =>
            (ulong)ReadU32(Raw, Offset) | ((ulong)ReadU32(Raw, Offset + 4) << 32);

        internal static string ReadCString(byte[] Raw, int Offset, int Max)
        {
            int Len = 0;
            while ((Len < Max) && (Offset + Len < Raw.Length) && (Raw[Offset + Len] != 0))
                Len++;

            return Encoding.UTF8.GetString(Raw, Offset, Len);
        }
    }

    internal static class UfsConstants
    {
        public const uint MagicUfs1 = 0x011954;
        public const uint MagicUfs2 = 0x19540119;
        public const uint CgMagic = 0x090255;

        public const long RootIno = 2;
    }
}
