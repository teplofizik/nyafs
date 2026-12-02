using System;
using System.Collections.Generic;
using System.Text;
using NyaFs.Processor.Scripting.Helper;

namespace NyaFs.Processor.Scripting.Commands.Fs.Interactive
{
    class Ls : ScriptStepGenerator
    {
        public Ls() : base("ls")
        {
            AddConfig(new ScriptArgsConfig(0, new ScriptArgsParam[] { }));
            AddConfig(new ScriptArgsConfig(1, new ScriptArgsParam[] { new Params.StringScriptArgsParam("arg") }));
            AddConfig(new ScriptArgsConfig(2, new ScriptArgsParam[] {
                new Params.StringScriptArgsParam("a"),
                new Params.StringScriptArgsParam("b")
            }));
        }
        public override ScriptStep Get(ScriptArgs Args)
        {
            string Path = null;
            HashKind? Hash = null;
            string Error = null;

            foreach (var Arg in Args.RawArgs)
            {
                if (Arg == "--hash")
                {
                    Hash = HashKind.Sha256;
                }
                else if (Arg.StartsWith("--hash="))
                {
                    if (!HashHelper.TryParse(Arg.Substring("--hash=".Length), out var Kind))
                        Error = $"Unknown hash algorithm: {Arg.Substring("--hash=".Length)}";
                    else
                        Hash = Kind;
                }
                else if (Arg == "--sha256")
                    Hash = HashKind.Sha256;
                else if (Arg == "--sha1")
                    Hash = HashKind.Sha1;
                else if (Arg == "--md5")
                    Hash = HashKind.Md5;
                else if (Path == null)
                    Path = Arg;
            }

            return new LsScriptStep(Path, Hash, Error);
        }

        public class LsScriptStep : ScriptStep
        {
            string Path = null;
            HashKind? Hash = null;
            string Error = null;

            public LsScriptStep() : base("ls")
            {
            }

            public LsScriptStep(string Path) : base("ls")
            {
                this.Path = Path;
            }

            public LsScriptStep(string Path, HashKind? Hash, string Error = null) : base("ls")
            {
                this.Path = Path;
                this.Hash = Hash;
                this.Error = Error;
            }

            private Filesystem.Universal.Items.Dir GetTarget(ImageFormat.Elements.Fs.LinuxFilesystem Fs, string Active)
            {
                if (Path == null)
                {
                    try
                    {
                        return Fs.GetDirectory(Active);
                    }
                    catch(Exception)
                    {
                        return null;
                    }
                }
                else
                {
                    return Helper.FsHelper.GetItem(Fs, Active, Path) as Filesystem.Universal.Items.Dir;
                }
            }

            public override ScriptStepResult Exec(ImageProcessor Processor)
            {
                if (Error != null)
                    return new ScriptStepResult(ScriptStepStatus.Error, Error);

                var Fs = Processor.GetFs();
                if (Fs == null)
                    return new ScriptStepResult(ScriptStepStatus.Error, "Filesystem not loaded");
                else
                {
                    var Target = GetTarget(Fs, Processor.ActivePath);

                    if (Target == null)
                        return new ScriptStepResult(ScriptStepStatus.Error, "Target directory is not found!");

                    foreach (var I in Target.Items)
                    {
                        var Line = FormatItem(I, Fs);

                        if (Hash.HasValue)
                        {
                            var Value = HashItem(I, Hash.Value);
                            if (Value != null)
                                Line += $"  {HashHelper.Name(Hash.Value)}={Value}";
                        }

                        Log.Write(0, Line);
                    }

                    return new ScriptStepResult(ScriptStepStatus.Ok, null);
                }
            }

            private static string HashItem(Filesystem.Universal.FilesystemItem Item, HashKind Kind)
            {
                if (Item is Filesystem.Universal.Items.File FileItem)
                    return HashHelper.HashBytes(FileItem.Content ?? Array.Empty<byte>(), Kind);

                if (Item is Filesystem.Universal.Items.SymLink Link)
                    return HashHelper.HashBytes(Encoding.UTF8.GetBytes(Link.Target ?? ""), Kind);

                return null;
            }

            private string FormatItem(Filesystem.Universal.FilesystemItem Item, NyaFs.ImageFormat.Elements.Fs.LinuxFilesystem Fs)
            {
                var Mode = $"{GetItemType(Item)}{ConvertModeToString(Item.Mode)}";
                var User = (Fs.Identities.GetUserName(Item.User) ?? Item.User.ToString()).PadLeft(8);
                var Group = (Fs.Identities.GetGroupName(Item.Group) ?? Item.Group.ToString()).PadLeft(8);

                var Size = $"{Item.Size}".PadLeft(12);

                var Name = (Item.ItemType == Filesystem.Universal.Types.FilesystemItemType.SymLink) ? $"{Item.ShortFilename} -> {(Item as Filesystem.Universal.Items.SymLink).Target}" : Item.ShortFilename;

                return $"{Mode} {User} {Group} {Size} {Name}";
            }

            private string GetItemType(Filesystem.Universal.FilesystemItem Item)
            {
                switch(Item.ItemType)
                {
                    case Filesystem.Universal.Types.FilesystemItemType.File: return "-";
                    case Filesystem.Universal.Types.FilesystemItemType.Directory: return "d";
                    case Filesystem.Universal.Types.FilesystemItemType.SymLink: return "l";
                    case Filesystem.Universal.Types.FilesystemItemType.Character: return "c";
                    case Filesystem.Universal.Types.FilesystemItemType.Block: return "b";
                    case Filesystem.Universal.Types.FilesystemItemType.Fifo: return "f";
                    case Filesystem.Universal.Types.FilesystemItemType.Socket: return "s";
                    default: return "?";
                }
            }
            public static string ConvertModeToString(UInt32 Mode)
            {
                var Res = "";
                for (int i = 0; i < 3; i++)
                {
                    UInt32 Part = (Mode >> (2 - i) * 3) & 0x7;

                    Res += ((Part & 0x04) != 0) ? "r" : "-";
                    Res += ((Part & 0x02) != 0) ? "w" : "-";
                    Res += ((Part & 0x01) != 0) ? ((((Mode >> 9 >> (2 - i)) & 0x1) != 1) ? "x" : "s") : "-";
                }
                return Res;
            }
        }
    }
}
