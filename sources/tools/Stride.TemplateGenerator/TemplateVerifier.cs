// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Stride.Core.Diagnostics;

namespace Stride.TemplateGenerator;

/// <summary>
/// Creates a project from a generated template, in a work folder that nothing above it configures, and builds it: a
/// template that builds only next to the files of its sample's repository fails here.
/// </summary>
public sealed class TemplateVerifier
{
    /// <summary>The project folders of the platforms, which need their workloads to build.</summary>
    private static readonly string[] PlatformSuffixes = [".Windows", ".Linux", ".macOS", ".iOS", ".Android"];

    /// <summary>
    /// The project folder of the platform of this machine, which needs no workload. Its project is the game's
    /// executable, the only one whose build compiles the assets.
    /// </summary>
    private static string? HostPlatformSuffix
        => OperatingSystem.IsWindows() ? ".Windows" : OperatingSystem.IsLinux() ? ".Linux" : OperatingSystem.IsMacOS() ? ".macOS" : null;

    /// <summary>
    /// The value of the <c>platforms</c> choice of a Stride template that names this machine's platform. The template's
    /// own <c>host</c> value can name another one: it detects macOS by the OSTYPE variable, which shells don't export.
    /// </summary>
    private static string? HostPlatformChoice
        => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "macos" : null;

    /// <summary>The name of the project made from the template.</summary>
    private const string ProjectName = "TemplateCheck";

    /// <summary>The file that marks a work folder as the verifier's own, which it may empty.</summary>
    private const string WorkFolderMark = ".stride-template-verify";

    /// <summary>Variables of the build that runs the verifier, which would mix its SDK into the builds of the project.</summary>
    private static readonly string[] OuterBuildVariables = ["MSBUILD_EXE_PATH", "MSBuildExtensionsPath", "MSBuildSDKsPath", "MSBUILDENSURESTDOUTFORTASKPROCESSES"];

    /// <summary>The folder of the generated template, with its <c>.template.config</c>.</summary>
    public required string ContentPath { get; init; }

    /// <summary>The <c>dotnet new</c> short name of the template.</summary>
    public required string ShortName { get; init; }

    /// <summary>
    /// The folder where the project is made; emptied first, removed when the template builds. A folder with files that the
    /// verifier did not make is left as it is, and the run fails.
    /// </summary>
    public required string WorkPath { get; init; }

    /// <summary>Arguments added to each <c>dotnet build</c>, such as a restore source.</summary>
    public IReadOnlyList<string> BuildArguments { get; init; } = [];

    /// <summary>
    /// Creates a project from the template and builds every project of it that is not a platform project, then the
    /// project of this machine's platform, which compiles the assets.
    /// </summary>
    /// <returns>True when the template is an asset pack (nothing to build), or when every project builds.</returns>
    public bool Run(ILogger logger)
    {
        var templateJson = Path.Combine(ContentPath, ".template.config", "template.json");
        if (!File.Exists(templateJson))
        {
            logger.Error($"Template '{ShortName}': no template.json in {ContentPath}");
            return false;
        }
        if (IsItemTemplate(templateJson))
        {
            logger.Info($"Template '{ShortName}' is an asset pack: nothing to build");
            return true;
        }

        var workPath = Path.GetFullPath(WorkPath);
        if (Directory.Exists(workPath))
        {
            if (Directory.EnumerateFileSystemEntries(workPath).Any() && !File.Exists(Path.Combine(workPath, WorkFolderMark)))
            {
                logger.Error($"Template '{ShortName}': the folder {workPath} holds files that the verify step did not make. Empty it, or choose another folder.");
                return false;
            }
            Directory.Delete(workPath, recursive: true);
        }
        Directory.CreateDirectory(workPath);
        File.WriteAllText(Path.Combine(workPath, WorkFolderMark), "");
        // Empty files stop MSBuild's search upward: the project gets nothing from the folders around the work folder
        foreach (var file in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props" })
            File.WriteAllText(Path.Combine(workPath, file), "<Project />\n");

        // A private template list: the user's own dotnet new list is left alone
        var hive = Path.Combine(workPath, "hive");
        var projectPath = Path.Combine(workPath, ProjectName);
        if (!RunDotnet(logger, workPath, ["new", "install", Path.GetFullPath(ContentPath), "--debug:custom-hive", hive])
            || !RunDotnet(logger, workPath, ["new", ShortName, "-n", ProjectName, "-o", projectPath, "--debug:custom-hive", hive, .. PlatformArguments(templateJson)]))
        {
            return Failed(logger, workPath);
        }

        var projects = Directory.EnumerateFiles(projectPath, "*.csproj", SearchOption.AllDirectories)
            .Select(project => (Path: project, Platform: PlatformSuffixes.FirstOrDefault(suffix => Path.GetFileName(Path.GetDirectoryName(project)!).EndsWith(suffix, StringComparison.Ordinal))))
            .Where(project => project.Platform is null || project.Platform == HostPlatformSuffix)
            .OrderBy(project => project.Platform is not null)
            .ThenBy(project => project.Path, StringComparer.Ordinal)
            .Select(project => project.Path)
            .ToList();
        if (projects.Count == 0)
        {
            logger.Error($"Template '{ShortName}': the project made from it has no project to build");
            return Failed(logger, workPath);
        }
        foreach (var project in projects)
        {
            if (!RunDotnet(logger, workPath, ["build", project, "-nologo", .. BuildArguments]))
                return Failed(logger, workPath);
        }

        logger.Info($"Template '{ShortName}': built {string.Join(", ", projects.Select(Path.GetFileNameWithoutExtension))}");
        try
        {
            Directory.Delete(workPath, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.Warning($"Template '{ShortName}': could not remove {workPath}: {ex.Message}");
        }
        return true;
    }

    private bool Failed(ILogger logger, string workPath)
    {
        logger.Error($"Template '{ShortName}' does not build on its own. The project made from it is in {workPath}");
        return false;
    }

    /// <summary>
    /// <c>--platforms</c> with this machine's platform, for a template that has the <c>platforms</c> choice (the
    /// templates Stride's generator makes), so the project made has the platform project built here.
    /// </summary>
    private static string[] PlatformArguments(string templateJson)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(templateJson), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var hasPlatforms = document.RootElement.TryGetProperty("symbols", out var symbols)
            && symbols.ValueKind == JsonValueKind.Object
            && symbols.TryGetProperty("platforms", out _);
        return hasPlatforms && HostPlatformChoice is { } choice ? ["--platforms", choice] : [];
    }

    private static bool IsItemTemplate(string templateJson)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(templateJson), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        return document.RootElement.TryGetProperty("tags", out var tags)
            && tags.TryGetProperty("type", out var type)
            && type.ValueKind == JsonValueKind.String
            && type.GetString() == "item";
    }

    /// <summary>Runs the dotnet of this build; logs its output as errors when it fails.</summary>
    private static bool RunDotnet(ILogger logger, string workingDirectory, IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host : "dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        // No build node or server left behind by these builds
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        foreach (var variable in OuterBuildVariables)
            start.Environment.Remove(variable);

        var output = new StringBuilder();
        using var process = new Process { StartInfo = start };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
        var commandLine = $"dotnet {string.Join(' ', start.ArgumentList.Select(a => a.Contains(' ') ? $"\"{a}\"" : a))}";
        logger.Info(commandLine);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.WaitForExit();
        if (process.ExitCode == 0)
            return true;

        logger.Error($"{commandLine} failed with exit code {process.ExitCode}:{Environment.NewLine}{output.ToString().TrimEnd()}");
        return false;
    }
}
