using System;
using System.Text;

namespace NyaFs.Processor.Scripting.Commands
{
    /// <summary>
    /// Inspect the loaded kernel payload: version banner, vermagic, notable
    /// configuration features and the embedded .config itself.
    /// </summary>
    public class KernelCmd : ScriptStepGenerator
    {
        public KernelCmd() : base("kernel")
        {
            AddConfig(new ScriptArgsConfig(0, Array.Empty<ScriptArgsParam>()));
            AddConfig(new ScriptArgsConfig(1, new ScriptArgsParam[]
            {
                new Params.EnumScriptArgsParam("subcommand", new[] { "info", "features" })
            }));
            AddConfig(new ScriptArgsConfig(2, new ScriptArgsParam[]
            {
                new Params.EnumScriptArgsParam("subcommand", new[] { "config", "initramfs" }),
                new Params.LocalPathScriptArgsParam()
            }));
        }

        public override ScriptStep Get(ScriptArgs Args)
        {
            switch (Args.ArgConfig)
            {
                case 0: return new KernelScriptStep("info", null);
                case 1: return new KernelScriptStep(Args.RawArgs[0], null);
                default: return new KernelScriptStep(Args.RawArgs[0], Args.RawArgs[1]);
            }
        }

        public class KernelScriptStep : ScriptStep
        {
            private readonly string Subcommand;
            private readonly string Path;

            public KernelScriptStep(string Subcommand, string Path) : base("kernel")
            {
                this.Subcommand = Subcommand;
                this.Path = Path;
            }

            public override ScriptStepResult Exec(ImageProcessor Processor)
            {
                var Kernel = Processor.GetKernel();
                if ((Kernel == null) || !Kernel.Loaded)
                    return new ScriptStepResult(ScriptStepStatus.Error, "Kernel is not loaded!");

                switch (Subcommand)
                {
                    case "info":
                        ImageFormat.Helper.LogHelper.KernelInfo(Kernel);
                        return new ScriptStepResult(ScriptStepStatus.Ok, null);

                    case "features":
                        ImageFormat.Helper.LogHelper.KernelFeatures(Kernel);
                        return new ScriptStepResult(ScriptStepStatus.Ok, null);

                    case "config":
                        {
                            var Details = Kernel.Details;
                            if ((Details == null) || !Details.HasConfig)
                                return new ScriptStepResult(ScriptStepStatus.Error,
                                    "Kernel has no embedded config (CONFIG_IKCONFIG is disabled).");

                            System.IO.File.WriteAllText(Path, Details.Config, new UTF8Encoding(false));
                            return new ScriptStepResult(ScriptStepStatus.Ok,
                                $"Kernel config is stored to file {Path}.");
                        }

                    case "initramfs":
                        {
                            var Details = Kernel.Details;
                            if ((Details == null) || !Details.HasInitramfs)
                                return new ScriptStepResult(ScriptStepStatus.Error,
                                    "Kernel has no embedded initramfs.");

                            System.IO.File.WriteAllBytes(Path, Details.Initramfs);
                            return new ScriptStepResult(ScriptStepStatus.Ok,
                                $"Kernel initramfs is stored to file {Path} ({Details.InitramfsFiles} files, {Details.InitramfsCompression}).");
                        }

                    default:
                        return new ScriptStepResult(ScriptStepStatus.Error, $"Unknown kernel subcommand: {Subcommand}");
                }
            }
        }
    }
}
