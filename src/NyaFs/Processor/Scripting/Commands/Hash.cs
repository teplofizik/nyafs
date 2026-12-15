using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NyaFs.Filesystem.Universal;
using NyaFs.ImageFormat.Elements.Fs;
using NyaFs.Processor.Scripting.Helper;
using FsFile = NyaFs.Filesystem.Universal.Items.File;
using FsDir = NyaFs.Filesystem.Universal.Items.Dir;
using FsSymLink = NyaFs.Filesystem.Universal.Items.SymLink;

namespace NyaFs.Processor.Scripting.Commands
{
    /// <summary>
    /// hash {path} [algorithm]          - hash a local file or directory tree
    /// hash fs {path} [algorithm]       - hash a file/directory inside the loaded filesystem
    /// hash verify {manifest}           - verify local files against a sha256sum-style manifest
    /// hash fs verify {manifest}        - verify files inside the loaded filesystem
    ///
    /// Algorithms: sha256 (default), sha1, md5.  Directory hashing emits one
    /// "&lt;hex&gt;  &lt;path&gt;" line per regular file (sorted), compatible with
    /// sha256sum-style manifests.
    /// </summary>
    public class Hash : ScriptStepGenerator
    {
        public Hash() : base("hash")
        {
            AddConfig(new ScriptArgsConfig(1, new ScriptArgsParam[] {
                new Params.StringScriptArgsParam("path")
            }));

            AddConfig(new ScriptArgsConfig(2, new ScriptArgsParam[] {
                new Params.StringScriptArgsParam("path"),
                new Params.StringScriptArgsParam("arg")
            }));

            AddConfig(new ScriptArgsConfig(3, new ScriptArgsParam[] {
                new Params.StringScriptArgsParam("a"),
                new Params.StringScriptArgsParam("b"),
                new Params.StringScriptArgsParam("c")
            }));
        }

        public override ScriptStep Get(ScriptArgs Args)
        {
            var A = Args.RawArgs;

            if ((A.Length >= 2) && (A[0] == "fs"))
            {
                if ((A.Length >= 3) && (A[1] == "verify"))
                    return new HashScriptStep(HashMode.FsVerify, A[2], "sha256");

                return new HashScriptStep(HashMode.Fs, A[1], (A.Length >= 3) ? A[2] : "sha256");
            }

            if ((A.Length >= 2) && (A[0] == "verify"))
                return new HashScriptStep(HashMode.Verify, A[1], "sha256");

            return new HashScriptStep(HashMode.Local, A[0], (A.Length >= 2) ? A[1] : "sha256");
        }

        public enum HashMode { Local, Fs, Verify, FsVerify }

        public class HashScriptStep : ScriptStep
        {
            private readonly HashMode Mode;
            private readonly string Path;
            private readonly string AlgorithmName;

            public HashScriptStep(HashMode Mode, string Path, string AlgorithmName) : base("hash")
            {
                this.Mode = Mode;
                this.Path = Path;
                this.AlgorithmName = AlgorithmName;
            }

            public override ScriptStepResult Exec(ImageProcessor Processor)
            {
                if (!HashHelper.TryParse(AlgorithmName, out var Alg))
                    return new ScriptStepResult(ScriptStepStatus.Error, $"Unknown hash algorithm: {AlgorithmName}!");

                switch (Mode)
                {
                    case HashMode.Local:
                        return HashLocal(Alg);

                    case HashMode.Fs:
                        return HashFs(Processor, Alg);

                    case HashMode.Verify:
                        return VerifyLocal(Alg);

                    case HashMode.FsVerify:
                        return VerifyFs(Processor, Alg);
                }

                return new ScriptStepResult(ScriptStepStatus.Error, "Invalid hash mode!");
            }

            private ScriptStepResult HashLocal(HashKind Alg)
            {
                if (File.Exists(Path))
                {
                    try
                    {
                        Log.Write(0, HashHelper.HashFile(Path, Alg) + "  " + Path);
                        return new ScriptStepResult(ScriptStepStatus.Ok, null);
                    }
                    catch (Exception Ex)
                    {
                        return new ScriptStepResult(ScriptStepStatus.Error, $"Could not hash {Path}: {Ex.Message}");
                    }
                }

                if (Directory.Exists(Path))
                {
                    var Lines = new List<string>();
                    try
                    {
                        HashLocalDir(Path, Path, Alg, Lines);
                    }
                    catch (Exception Ex)
                    {
                        return new ScriptStepResult(ScriptStepStatus.Error, $"Could not hash {Path}: {Ex.Message}");
                    }

                    if (Lines.Count == 0)
                        return new ScriptStepResult(ScriptStepStatus.Error, $"No regular files in {Path}!");

                    foreach (var Line in Lines)
                        Log.Write(0, Line);

                    return new ScriptStepResult(ScriptStepStatus.Ok, $"{Lines.Count} files hashed.");
                }

                return new ScriptStepResult(ScriptStepStatus.Error, $"{Path} not found!");
            }

