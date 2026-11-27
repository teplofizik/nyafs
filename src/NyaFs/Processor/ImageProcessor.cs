using NyaFs.ImageFormat.Elements.Dtb;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.ImageFormat.Elements.Kernel;
using NyaFs.ImageFormat.Plugins.Base;
using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.Processor
{
    public class ImageProcessor
    {
        public string ActivePath = "/";

        /// <summary>
        /// Session images blob
        /// </summary>
        ImageFormat.BaseImageBlob Blob = new ImageFormat.BaseImageBlob();

        /// <summary>
        /// Session variable scope
        /// </summary>
        public Scripting.Variables.VariableScope Scope = new Scripting.Variables.VariableScope();

        /// <summary>
        /// Session plugins
        /// </summary>
        public Scripting.ScriptPlugins Plugins = new Scripting.ScriptPlugins();

        /// <summary>
        /// Session parser
        /// </summary>
        public Scripting.ScriptParser Parser;

        public ImageProcessor(Scripting.ScriptParser Parser, string[] PluginsDirs, bool LoadAll = false)
        {
            this.Parser = Parser;
            Plugins.KeyStore = KeyStore;
            LoadInternalPlugins();

            // Publish the session registry only once the built-in plugins are registered:
            // an empty ambient registry would make legacy static detection fail.
            ImageFormat.Plugins.PluginHost.SetCurrent(Plugins);

            var Loaded = new HashSet<string>();
            foreach (string Dir in PluginsDirs)
            {
                if (string.IsNullOrEmpty(Dir))
                    continue;

                string Full;
                try { Full = System.IO.Path.GetFullPath(Dir); } catch { continue; }

                if (!Loaded.Add(Full))
                    continue;

                if (System.IO.Directory.Exists(Full))
                {
                    LoadPlugins(Full);

                    if (!LoadAll)
                        break;
                }
            }
        }

        public ImageProcessor(Scripting.ScriptParser Parser) : this(Parser, new string[] { "plugins" })
        {

        }

        public void SetFs(LinuxFilesystem Fs)
        {
            if (ActiveNode != null)
                ActiveNode.Fs = Fs;
            Blob.SetFilesystem(0, Fs);
        }

        public void SetKernel(LinuxKernel Kernel)
        {
            if (ActiveNode != null)
                ActiveNode.Kernel = Kernel;
            Blob.SetKernel(0, Kernel);
        }

        public void SetDeviceTree(DeviceTree Dtb)
        {
            if (ActiveNode != null)
                ActiveNode.Dtb = Dtb;
            Blob.SetDevTree(0, Dtb);
        }

        public void Reset()
        {
            Blob = new ImageFormat.BaseImageBlob();
            ActiveNode = null;
        }

        /// <summary>
        /// Does the plan node carry the given kind? Used to pick a sensible default
        /// element per kind (first filesystem/kernel/devtree) when no node is selected.
        /// </summary>
        private static bool HasElement(ImageFormat.ImageBuildNode Node, ImageFormat.ImageKind Kind)
        {
            if (Node == null)
                return false;

            switch (Kind)
            {
                case ImageFormat.ImageKind.Filesystem: return Node.Fs != null;
                case ImageFormat.ImageKind.Kernel: return Node.Kernel != null;
                case ImageFormat.ImageKind.Devtree: return Node.Dtb != null;
                default: return false;
            }
        }

        private static ImageFormat.ImageBuildNode FindFirstElement(ImageFormat.ImageBuildNode Node, ImageFormat.ImageKind Kind)
        {
            if (Node == null)
                return null;

            if ((Node.Kind == Kind) && HasElement(Node, Kind))
                return Node;

            foreach (var Child in Node.Children)
            {
                var Res = FindFirstElement(Child, Kind);
                if (Res != null)
                    return Res;
            }

            return null;
        }

        private object GetBlobElement(ImageFormat.ImageKind Kind)
        {
            switch (Kind)
            {
                case ImageFormat.ImageKind.Filesystem: return Blob.GetFilesystem(0);
                case ImageFormat.ImageKind.Kernel: return Blob.GetKernel(0);
                case ImageFormat.ImageKind.Devtree: return Blob.GetDevTree(0);
                default: return null;
            }
        }

        private static object GetNodeElement(ImageFormat.ImageBuildNode Node, ImageFormat.ImageKind Kind)
        {
            switch (Kind)
            {
                case ImageFormat.ImageKind.Filesystem: return Node.Fs;
                case ImageFormat.ImageKind.Kernel: return Node.Kernel;
                case ImageFormat.ImageKind.Devtree: return Node.Dtb;
                default: return null;
            }
        }

        private static ImageFormat.ImageBuildNode FindElementNode(ImageFormat.ImageBuildNode Node, ImageFormat.ImageKind Kind, object Element)
        {
            if ((Node == null) || (Element == null))
                return null;

            if ((Node.Kind == Kind) && ReferenceEquals(GetNodeElement(Node, Kind), Element))
                return Node;

            foreach (var Child in Node.Children)
            {
                var Res = FindElementNode(Child, Kind, Element);
                if (Res != null)
                    return Res;
            }

            return null;
        }

        public LinuxKernel GetKernel(bool CreateIfNotExists = false)
        {
            var Res = ActiveNode?.Kernel ?? Blob.GetKernel(0);
            if (Res == null)
                Res = FindFirstElement(Blob.BuildPlan?.Root, ImageFormat.ImageKind.Kernel)?.Kernel;

            if ((Res == null) && CreateIfNotExists)
            {
                Res = new LinuxKernel();
                if (ActiveNode != null)
                    ActiveNode.Kernel = Res;
                Blob.SetKernel(0, Res);
            }

            return Res;
        }

        public LinuxFilesystem GetFs(bool CreateIfNotExists = false)
        {
            var Res = ActiveNode?.Fs ?? Blob.GetFilesystem(0);
            if (Res == null)
                Res = FindFirstElement(Blob.BuildPlan?.Root, ImageFormat.ImageKind.Filesystem)?.Fs;

            if ((Res == null) && CreateIfNotExists)
            {
                Res = new LinuxFilesystem();
                if (ActiveNode != null)
                    ActiveNode.Fs = Res;
                Blob.SetFilesystem(0, Res);
            }

            return Res;
        }

        public DeviceTree GetDevTree(bool CreateIfNotExists = false)
        {
            var Res = ActiveNode?.Dtb ?? Blob.GetDevTree(0);
            if (Res == null)
                Res = FindFirstElement(Blob.BuildPlan?.Root, ImageFormat.ImageKind.Devtree)?.Dtb;

            if((Res == null) && CreateIfNotExists)
            {
                Res = new DeviceTree();
                if (ActiveNode != null)
                    ActiveNode.Dtb = Res;
                Blob.SetDevTree(0, Res);
            }

            return Res;
        }

        public ImageFormat.BaseImageBlob GetBlob() => Blob;

        private Keys.IKeyStore KeyStoreValue = new Keys.FileKeyStore();

        /// <summary>User/profile key store shared by security-aware plugins.</summary>
        public Keys.IKeyStore KeyStore
        {
            get => KeyStoreValue;
            set
            {
                KeyStoreValue = value ?? new Keys.FileKeyStore();
                if (Plugins != null)
                    Plugins.KeyStore = KeyStoreValue;
            }
        }

        /// <summary>Currently selected plan node for use/import and editing.</summary>
        public ImageFormat.ImageBuildNode ActiveNode { get; set; }

        public bool IsFsLoaded => Blob.IsProvidedFs;

        public void Process(Scripting.Script Script)
        {
            foreach(var S in Script.Steps)
            {
                if (S.CheckCondition(this))
                {
                    var Step = S.GetPreprocessed(Scope);
                    if (Step == null)
                        continue;

                    var Res = Step.Exec(this);
                    var MutatesFilesystem = IsFilesystemCommand(Step.Name) || Step.MutatesFilesystem;

                    if ((Res.Status != ScriptStepStatus.Error) && (MutatesFilesystem || IsMutating(Step.Name)))
                    {
                        if (MutatesFilesystem)
                            MarkDirty(ImageFormat.ImageKind.Filesystem);
                        else
                            MarkDirty();
                    }

                    WriteLogLine(S, Res);
                }
            }
        }

        public void MarkDirty()
        {
            if (Blob.BuildPlan != null)
                Blob.BuildPlan.MarkAllDirty();
        }

        public void MarkDirty(ImageFormat.ImageKind Kind)
        {
            if (Blob.BuildPlan == null)
                return;

            // A selected element of this kind wins. Otherwise mark the plan node that
            // currently backs the blob element (the primary/default), so editing without
            // an explicit `use` updates exactly that branch.
            if ((ActiveNode != null) && HasElement(ActiveNode, Kind) && Blob.BuildPlan.MarkDirty(ActiveNode.Path))
                return;

            var Primary = FindElementNode(Blob.BuildPlan.Root, Kind, GetBlobElement(Kind));
            if ((Primary != null) && Blob.BuildPlan.MarkDirty(Primary.Path))
                return;

            // No element of this kind is bound to the blob: keep the legacy behaviour.
            Blob.BuildPlan.MarkDirty(Kind);
        }

        private static bool IsFilesystemCommand(string Name)
        {
            switch (Name)
            {
                case "dir":
                case "file":
                case "slink":
                case "block":
                case "char":
                case "fifo":
                case "sock":
                case "rm":
                case "chmod":
                case "chown":
                case "chgrp":
                case "xattr":
                case "mkfs":
                case "pkg":
                case "user":
                case "group":
                case "useradd":
                case "usermod":
                case "userdel":
                case "groupadd":
                case "groupdel":
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsMutating(string Name)
        {
            switch (Name)
            {
                case "dir":
                case "file":
                case "slink":
                case "block":
                case "char":
                case "fifo":
                case "sock":
                case "rm":
                case "chmod":
                case "chown":
                case "chgrp":
                case "xattr":
                case "mkfs":
                case "pkg":
                case "set":
                case "user":
                case "group":
                case "useradd":
                case "usermod":
                case "userdel":
                case "groupadd":
                case "groupdel":
                    return true;
                default:
                    return false;
            }
        }

        private void WriteLogLine(Scripting.ScriptStep Step, Scripting.ScriptStepResult Res)
        {
            if (Res.Text != null)
            {
                switch (Res.Status)
                {
                    case ScriptStepStatus.Error: Log.Error(0, $"{Step.Name} [{Step.ScriptName}:{Step.ScriptLine}]: {Res.Text}"); break;
                    case ScriptStepStatus.Ok: Log.Ok(0, $"{Step.Name}: {Res.Text}"); break;
                    case ScriptStepStatus.Warning: Log.Warning(0, $"{Step.Name} [{Step.ScriptName}:{Step.ScriptLine}]: {Res.Text}"); break;
                }
            }
        }

        private void ProcessPluginList(NyaPlugin[] PluginList)
        {
            foreach (var Plugin in PluginList)
            {
                if (Plugins.Load(Plugin))
                {
                    var CP = Plugin as Scripting.Plugins.CommandPlugin;
                    if (CP != null)
                    {
                        var Generators = CP.GetGenerators();

                        Parser.AddGenerators(Generators);
                    }
                }
            }
        }

        public void LoadInternalPlugins()
        {
            var PluginList = new List<NyaPlugin>();

            PluginList.AddRange(ImageFormat.Plugins.BuiltinPlugins.Images);
            PluginList.AddRange(ImageFormat.Plugins.BuiltinPlugins.Filesystems);
            PluginList.AddRange(ImageFormat.Plugins.BuiltinPlugins.Kernels);
            PluginList.AddRange(ImageFormat.Plugins.BuiltinPlugins.Dtbs);
            PluginList.AddRange(ImageFormat.Plugins.BuiltinPlugins.Compressors);
            PluginList.AddRange(ImageFormat.Plugins.BuiltinPlugins.Archives);

            ProcessPluginList(PluginList.ToArray());
        }

        public void LoadPlugins(string Path)
        {
            var Filenames = System.IO.Directory.GetFiles($"{Path}/", "*.dll");

            foreach (var F in Filenames)
            {
                try
                {
                    var PluginList = Plugins.LoadFromFile(F);
                    ProcessPluginList(PluginList);
                }
                catch (Exception E)
                {
                    Log.Error(0, $"Error on loading {F}: {E.Message}");
                }
            }
        }
    }
}
