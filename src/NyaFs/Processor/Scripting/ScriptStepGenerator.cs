using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.Processor.Scripting
{
    public class ScriptStepGenerator
    {
        public readonly string Name;
        private List<ScriptArgsConfig> Configs = new List<ScriptArgsConfig>();

        public ScriptStepGenerator(string Name)
        {
            this.Name = Name;
        }

        public IReadOnlyList<ScriptArgsConfig> GetConfigs() => Configs;

        protected void AddConfig(ScriptArgsConfig Config)
        {
            Configs.Add(Config);
        }

        public virtual ScriptStep Get(ScriptArgs Args)
        {
            throw new NotImplementedException("There is need to implement script step getter");
        }

        /// <summary>
        /// Command changes the loaded filesystem. Used to mark build-plan nodes dirty,
        /// so plugin commands do not have to be known by the core.
        /// </summary>
        public virtual bool MutatesFilesystem => false;

        public virtual int[] MaskedArgs => new int[] { };

        public ScriptArgs GetArgs(string[] Args)
        {
            foreach(var C in Configs)
            {
                if(C.Params == null)
                    return new ScriptArgs(C.Id, Args);

                if (CheckConfig(C, Args))
                {
                    if (!C.CheckArgs(Args))
                        return null;
                    else
                        return new ScriptArgs(C.Id, Args);
                }
            }

            return null;
        }

        private bool CheckConfig(ScriptArgsConfig Cfg, string[] Args)
        {
            return Cfg.IsMyConfig(Args);
        }
    }
}
