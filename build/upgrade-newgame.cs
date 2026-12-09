// Upgrades the assets of the New Game template (samples/NewGame) to this checkout's engine.
// Usage: dotnet run --file build/upgrade-newgame.cs -- --compiler <Stride.AssetCompiler.dll> --version <engine version>
//        [--stride-root <dir>] [--check]
// Run by the UpgradeNewGame target of build/samples.proj, which builds the asset compiler and passes the dev version.
// --check changes no file of the template: it lists the ones the upgrade would change and fails when there are some, as
// UpgradeCorpusTests.NewGameTemplateIsUpToDate does on CI.
//
// The template can't be upgraded where it is: its csprojs reference $EngineVersion$, and its game holds two sets of
// assets, HDR and LDR (*.LDR.*), that the template engine turns into one at instantiation. The LDR assets have Ids of
// their own and reference the plain names, so each set is staged as the game it becomes, upgraded on its own, and the
// assets the upgrade changed are copied back under their template names.

using System.Diagnostics;
using System.Xml.Linq;

var strideRoot = Directory.GetCurrentDirectory();
var compiler = "";
var version = "";
var check = false;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--stride-root" when i + 1 < args.Length: strideRoot = args[++i]; break;
        case "--compiler" when i + 1 < args.Length: compiler = args[++i]; break;
        case "--version" when i + 1 < args.Length: version = args[++i]; break;
        case "--check": check = true; break;
    }
}
if (compiler.Length == 0 || version.Length == 0)
{
    Console.Error.WriteLine("Usage: dotnet run --file build/upgrade-newgame.cs -- --compiler <Stride.AssetCompiler.dll> --version <engine version>");
    return 1;
}

const string GameName = "MyTemplate.Game";
const string LdrInfix = ".LDR.";
var template = Path.Combine(strideRoot, "samples", "NewGame", "NewGame", GameName);
// Under samples/, so the staged games restore with the samples' nuget.config
var stageRoot = Path.Combine(strideRoot, "samples", "NewGame", "obj", "upgrade");

var templateFiles = Directory.EnumerateFiles(template, "*", SearchOption.AllDirectories)
    .Select(file => Path.GetRelativePath(template, file))
    .Where(file => !IsBuildOutput(file))
    .ToList();
var ldrFiles = templateFiles.Where(file => Path.GetFileName(file).Contains(LdrInfix, StringComparison.Ordinal)).ToHashSet();
var hdrFilesWithLdr = ldrFiles.Select(PlainName).ToHashSet();

// Per variant: the file name in the staged game -> the file name in the template
var variants = new Dictionary<string, Dictionary<string, string>>
{
    ["HDR"] = templateFiles.Where(file => !ldrFiles.Contains(file)).ToDictionary(file => file),
    ["LDR"] = templateFiles.Where(file => !hdrFilesWithLdr.Contains(file)).ToDictionary(file => ldrFiles.Contains(file) ? PlainName(file) : file),
};

var changed = 0;
foreach (var (variant, files) in variants)
{
    var game = Path.Combine(stageRoot, variant, GameName);
    if (Directory.Exists(Path.Combine(stageRoot, variant)))
        Directory.Delete(Path.Combine(stageRoot, variant), recursive: true);
    foreach (var (staged, source) in files)
    {
        var path = Path.Combine(game, staged);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(Path.Combine(template, source), path);
    }
    SetEngineVersion(Path.Combine(game, GameName + ".csproj"), version);

    // --from: the game is already on this engine, as a new game is (the template packing records its version), so
    // only the load, the asset migrations and the reconcile with the archetypes change its assets
    Console.WriteLine($"Upgrading the {variant} assets of the New Game template to Stride {version}...");
    var exitCode = Run("dotnet", [compiler, "upgrade", Path.Combine(game, GameName + ".sdpkg"), "--from", version, "--no-record", "--no-backup"]);
    if (exitCode != 0)
    {
        Console.Error.WriteLine($"The upgrade of the {variant} assets failed (exit code {exitCode}). The staged game is in {game}.");
        return exitCode;
    }
    var report = Path.Combine(game, "upgrade-report.md");
    if (File.Exists(report))
    {
        Console.Error.WriteLine($"The upgrade of the {variant} assets left items to do by hand, listed in {report}.");
        return 1;
    }

    foreach (var (staged, source) in files)
    {
        if (staged == GameName + ".csproj")
            continue;
        var stagedPath = Path.Combine(game, staged);
        var sourcePath = Path.Combine(template, source);
        if (File.ReadAllBytes(stagedPath).AsSpan().SequenceEqual(File.ReadAllBytes(sourcePath)))
            continue;
        if (!check)
            File.Copy(stagedPath, sourcePath, overwrite: true);
        Console.WriteLine($"  {(check ? "out of date" : "updated")}: {Path.GetRelativePath(strideRoot, sourcePath)}");
        changed++;
    }
}

Directory.Delete(stageRoot, recursive: true);
if (changed == 0)
    Console.WriteLine("The New Game template is up to date.");
else if (check)
{
    Console.Error.WriteLine($"The upgrade changes {changed} file(s) of the New Game template: run `dotnet msbuild build/samples.proj -t:UpgradeNewGame` and commit them.");
    return 1;
}
else
    Console.WriteLine($"Updated {changed} file(s) of the New Game template.");
return 0;

// GameSettings.LDR.sdgamesettings -> GameSettings.sdgamesettings
static string PlainName(string file)
    => Path.Combine(Path.GetDirectoryName(file)!, Path.GetFileName(file).Replace(LdrInfix, ".", StringComparison.Ordinal));

static bool IsBuildOutput(string file)
    => file.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0] is "bin" or "obj";

// The template's references are at $EngineVersion$, which the template packing replaces with the engine's version
static void SetEngineVersion(string csproj, string version)
{
    var document = XDocument.Load(csproj, LoadOptions.PreserveWhitespace);
    foreach (var attribute in document.Descendants("PackageReference").Attributes("Version").Where(a => a.Value == "$EngineVersion$").ToList())
        attribute.Value = version;
    document.Save(csproj, SaveOptions.DisableFormatting);
}

static int Run(string fileName, string[] arguments)
{
    var startInfo = new ProcessStartInfo(fileName);
    foreach (var argument in arguments)
        startInfo.ArgumentList.Add(argument);
    using var process = Process.Start(startInfo)!;
    process.WaitForExit();
    return process.ExitCode;
}
