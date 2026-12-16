using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.Processor.Scripting
{
    public class ScriptBase
    {
        private List<ScriptStepGenerator> Commands = new List<ScriptStepGenerator>();

        public void Add(ScriptStepGenerator G)
        {
            // check for duplicates
            if(GetGenerator(G.Name) == null)
                Commands.Add(G);
        }

        public ScriptStepGenerator[] GetGenerators() => Commands.ToArray();

        public ScriptStepGenerator GetGenerator(string Name)
        {
            foreach (var G in Commands)
            {
                if (G.Name == Name)
                    return G;
            }

            return null;
        }
    }

    public class ScriptBaseAll : ScriptBase
    {
        public ScriptBaseAll()
        {
            Add(new Commands.Help());
            Add(new Commands.Include());
            Add(new Commands.Echo());

            Add(new Commands.Load());
            Add(new Commands.Archive());
            Add(new Commands.LoadP());
            Add(new Commands.LoadSub());
            Add(new Commands.Use());
            Add(new Commands.Drop());
            Add(new Commands.Import());
            Add(new Commands.Extract());
            Add(new Commands.Store());
            Add(new Commands.StoreScript());
            Add(new Commands.Set());
            Add(new Commands.Pkg());
            Add(new Commands.Export());
            Add(new Commands.Hash());
            Add(new Commands.Remove());
            Add(new Commands.Info());
            Add(new Commands.KernelCmd());
            Add(new Commands.Inspect());
            Add(new Commands.Fdt());
        Add(new Commands.MkImage());
        Add(new Commands.Layout());
        Add(new Commands.Build());
        Add(new Commands.Disk());
            Add(new Commands.Keys());
            Add(new Commands.Reset());
            Add(new Commands.Var());
            Add(new Commands.Service()); 
#if !NETSTANDARD2_0
            Add(new Commands.SystemCmd());
#endif
            Add(new Commands.LoadPlugin());

            Add(new Commands.Fs.Dir());
            Add(new Commands.Fs.File());
            Add(new Commands.Fs.SLink());
            Add(new Commands.Fs.Block());
            Add(new Commands.Fs.Char());
            Add(new Commands.Fs.Fifo());
            Add(new Commands.Fs.Sock());
            Add(new Commands.Fs.Rm());
            Add(new Commands.Fs.Chmod());
            Add(new Commands.Fs.Chown());
            Add(new Commands.Fs.Chgrp());
            Add(new Commands.User());
            Add(new Commands.Group());
            Add(new Commands.Fs.Xattr());
            Add(new Commands.Fs.Mkfs());
            Add(new Commands.Fs.Interactive.Ls());

            Add(new Commands.Remote.RemoteGet());
            Add(new Commands.Remote.RemotePut());
            Add(new Commands.Remote.RemoteAuthCommand());

            // mknod
            // mkfifo
            // mkblk
            // mksock 
        }
    }

    public class ScriptBaseInteractive : ScriptBaseAll
    {
        public ScriptBaseInteractive()
        {
            // ls {path}
            Add(new Commands.Fs.Interactive.Ls());
            // pwd
            Add(new Commands.Fs.Interactive.Pwd());
            // cd {path}
            Add(new Commands.Fs.Interactive.Cd());
            // export {path} {localfilename}
            // import {path} {localfilename}
        }
    }

}
