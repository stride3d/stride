// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Security.Cryptography;
using System.Text;
using Stride.Core.Assets;

// An option of the upgrade verb of an Asset Compiler, by the names it is typed with (-v, --verbose).
internal sealed record UpgradeOption(string[] Names, bool TakesValue, string? Description = null)
{
    // From a prototype of Mono.Options: names separated by |, then = when it takes a value (or : when only after =).
    public static UpgradeOption FromPrototype(string prototype)
    {
        var names = prototype.TrimEnd('=', ':').Split('|').Select(name => (name.Length == 1 ? "-" : "--") + name).ToArray();
        return new UpgradeOption(names, prototype.EndsWith('='));
    }
}

// The options of the upgrade verb of an Asset Compiler, which 'stride upgrade' passes on. The compiler lists them
// ('upgrade --list-options'); the list is kept per compiler file, which an installed version never changes.
internal static class AssetCompilerOptions
{
    // The upgrade options of the Asset Compilers of Stride 4.4. They ignore the options they don't know, and would upgrade
    // without them, so only these are passed on to them.
    public static readonly IReadOnlyList<UpgradeOption> Of44 =
    [
        new(["-v", "--verbose"], false, "Show more verbose progress logs."),
        new(["--no-backup"], false, "Skip backing up the files the upgrade overwrites (backup is on by default)."),
        new(["--resave-all"], false, "Save every asset in the current format, also the ones the upgrade did not change."),
    ];

    // An Asset Compiler that rejects the options it doesn't know, and so can take any: those of Stride 4.5, which writes
    // upgrade reports.
    public static bool TakesAny(string compiler) => DotNetHostSelector.ReferencesType(compiler, "UpgradeReportWriter");

    // The upgrade options of the compiler: Of44 for one that doesn't take any; null for one that takes any but can't list
    // them, a 4.5 one from before 'list-options', whose options then take their values after '='.
    public static IReadOnlyList<UpgradeOption>? Read(string compiler)
    {
        if (!TakesAny(compiler))
            return Of44;

        var stamp = File.GetLastWriteTimeUtc(compiler).Ticks.ToString();
        var cacheFile = CacheFile(compiler);
        try
        {
            if (File.Exists(cacheFile) && File.ReadAllLines(cacheFile) is [var cachedStamp, .. var cached] && cachedStamp == stamp)
                return Parse(cached);
        }
        catch (IOException)
        {
            // Read from the compiler again
        }

        // Not kept when the compiler didn't answer: it may next time
        if (Tools.Capture(compiler, ["upgrade", "--list-options"], TimeSpan.FromSeconds(30)) is not { } answer)
            return null;
        // A compiler that refuses the option can't list its options: the cache keeps that as an empty list
        string[] prototypes = answer.ExitCode == 0
            ? [.. answer.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(line => !line.Contains(' '))]
            : [];
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
            File.WriteAllLines(cacheFile, [stamp, .. prototypes]);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Read again next time
        }
        return Parse(prototypes);
    }

    private static IReadOnlyList<UpgradeOption>? Parse(IReadOnlyList<string> prototypes)
        => prototypes.Count == 0 ? null : prototypes.Select(UpgradeOption.FromPrototype).ToList();

    private static string CacheFile(string compiler)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(compiler))))[..16];
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
            "stride", "cli", "asset-compiler-options", key + ".txt");
    }
}
