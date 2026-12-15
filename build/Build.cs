using System;
using System.Linq;
using System.IO;
using System.IO.Compression;
using System.Text;
using Nuke.Common;
using Nuke.Common.CI.AzurePipelines;
using Nuke.Common.Git;
using Nuke.Common.IO;
using Nuke.Common.Tooling;
using Nuke.Common.Tools.DotNet;
using Serilog;
using static Nuke.Common.Tools.DotNet.DotNetTasks;
using static Nuke.Common.Tooling.ProcessTasks;

[AzurePipelines(
    AzurePipelinesImage.WindowsLatest, 
    InvokedTargets =
    [
        nameof(Publish)
    ],
    ImportSecrets =
    [
        nameof(NuGetApiKey),
    ], FetchDepth = 0, 
    AutoGenerate = false)]
class Build : NukeBuild
{
    [Parameter] [Secret] readonly string NuGetApiKey;

    [GitRepository] readonly GitRepository Repository;

    [Parameter]
    readonly Configuration Configuration = IsServerBuild
        ? Configuration.Release
        : Configuration.Debug;

    AbsolutePath OutputDirectory => RootDirectory / "output";

    Target Clean => d => d
        .Executes(() =>
        {
            OutputDirectory.CreateOrCleanDirectory();
            var absolutePaths = RootDirectory.GlobDirectories("**/bin", "**/obj").Where(a => !((string) a).Contains("build")).ToList();
            Log.Information("Deleting {Dirs}", absolutePaths);
            absolutePaths.DeleteDirectories();
        });

    Target Pack => d => d
        .DependsOn(Clean)
        .Executes(() =>
        {
            var project = RootDirectory / "src" / "NyaFs" / "NyaFs.csproj";
            if (!project.FileExists())
                throw new InvalidOperationException($"NyaFs project was not found: {project}");

            DotNetPack(settings => settings
                .SetConfiguration(Configuration)
                .SetOutputDirectory(OutputDirectory)
                .SetProject((string)project));
        });

    Target VerifyPack => d => d
        .DependsOn(Pack)
        .Executes(() =>
        {
            var packages = OutputDirectory.GlobFiles("NyaFs.*.nupkg").ToList();
            if (packages.Count == 0)
                throw new InvalidOperationException("No NyaFs.*.nupkg was produced");

            var resources = new[]
            {
                "attrdef.bin.gz",
                "upcase.bin.gz",
                "secure_sds.bin.gz",
                "secure_sii_indexroot.bin.gz",
                "secure_sdh_indexroot.bin.gz",
            };
            var frameworks = new[] { "net10.0", "net9.0", "net8.0", "netstandard2.0" };

            foreach (var package in packages)
            {
                using var zip = ZipFile.OpenRead((string)package);
                foreach (var framework in frameworks)
                {
                    var entry = zip.GetEntry($"lib/{framework}/NyaFs.dll");
                    if (entry == null)
                        throw new InvalidOperationException($"{package} has no lib/{framework}/NyaFs.dll");

                    using var stream = entry.Open();
                    using var memory = new MemoryStream();
                    stream.CopyTo(memory);
                    var text = Encoding.Latin1.GetString(memory.ToArray());

                    foreach (var resource in resources)
                    {
                        var name = "NyaFs.Filesystem.Ntfs." + resource;
                        if (!text.Contains(name))
                            throw new InvalidOperationException($"{package} has no embedded resource {name} ({framework})");
                    }
                }

                Log.Information("Package {Package} contains the NTFS resources", package);
            }

            // Smoke consumer: restore NyaFs from the freshly packed package and do a real NTFS round-trip.
            var packageName = Path.GetFileNameWithoutExtension((string)packages[0]);
            var version = packageName.Substring("NyaFs.".Length);
            var smoke = TemporaryDirectory / "pack-smoke";
            smoke.CreateOrCleanDirectory();

            (smoke / "smoke.csproj").WriteAllText($"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>disable</Nullable>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="NyaFs" Version="{version}" />
                  </ItemGroup>
                </Project>
                """);

            (smoke / "NuGet.config").WriteAllText($"""
                <?xml version="1.0" encoding="utf-8"?>
                <configuration>
                  <packageSources>
                    <clear />
                    <add key="local" value="{OutputDirectory}" />
                    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
                  </packageSources>
                  <packageSourceMapping>
                    <packageSource key="local"><package pattern="NyaFs" /></packageSource>
                    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
                  </packageSourceMapping>
                </configuration>
                """);

            (smoke / "Program.cs").WriteAllText("""
                using System;
                using System.Text;
                using NyaFs.Filesystem.Ntfs;
                using NyaFs.ImageFormat.Elements.Fs;
                using FsFile = NyaFs.Filesystem.Universal.Items.File;

                var fs = new LinuxFilesystem();
                fs.Fs.Root.Items.Add(new FsFile("/hello.txt", 0, 0, 0x1A4, Encoding.ASCII.GetBytes("hello")));

                var writer = new NtfsWriter(NtfsWriter.ImageSize(fs));
                writer.WriteFs(fs);
                var image = writer.RawStream;
                if ((image == null) || (image.Length < 16 * 1024 * 1024))
                    throw new Exception("NTFS smoke: image was not produced");

                var reader = new NtfsReader(image);
                if (Encoding.ASCII.GetString(reader.Read("/hello.txt")) != "hello")
                    throw new Exception("NTFS smoke: round-trip failed");

                Console.WriteLine($"NyaFs NTFS smoke OK, {image.Length} bytes");
                """);

            var projectFile = (string)(smoke / "smoke.csproj");
            DotNetRestore(settings => settings
                .SetProjectFile(projectFile)
                .SetSources((string)OutputDirectory, "https://api.nuget.org/v3/index.json"));
            DotNetRun(settings => settings
                .SetProjectFile(projectFile)
                .SetConfiguration(Configuration.Release)
                .SetNoRestore(true));

            Log.Information("Pack verification succeeded for {Package}", packages[0]);
        });

    Target Publish => d => d
        .DependsOn(VerifyPack)
        .Requires(() => NuGetApiKey)
        // Release from main, develop or a release branch; the version comes from the csproj <Version>.
        .OnlyWhenStatic(() => Repository.IsOnMainOrMasterBranch() || Repository.IsOnDevelopBranch() || Repository.IsOnReleaseBranch())
        .Executes(() =>
        {
            Log.Information("Commit = {Value}", Repository.Commit);
            Log.Information("Branch = {Value}", Repository.Branch);
            Log.Information("Tags = {Value}", Repository.Tags);

            Log.Information("main branch = {Value}", Repository.IsOnMainBranch());
            Log.Information("main/master branch = {Value}", Repository.IsOnMainOrMasterBranch());
            Log.Information("release/* branch = {Value}", Repository.IsOnReleaseBranch());
            Log.Information("hotfix/* branch = {Value}", Repository.IsOnHotfixBranch());

            Log.Information("Https URL = {Value}", Repository.HttpsUrl);
            Log.Information("SSH URL = {Value}", Repository.SshUrl);

            DotNetNuGetPush(settings => settings
                    .SetSource("https://api.nuget.org/v3/index.json")
                    .SetApiKey(NuGetApiKey)
                    .CombineWith(
                        OutputDirectory.GlobFiles("*.nupkg").NotEmpty(), (s, v) => s.SetTargetPath(v)),
                degreeOfParallelism: 5, completeOnFailure: true);
        });

    public static int Main() => Execute<Build>(x => x.Publish);
}
