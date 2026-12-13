using System;
using System.IO;
using Cake.Common;
using Cake.Common.IO;
using Cake.Common.Tools.DotNet;
using Cake.Common.Tools.DotNet.Clean;
using Cake.Common.Tools.DotNet.Publish;
using Cake.Core;
using Cake.Core.Diagnostics;
using Cake.Frosting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CakeBuild;

// Usage (from repo root, Windows):  build.bat [--target=Package|Deploy|Install] [--configuration=Debug|Release]
//   Package (default): validate JSON, build, publish, assemble Releases/craftwheel/ and Releases/craftwheel_<version>.zip
//   Deploy:            Package, then copy the zip into --modsDir (default: devserver/Mods)
//   Install:           Package, then copy the zip into the game's own Mods folder, --gameModsDir
//                      (default: %APPDATA%\VintagestoryData\Mods), so it shows up in the in-game mod manager
public static class Program
{
    public static int Main(string[] args) =>
        new CakeHost().UseContext<BuildContext>().Run(args);
}

public class BuildContext : FrostingContext
{
    public const string ProjectName = "Craftwheel";
    public string BuildConfiguration { get; }
    public string Version { get; }
    public string ModId { get; }
    public bool SkipJsonValidation { get; }
    public string ModsDir { get; }
    public string GameModsDir { get; }

    public BuildContext(ICakeContext context) : base(context)
    {
        BuildConfiguration = context.Argument("configuration", "Release");
        SkipJsonValidation = context.Argument("skipJsonValidation", false);
        ModsDir = context.Argument("modsDir", "../devserver/Mods");
        GameModsDir = context.Argument("gameModsDir",
            Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData), "VintagestoryData", "Mods"));

        var modInfo = JObject.Parse(File.ReadAllText($"../{ProjectName}/modinfo.json"));
        Version = (string?)modInfo["version"] ?? throw new Exception("modinfo.json has no version");
        ModId = (string?)modInfo["modid"] ?? throw new Exception("modinfo.json has no modid");
    }
}

[TaskName("ValidateJson")]
public sealed class ValidateJsonTask : FrostingTask<BuildContext>
{
    public override void Run(BuildContext context)
    {
        if (context.SkipJsonValidation) return;

        // VS asset JSON is lenient (unquoted keys, comments, trailing commas); Newtonsoft parses all of that.
        var files = context.GetFiles($"../{BuildContext.ProjectName}/assets/**/*.json");
        foreach (var file in files)
        {
            JToken root;
            try { root = JToken.Parse(File.ReadAllText(file.FullPath), new JsonLoadSettings { CommentHandling = CommentHandling.Load }); }
            catch (JsonException ex)
            {
                throw new Exception($"Invalid JSON: {file.FullPath}{Environment.NewLine}{ex.Message}", ex);
            }
            // A comment directly inside a recipe file's top-level array becomes an array element: vanilla's loaders
            // then fail on it ("Failed to parse grid recipe", or a cooking-recipe crash that drops every recipe after
            // it). Comments belong inside the objects. (Patch files tolerate them.)
            if (root is JArray arr && file.FullPath.Replace('\\', '/').Contains("/recipes/"))
                foreach (var el in arr)
                    if (el.Type == JTokenType.Comment)
                        throw new Exception($"Comment between recipes in {file.FullPath}: move it inside the recipe object ({el})");
        }
        context.Log.Information($"Validated {files.Count} asset JSON files");
    }
}

[TaskName("Build")]
[IsDependentOn(typeof(ValidateJsonTask))]
public sealed class BuildTask : FrostingTask<BuildContext>
{
    public override void Run(BuildContext context)
    {
        var proj = $"../{BuildContext.ProjectName}/{BuildContext.ProjectName}.csproj";
        context.DotNetClean(proj, new DotNetCleanSettings { Configuration = context.BuildConfiguration });
        context.DotNetPublish(proj, new DotNetPublishSettings { Configuration = context.BuildConfiguration });
    }
}

[TaskName("Package")]
[IsDependentOn(typeof(BuildTask))]
public sealed class PackageTask : FrostingTask<BuildContext>
{
    public override void Run(BuildContext context)
    {
        var outDir = $"../Releases/{context.ModId}";
        context.EnsureDirectoryExists("../Releases");
        context.CleanDirectory("../Releases");
        context.EnsureDirectoryExists(outDir);

        context.CopyFiles($"../{BuildContext.ProjectName}/bin/{context.BuildConfiguration}/Mods/mod/publish/*", outDir);
        if (context.DirectoryExists($"../{BuildContext.ProjectName}/assets"))
            context.CopyDirectory($"../{BuildContext.ProjectName}/assets", $"{outDir}/assets");
        context.CopyFile($"../{BuildContext.ProjectName}/modinfo.json", $"{outDir}/modinfo.json");
        if (context.FileExists($"../{BuildContext.ProjectName}/worldconfig.json"))
            context.CopyFile($"../{BuildContext.ProjectName}/worldconfig.json", $"{outDir}/worldconfig.json");
        if (context.FileExists($"../{BuildContext.ProjectName}/modicon.png"))
            context.CopyFile($"../{BuildContext.ProjectName}/modicon.png", $"{outDir}/modicon.png");

        context.Zip(outDir, $"../Releases/{context.ModId}_{context.Version}.zip");
        context.Log.Information($"Packaged {context.ModId} {context.Version}");
    }
}

[TaskName("Deploy")]
[IsDependentOn(typeof(PackageTask))]
public sealed class DeployTask : FrostingTask<BuildContext>
{
    public override void Run(BuildContext context) => CopyZip(context, context.ModsDir);

    /// <summary>Copy the packaged zip into a Mods folder, removing older builds of this mod so the loader never sees two versions.</summary>
    public static void CopyZip(BuildContext context, string modsDir)
    {
        context.EnsureDirectoryExists(modsDir);
        foreach (var old in context.GetFiles($"{modsDir}/{context.ModId}_*.zip"))
            context.DeleteFile(old);
        var zip = $"../Releases/{context.ModId}_{context.Version}.zip";
        context.CopyFile(zip, $"{modsDir}/{context.ModId}_{context.Version}.zip");
        context.Log.Information($"Copied {context.ModId}_{context.Version}.zip to {Path.GetFullPath(modsDir)}");
    }
}

[TaskName("Install")]
[IsDependentOn(typeof(PackageTask))]
public sealed class InstallTask : FrostingTask<BuildContext>
{
    public override void Run(BuildContext context)
    {
        if (!context.DirectoryExists(Path.GetDirectoryName(Path.GetFullPath(context.GameModsDir))!))
            throw new Exception($"No Vintage Story data folder at {context.GameModsDir}; pass --gameModsDir=<path to Mods>");
        DeployTask.CopyZip(context, context.GameModsDir);
    }
}

[TaskName("Default")]
[IsDependentOn(typeof(PackageTask))]
public sealed class DefaultTask : FrostingTask { }
