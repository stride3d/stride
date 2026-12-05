// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Stride.DotNetEnvironment;

/// <summary>A global tool as <c>dotnet tool list -g --format json</c> lists it.</summary>
internal sealed record InstalledTool(string PackageId, string Version, IReadOnlyList<string> Commands);

/// <summary>
/// The exit code and output of a <c>dotnet tool</c> command. <paramref name="UsedUserConfig"/> is set when nuget.org alone
/// failed and the command ran again with the user's NuGet config; <paramref name="Output"/> then holds both runs.
/// </summary>
internal sealed record ToolCommandResult(int ExitCode, string Output, bool UsedUserConfig)
{
    public bool Succeeded => ExitCode == 0;
}

/// <summary>
/// Runs <c>dotnet tool</c> on the global tools of the user, away from whatever the user's folders hold: from a folder of
/// our own whose global.json takes the newest SDK that is not a preview (a global.json above it may pin a missing one), with a NuGet config of
/// nuget.org alone (user feeds may be broken or source-mapped), and without the first-run banner. Results are exit codes
/// and the JSON list; the text output is translated, so it only goes to the log.
/// </summary>
internal sealed class DotNetTool
{
    public const string NuGetOrg = "https://api.nuget.org/v3/index.json";

    readonly DotNetInstall dotnet;
    readonly StrideLog? log;
    readonly string workDirectory;
    readonly string configFile;

    /// <param name="dataDirectory">Where the folder and the NuGet config of the commands go; <see cref="StrideFolders.Data"/> by default.</param>
    public DotNetTool(DotNetInstall dotnet, StrideLog? log = null, string? dataDirectory = null)
    {
        this.dotnet = dotnet;
        this.log = log;
        dataDirectory ??= StrideFolders.Data;
        workDirectory = Path.Combine(dataDirectory, "dotnet-tool");
        // Not in or above the work folder: there, NuGet would also read it for the run with the user's config.
        configFile = Path.Combine(dataDirectory, "dotnet-tool-config", "nuget.config");
    }

    /// <summary>
    /// Installs <paramref name="packageId"/>, or updates it: <c>dotnet tool update</c> does both. With
    /// <paramref name="version"/>, installs that version, also below the installed one (a checkpoint).
    /// </summary>
    public Task<ToolCommandResult> UpdateAsync(string packageId, string? version = null, CancellationToken cancellationToken = default)
        => RunWithSourcesAsync(UpdateArguments(packageId, version), cancellationToken);

    /// <summary>
    /// The command lines of <see cref="UpdateAsync"/>, for a script that runs it after this process has exited: with nuget.org
    /// alone, then with the user's NuGet config. They run in <see cref="WorkDirectory"/>, with <see cref="Variables"/>.
    /// </summary>
    /// <param name="toolPath">The folder of a tool installed with <c>--tool-path</c>, or null for a global tool.</param>
    public (IReadOnlyList<string> NuGetOrg, IReadOnlyList<string> UserConfig) UpdateCommandLines(string packageId, string? version = null, string? toolPath = null)
    {
        PrepareFolders();
        var arguments = UpdateArguments(packageId, version, toolPath);
        return ([.. arguments, "--configfile", configFile], arguments);
    }

    /// <summary>
    /// The command line of <see cref="UpdateAsync"/> that installs from <paramref name="folder"/> alone, where the packages
    /// were downloaded: with a NuGet config of that folder, written in it.
    /// </summary>
    public IReadOnlyList<string> UpdateCommandLineFromFolder(string packageId, string version, string? toolPath, string folder)
    {
        PrepareFolders();
        var config = Path.Combine(folder, "nuget.config");
        // NuGet reads a relative source from the folder of its config, and would expand a %VAR% of the full path.
        var document = new XDocument(new XElement("configuration",
            new XElement("packageSources",
                new XElement("clear"),
                new XElement("add", new XAttribute("key", "downloaded"), new XAttribute("value", ".")))));
        WriteIfChanged(config, document.ToString());
        return [.. UpdateArguments(packageId, version, toolPath), "--configfile", config];
    }

    /// <summary>The variables of every command: no first-run banner.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Variables { get; } = [new("DOTNET_NOLOGO", "1"), new("DOTNET_SKIP_FIRST_TIME_EXPERIENCE", "1")];

    /// <summary>The folder the commands run in, whose global.json takes the newest SDK.</summary>
    public string WorkDirectory => workDirectory;

    static List<string> UpdateArguments(string packageId, string? version, string? toolPath = null)
    {
        List<string> arguments = toolPath != null ? ["tool", "update", "--tool-path", toolPath, packageId] : ["tool", "update", "--global", packageId];
        if (version != null)
            arguments.AddRange(["--version", version, "--allow-downgrade"]);
        return arguments;
    }

