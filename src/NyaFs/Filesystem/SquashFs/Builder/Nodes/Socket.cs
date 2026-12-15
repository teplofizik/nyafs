using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.Filesystem.SquashFs.Builder.Nodes
{
    class Socket : Node
    {
        public Socket(string Path, uint User, uint Group, uint Mode, bool BigEndian = false) : base(Types.SqInodeType.BasicSocket, Path, User, Group, Mode, BigEndian)
        {

        }

        public override Types.SqInode GetINode() => new Types.Nodes.BasicIPC(Types.SqInodeType.BasicSocket, Mode, UId, GId, 1, XAttrIndex, BigEndian);
    }
}
