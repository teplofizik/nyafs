using System;
using System.Collections.Generic;
using System.IO;
using NyaFs.Processor.Scripting.Configs;

namespace NyaFs.Processor.Scripting.Commands
{
    /// <summary>
    /// remove [-f] {path} [{path} ...] - delete local files or directories.
    ///
    /// This is the host-side counterpart of the filesystem <c>rm</c> command
    /// (which removes entries from the loaded image).  With <c>-f</c> missing
    /// paths are ignored.
    /// </summary>
    public class Remove : ScriptStepGenerator
    {
        public Remove() : base("remove")
        {
            AddConfig(new ScriptArgsConfig(0, new ScriptArgsParam[] {
                new Params.LocalPathScriptArgsParam()
            }));
            AddConfig(new AnyConfig(1));
        }

        public override ScriptStep Get(ScriptArgs Args) => new RemoveScriptStep(Args.RawArgs);

        public class RemoveScriptStep : ScriptStep
        {
            private readonly string[] Args;

            public RemoveScriptStep(string[] Args) : base("remove")
            {
                this.Args = Args;
            }

            public override ScriptStepResult Exec(ImageProcessor Processor)
            {
                var Force = false;
                var Removed = 0;
                var Errors = new List<string>();

                foreach (var Arg in Args)
                {
                    if ((Arg == "-f") || (Arg == "--force"))
                    {
                        Force = true;
                        continue;
                    }

                    if (String.IsNullOrWhiteSpace(Arg))
                        continue;

                    try
                    {
                        var Full = Path.GetFullPath(Arg);
                        var Root = Path.GetPathRoot(Full);

                        if (String.Equals(Full.TrimEnd('\\', '/'), Root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                        {
                            Errors.Add($"{Arg}: refusing to remove a filesystem root");
                            continue;
                        }

                        if (File.Exists(Full))
                        {
                            File.Delete(Full);
                            Removed++;
                        }
                        else if (Directory.Exists(Full))
                        {
                            Directory.Delete(Full, true);
                            Removed++;
                        }
                        else if (!Force)
                        {
                            Errors.Add($"{Arg}: not found");
                        }
                    }
                    catch (Exception Ex)
                    {
                        Errors.Add($"{Arg}: {Ex.Message}");
                    }
                }

                if (Errors.Count > 0)
                    return new ScriptStepResult(ScriptStepStatus.Error, String.Join("; ", Errors));

                return new ScriptStepResult(ScriptStepStatus.Ok, $"{Removed} removed.");
            }
        }
    }
}