    public async Task<ToolCommandResult> UninstallAsync(string packageId, CancellationToken cancellationToken = default)
    {
        var (exitCode, output) = await RunAsync(StartInfo(["tool", "uninstall", "--global", packageId], nuGetOrgOnly: false), cancellationToken);
        return new ToolCommandResult(exitCode, output, UsedUserConfig: false);
    }

    /// <summary>The global tools, or null when the list could not be read (see the log).</summary>
    public async Task<IReadOnlyList<InstalledTool>?> ListAsync(CancellationToken cancellationToken = default)
    {
        var (exitCode, output) = await RunAsync(StartInfo(["tool", "list", "--global", "--format", "json"], nuGetOrgOnly: false), cancellationToken, logOutput: false);
        var tools = exitCode == 0 ? ParseList(output) : null;
        if (tools == null)
            log?.Write($"dotnet tool list failed (exit code {exitCode}):\n{output}");
        return tools;
    }

    /// <summary>The tools of <c>dotnet tool list --format json</c> (<c>{"version":1,"data":[{"packageId":…}]}</c>), or null when it isn't that.</summary>
    internal static IReadOnlyList<InstalledTool>? ParseList(string json)
    {
        // A first-run notice can come before the JSON.
        var start = json.IndexOf('{');
        if (start < 0)
            return null;
        try
        {
            using var document = JsonDocument.Parse(json.AsMemory(start));
            if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return null;
            var tools = new List<InstalledTool>();
            foreach (var entry in data.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("packageId", out var id) || id.GetString() is not { } packageId
                    || !entry.TryGetProperty("version", out var versionElement) || versionElement.GetString() is not { } version)
                    continue;
                var commands = new List<string>();
                if (entry.TryGetProperty("commands", out var commandsElement) && commandsElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var command in commandsElement.EnumerateArray())
                    {
                        if (command.GetString() is { } name)
                            commands.Add(name);
                    }
                }
                tools.Add(new InstalledTool(packageId, version, commands));
            }
            return tools;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Runs with nuget.org alone, then once more with the user's NuGet config when that failed: a company may allow only its own mirror.</summary>
    async Task<ToolCommandResult> RunWithSourcesAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var (exitCode, output) = await RunAsync(StartInfo(arguments, nuGetOrgOnly: true), cancellationToken);
        if (exitCode == 0)
            return new ToolCommandResult(exitCode, output, UsedUserConfig: false);

        log?.Write("Trying again with the user's NuGet config.");
        var (retryExitCode, retryOutput) = await RunAsync(StartInfo(arguments, nuGetOrgOnly: false), cancellationToken);
        return new ToolCommandResult(retryExitCode, $"With nuget.org (exit code {exitCode}):\n{output}\nWith the user's NuGet config (exit code {retryExitCode}):\n{retryOutput}", UsedUserConfig: true);
    }

    internal ProcessStartInfo StartInfo(IEnumerable<string> arguments, bool nuGetOrgOnly)
    {
        PrepareFolders();
        var startInfo = new ProcessStartInfo(dotnet.MuxerPath)
        {
            WorkingDirectory = workDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        if (nuGetOrgOnly)
        {
            startInfo.ArgumentList.Add("--configfile");
            startInfo.ArgumentList.Add(configFile);
        }
        foreach (var (name, value) in Variables)
            startInfo.Environment[name] = value;
        return startInfo;
    }

    void PrepareFolders()
    {
        Directory.CreateDirectory(workDirectory);
        WriteIfChanged(Path.Combine(workDirectory, "global.json"), """
            {
              "sdk": {
                "rollForward": "latestMajor",
                "allowPrerelease": false
              }
            }
            """);
        Directory.CreateDirectory(Path.GetDirectoryName(configFile)!);
        WriteIfChanged(configFile, $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="nuget.org" value="{NuGetOrg}" protocolVersion="3" />
              </packageSources>
            </configuration>
            """);
    }

    static void WriteIfChanged(string path, string content)
    {
        if (!File.Exists(path) || File.ReadAllText(path) != content)
            File.WriteAllText(path, content);
    }

    async Task<(int ExitCode, string Output)> RunAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken, bool logOutput = true)
    {
        var commandLine = $"{startInfo.FileName} {string.Join(' ', startInfo.ArgumentList)}";
        log?.Write($"Running {commandLine}");
        var output = new StringBuilder();
        int exitCode;
        try
        {
            using var process = new Process { StartInfo = startInfo };
            process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw;
            }
            // Waits for the last output lines.
            process.WaitForExit();
            exitCode = process.ExitCode;
        }
        catch (Exception e) when (e is Win32Exception or IOException)
        {
            log?.Write($"Could not start {commandLine}: {e.Message}");
            return (-1, e.Message);
        }
        var text = output.ToString();
        log?.Write(logOutput ? $"Exit code {exitCode}:\n{text}" : $"Exit code {exitCode}");
        return (exitCode, text);
    }
}