            private ScriptStepResult HashFs(ImageProcessor Processor, HashKind Alg)
            {
                var Fs = Processor.GetFs();
                if ((Fs == null) || (Fs.Loaded == false))
                    return new ScriptStepResult(ScriptStepStatus.Error, "Filesystem is not loaded");

                var TargetPath = ResolveFsPath(Processor, Path);
                var Item = GetFsItem(Fs, TargetPath);
                if (Item == null)
                    return new ScriptStepResult(ScriptStepStatus.Error, $"Filesystem path not found: {TargetPath}");

                var Lines = new List<string>();
                var Ok = HashFsItem(Fs, Item, NormalizeFsPath(TargetPath), Alg, Lines);
                if (!Ok || (Lines.Count == 0))
                    return new ScriptStepResult(ScriptStepStatus.Error, $"No regular files to hash at {TargetPath}!");

                foreach (var Line in Lines)
                    Log.Write(0, Line);

                return new ScriptStepResult(ScriptStepStatus.Ok, $"{Lines.Count} files hashed.");
            }

            private ScriptStepResult VerifyLocal(HashKind DefaultAlg)
            {
                if (!File.Exists(Path))
                    return new ScriptStepResult(ScriptStepStatus.Error, $"Manifest not found: {Path}!");

                var BaseDir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path));
                var OkCount = 0;
                var FailCount = 0;
                var MissingCount = 0;

                foreach (var Entry in ReadManifest(Path))
                {
                    var FilePath = System.IO.Path.IsPathRooted(Entry.Path)
                        ? Entry.Path
                        : System.IO.Path.Combine(BaseDir, Entry.Path);

                    if (!File.Exists(FilePath))
                    {
                        MissingCount++;
                        Log.Write(0, $"{Entry.Path}: MISSING");
                        continue;
                    }

                    try
                    {
                        var Alg = (Entry.Algorithm != null) ? Entry.Algorithm.Value : DefaultAlg;
                        var Actual = HashHelper.HashFile(FilePath, Alg);
                        if (string.Equals(Actual, Entry.Hash, StringComparison.OrdinalIgnoreCase))
                        {
                            OkCount++;
                            Log.Write(0, $"{Entry.Path}: OK");
                        }
                        else
                        {
                            FailCount++;
                            Log.Write(0, $"{Entry.Path}: FAILED");
                        }
                    }
                    catch (Exception Ex)
                    {
                        FailCount++;
                        Log.Write(0, $"{Entry.Path}: FAILED ({Ex.Message})");
                    }
                }

                var Summary = $"{OkCount} OK, {FailCount} failed, {MissingCount} missing";
                return new ScriptStepResult(
                    (FailCount == 0) && (MissingCount == 0) ? ScriptStepStatus.Ok : ScriptStepStatus.Error,
                    Summary);
            }

            private ScriptStepResult VerifyFs(ImageProcessor Processor, HashKind DefaultAlg)
            {
                var Fs = Processor.GetFs();
                if ((Fs == null) || (Fs.Loaded == false))
                    return new ScriptStepResult(ScriptStepStatus.Error, "Filesystem is not loaded");

                if (!File.Exists(Path))
                    return new ScriptStepResult(ScriptStepStatus.Error, $"Manifest not found: {Path}!");

                var OkCount = 0;
                var FailCount = 0;
                var MissingCount = 0;

                foreach (var Entry in ReadManifest(Path))
                {
                    var FsPath = NormalizeFsPath(Entry.Path);
                    var Item = GetFsItem(Fs, FsPath);

                    if (Item == null)
                    {
                        MissingCount++;
                        Log.Write(0, $"{Entry.Path}: MISSING");
                        continue;
                    }

                    try
                    {
                        var Alg = (Entry.Algorithm != null) ? Entry.Algorithm.Value : DefaultAlg;
                        var Actual = HashFsItemBytes(Item, Alg);
                        if (Actual == null)
                        {
                            MissingCount++;
                            Log.Write(0, $"{Entry.Path}: MISSING");
                            continue;
                        }

                        if (string.Equals(Actual, Entry.Hash, StringComparison.OrdinalIgnoreCase))
                        {
                            OkCount++;
                            Log.Write(0, $"{Entry.Path}: OK");
                        }
                        else
                        {
                            FailCount++;
                            Log.Write(0, $"{Entry.Path}: FAILED");
                        }
                    }
                    catch (Exception Ex)
                    {
                        FailCount++;
                        Log.Write(0, $"{Entry.Path}: FAILED ({Ex.Message})");
                    }
                }

                var Summary = $"{OkCount} OK, {FailCount} failed, {MissingCount} missing";
                return new ScriptStepResult(
                    (FailCount == 0) && (MissingCount == 0) ? ScriptStepStatus.Ok : ScriptStepStatus.Error,
                    Summary);
            }

