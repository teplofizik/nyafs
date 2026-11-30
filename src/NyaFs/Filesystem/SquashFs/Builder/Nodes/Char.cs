using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.Filesystem.SquashFs.Builder.Nodes
{
    class Char : Node
    {
        public uint Major;
        public uint Minor;

        public Char(string Path, uint User, uint Group, uint Mode, uint Major, uint Minor, bool BigEndian = false) : base(Types.SqInodeType.BasicCharDevice, Path, User, Group, Mode, BigEndian)
        {
            this.Major = Major;
            this.Minor = Minor;
        }
        public override Types.SqInode GetINode() => new Types.Nodes.BasicDevice(Types.SqInodeType.BasicCharDevice, Mode, UId, GId, Major, Minor, XAttrIndex, BigEndian);
    }
}
