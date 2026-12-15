using System;
using System.Collections.Generic;
using System.Text;

namespace NyaFs.ImageFormat.Helper
{
    public static class LogHelper
    {
        public static void KernelInfo(Elements.Kernel.LinuxKernel Kernel)
        {
            Log.Ok(1, "Kernel:");
            Log.Write(1, $"  Operating System: {FitHelper.GetOperatingSystem(Kernel.Info.OperatingSystem)}");
            Log.Write(1, $"      Architecture: {FitHelper.GetCPUArchitecture(Kernel.Info.Architecture)}");
            Log.Write(1, $"       Compression: {FitHelper.GetCompression(Kernel.Info.Compression)}");
            Log.Write(1, $"              Type: {FitHelper.GetType(Kernel.Info.Type)}");
            if (!String.IsNullOrEmpty(Kernel.Info.Name))
                Log.Write(1, $"              Name: {Kernel.Info.Name}");
            Log.Write(1, $"      Load address: {Kernel.Info.DataLoadAddress:x08}");
            Log.Write(1, $"     Entry address: {Kernel.Info.EntryPointAddress:x08}");

            var Details = Kernel.Details;
            if (Details != null)
            {
                if (Details.HasVersion)
                    Log.Write(1, $"     Linux version: {Details.Version}");
                if (!String.IsNullOrEmpty(Details.Build))
                    Log.Write(1, $"             Build: {Details.Build}");
                if (!String.IsNullOrEmpty(Details.VerMagic))
                    Log.Write(1, $"          Vermagic: {Details.VerMagic}");
                if (!String.IsNullOrEmpty(Details.CommandLine))
                    Log.Write(1, $"      Command line: {Details.CommandLine}");
                if (Details.HasConfig)
                    Log.Write(1, $"     Kernel config: available ({Details.ConfigLineCount} lines)");
                if (Details.Features.Count > 0)
                    Log.Write(1, $"          Features: {String.Join(", ", Details.Features)}");
                if (Details.HasInitramfs)
                    Log.Write(1, $"         Initramfs: cpio, {Details.InitramfsFiles} files, {Details.InitramfsSize} bytes, {Details.InitramfsCompression} @{Details.InitramfsOffset:x}");
            }
        }

        public static void KernelFeatures(Elements.Kernel.LinuxKernel Kernel)
        {
            var Details = Kernel.Details;
            if ((Details == null) || !Details.HasConfig)
            {
                Log.Warning(1, "Kernel has no embedded config (CONFIG_IKCONFIG is disabled).");
                return;
            }

            Log.Ok(1, "Kernel features:");
            foreach (var Option in Elements.Kernel.KernelDetails.NotableOptions)
            {
                string Value;
                if (Details.ConfigValues.TryGetValue(Option, out Value))
                    Log.Write(1, $"  {Option}={Value}");
            }

            if (Details.Features.Count > 0)
                Log.Write(1, $"  summary: {String.Join(", ", Details.Features)}");

            if (!String.IsNullOrEmpty(Details.CommandLine))
                Log.Write(1, $"  command-line: {Details.CommandLine}");
        }

        public static void RamfsInfo(Elements.Fs.LinuxFilesystem Fs)
        {
            string FsType = String.IsNullOrEmpty(Fs.FilesystemFormat) ? FitHelper.GetFilesystemType(Fs.FilesystemType) : Fs.FilesystemFormat;
            Log.Ok(1, "Filesystem:");
            Log.Write(1, $"    Operating System: {FitHelper.GetOperatingSystem(Fs.Info.OperatingSystem)}");
            Log.Write(1, $"        Architecture: {FitHelper.GetCPUArchitecture(Fs.Info.Architecture)}");
            Log.Write(1, $"         Compression: {FitHelper.GetCompression(Fs.Info.Compression)}");
            Log.Write(1, $"                Type: {FitHelper.GetType(Fs.Info.Type)}");
            Log.Write(1, $"          Filesystem: {FsType}");
            if (Fs.FilesystemType == Types.FsType.SquashFs)
                Log.Write(1, $"Squashfs compression: {FitHelper.GetCompression(Fs.SquashFsCompression)}");
            
            Log.Write(1, $"        Content size: {Fs.GetContentSize()}");
        }

        public static void DevtreeInfo(Elements.Dtb.DeviceTree Dtb)
        {
            Log.Ok(1, "Device tree:");
            Log.Write(1, $"      Architecture: {FitHelper.GetCPUArchitecture(Dtb.Info.Architecture)}");
            Log.Write(1, $"       Compression: {FitHelper.GetCompression(Dtb.Info.Compression)}");
            Log.Write(1, $"              Type: {FitHelper.GetType(Dtb.Info.Type)}");
        }
    }
}