            private static void HashLocalDir(string Root, string DisplayRoot, HashKind Alg, List<string> Lines)
            {
                var Files = Directory.GetFiles(Root);
                Array.Sort(Files, StringComparer.Ordinal);
                foreach (var FilePath in Files)
                {
                    var Rel = GetRelativePath(DisplayRoot, FilePath);
                    Lines.Add(HashHelper.HashFile(FilePath, Alg) + "  " + Rel);
                }

                var Dirs = Directory.GetDirectories(Root);
                Array.Sort(Dirs, StringComparer.Ordinal);
                foreach (var Dir in Dirs)
                {
                    var Attributes = System.IO.File.GetAttributes(Dir);
                    if ((Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;

                    HashLocalDir(Dir, DisplayRoot, Alg, Lines);
                }
            }

            private static string GetRelativePath(string Root, string FilePath)
            {
                var FullRoot = System.IO.Path.GetFullPath(Root).TrimEnd('\\', '/');
                var FullFile = System.IO.Path.GetFullPath(FilePath);
                if (FullFile.StartsWith(FullRoot, StringComparison.OrdinalIgnoreCase))
                    return FullFile.Substring(FullRoot.Length).TrimStart('\\', '/');

                return FilePath;
            }

            private static bool HashFsItem(LinuxFilesystem Fs, FilesystemItem Item, string Path,
                HashKind Alg, List<string> Lines)
            {
                switch (Item)
                {
                    case FsFile FileItem:
                        Lines.Add(HashHelper.HashBytes(FileItem.Content ?? Array.Empty<byte>(), Alg) + "  " + Path);
                        return true;

                    case FsSymLink Link:
                        Lines.Add(HashHelper.HashBytes(Encoding.UTF8.GetBytes(Link.Target ?? ""), Alg) + "  " + Path);
                        return true;

                    case FsDir DirItem:
                        foreach (var Child in Sorted(DirItem.Items))
                        {
                            var ChildPath = FsCombine(Path, Child.Filename);
                            if ((Child is FsDir) || (Child is FsFile) || (Child is FsSymLink))
                                HashFsItem(Fs, Child, ChildPath, Alg, Lines);
                        }
                        return true;
                }

                return false;
            }

            private static IEnumerable<FilesystemItem> Sorted(List<FilesystemItem> Items)
            {
                var Result = new List<FilesystemItem>(Items);
                Result.Sort((A, B) => StringComparer.Ordinal.Compare(A.Filename, B.Filename));
                return Result;
            }

            private static string HashFsItemBytes(FilesystemItem Item, HashKind Alg)
            {
                switch (Item)
                {
                    case FsFile FileItem:
                        return HashHelper.HashBytes(FileItem.Content ?? Array.Empty<byte>(), Alg);

                    case FsSymLink Link:
                        return HashHelper.HashBytes(Encoding.UTF8.GetBytes(Link.Target ?? ""), Alg);
                }

                return null;
            }

            private static FilesystemItem GetFsItem(LinuxFilesystem Fs, string Path)
            {
                try { return Fs.GetElement(Path); }
                catch { return null; }
            }

            private static string ResolveFsPath(ImageProcessor Processor, string Path)
            {
                if (string.IsNullOrEmpty(Path))
                    return "/";

                if (Path[0] == '/')
                    return Path;

                var Active = Processor.ActivePath;
                if (string.IsNullOrEmpty(Active) || (Active == "/"))
                    return "/" + Path;

                return Active.TrimEnd('/') + "/" + Path;
            }

            private static string NormalizeFsPath(string Path)
            {
                if (string.IsNullOrEmpty(Path))
                    return "/";

                return (Path[0] == '/') ? Path : "/" + Path;
            }

            private static string FsCombine(string Base, string Name) =>
                (string.IsNullOrEmpty(Base) || (Base == "/")) ? "/" + Name : Base.TrimEnd('/') + "/" + Name;

            private sealed class ManifestEntry
            {
                public string Hash;
                public string Path;
                public HashKind? Algorithm;
            }

            private static IEnumerable<ManifestEntry> ReadManifest(string ManifestPath)
            {
                foreach (var RawLine in File.ReadLines(ManifestPath))
                {
                    var Line = RawLine.Trim();
                    if ((Line.Length == 0) || Line.StartsWith("#") || Line.StartsWith("\\"))
                        continue;

                    var Space = Line.IndexOfAny(new[] { ' ', '\t' });
                    if (Space <= 0)
                        continue;

                    var Hash = Line.Substring(0, Space).Trim();
                    var Path = Line.Substring(Space + 1).Trim();
                    if (Path.StartsWith("*"))
                        Path = Path.Substring(1);

                    var Entry = new ManifestEntry
                    {
                        Hash = Hash,
                        Path = Path,
                        Algorithm = HashHelper.FromHexLength(Hash.Length)
                    };

                    yield return Entry;
                }
            }
        }
    }
}
