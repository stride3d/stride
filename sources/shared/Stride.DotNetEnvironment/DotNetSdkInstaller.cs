// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Stride.DotNetEnvironment;

/// <summary>An SDK installer of Microsoft: its version, where to download it, its SHA-512 hash and the processor it is for.</summary>
internal sealed record SdkDownload(string Version, string Url, string Sha512, Architecture Architecture);

internal enum SdkInstallOutcome { Installed, RebootRequired, Cancelled, Failed }

/// <summary>How an SDK install ended; <paramref name="Install"/> is the machine's .NET with the new SDK, when it is there.</summary>
internal sealed record SdkInstallResult(SdkInstallOutcome Outcome, int ExitCode, string LogPath, DotNetInstall? Install);

/// <summary>
/// Installs a .NET SDK on Windows with Microsoft's own installer, machine-wide: Visual Studio and Rider see it and
/// Microsoft Update keeps it patched. The installer asks for administrator rights itself. It installs next to the other
/// versions, never over one.
/// </summary>
internal static class DotNetSdkInstaller
{
    public const string ReleasesIndexUrl = "https://builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json";

    /// <summary>The latest SDK of the <paramref name="major"/>.0 channel for <paramref name="architecture"/>, the machine's when null.</summary>
    public static async Task<SdkDownload> FindAsync(HttpClient http, int major, Architecture? architecture = null, CancellationToken cancellationToken = default)
    {
        var channel = $"{major}.0";
        var index = await http.GetStringAsync(ReleasesIndexUrl, cancellationToken);
        var releasesUrl = ChannelReleasesUrl(index, channel) ?? throw new InvalidDataException($"The .NET release index has no {channel} channel.");
        var releases = await http.GetStringAsync(releasesUrl, cancellationToken);
        var wanted = architecture ?? DotNetInstall.MachineArchitecture();
        return LatestSdk(releases, wanted) ?? throw new InvalidDataException($"The .NET {channel} releases have no SDK installer for {Rid(wanted)}.");
    }

    static string Rid(Architecture architecture) => "win-" + architecture.ToString().ToLowerInvariant();

    /// <summary>The <c>releases.json</c> URL of <paramref name="channel"/> (<c>10.0</c>) in <c>releases-index.json</c>.</summary>
    internal static string? ChannelReleasesUrl(string indexJson, string channel)
    {
        using var document = JsonDocument.Parse(indexJson);
        if (!document.RootElement.TryGetProperty("releases-index", out var channels) || channels.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var entry in channels.EnumerateArray())
        {
            if (String(entry, "channel-version") == channel)
                return String(entry, "releases.json");
        }
        return null;
    }

    /// <summary>The Windows installer of the channel's <c>latest-sdk</c> for <paramref name="architecture"/>, from a channel's <c>releases.json</c>.</summary>
    internal static SdkDownload? LatestSdk(string releasesJson, Architecture architecture)
    {
        using var document = JsonDocument.Parse(releasesJson);
        var root = document.RootElement;
        if (String(root, "latest-sdk") is not { } latest || !root.TryGetProperty("releases", out var releases) || releases.ValueKind != JsonValueKind.Array)
            return null;
        var rid = Rid(architecture);
        var installerName = $"dotnet-sdk-{rid}.exe";
        foreach (var release in releases.EnumerateArray())
        {
            // A release lists each SDK band it shipped in "sdks"; "sdk" is the highest one.
            if (!release.TryGetProperty("sdks", out var sdks) || sdks.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var sdk in sdks.EnumerateArray())
            {
                if (String(sdk, "version") != latest || !sdk.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var file in files.EnumerateArray())
                {
                    if (String(file, "name") == installerName && String(file, "rid") == rid && String(file, "url") is { } url && String(file, "hash") is { } hash)
                        return new SdkDownload(latest, url, hash, architecture);
                }
            }
        }
        return null;
    }

    static string? String(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>
    /// Downloads the installer, checks its hash, runs it with its progress window and a log in <see cref="StrideFolders.Logs"/>,
    /// then looks for the SDK in the machine's .NET folder: the installer changes the machine's PATH, not this process's.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static async Task<SdkInstallResult> InstallAsync(HttpClient http, SdkDownload sdk, StrideLog log, CancellationToken cancellationToken = default)
    {
        var directory = Path.Combine(Path.GetTempPath(), "stride-sdk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var installer = Path.Combine(directory, Path.GetFileName(new Uri(sdk.Url).LocalPath));
        var installerLog = Path.Combine(StrideFolders.Logs, $"dotnet-sdk-{sdk.Version}.log");
        try
        {
            log.Write($"Downloading {sdk.Url}");
            using (var response = await http.GetAsync(sdk.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                response.EnsureSuccessStatusCode();
                await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var file = File.Create(installer);
                await content.CopyToAsync(file, cancellationToken);
            }
            string hash;
            await using (var file = File.OpenRead(installer))
                hash = Convert.ToHexString(await SHA512.HashDataAsync(file, cancellationToken));
            if (!hash.Equals(sdk.Sha512, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"The downloaded {Path.GetFileName(installer)} has the SHA-512 {hash}, not {sdk.Sha512}.");

            Directory.CreateDirectory(StrideFolders.Logs);
            var startInfo = new ProcessStartInfo(installer) { UseShellExecute = false };
            foreach (var argument in new[] { "/install", "/passive", "/norestart", "/log", installerLog })
                startInfo.ArgumentList.Add(argument);
            log.Write($"Running {installer} {string.Join(' ', startInfo.ArgumentList)}");
            int exitCode;
            using (var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"{installer} did not start."))
            {
                await process.WaitForExitAsync(cancellationToken);
                exitCode = process.ExitCode;
            }
            var outcome = Classify(exitCode);
            log.Write($"The SDK installer exited with {exitCode} ({outcome}); its log is {installerLog}.");

            var major = DotNetVersion.TryParse(sdk.Version, out var version) ? version.Major : 0;
            var machineRoot = Path.Combine(Environment.GetEnvironmentVariable("ProgramW6432") ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
            // Windows on Arm installs the x64 .NET in a folder of its own.
            if (sdk.Architecture != DotNetInstall.MachineArchitecture())
                machineRoot = Path.Combine(machineRoot, sdk.Architecture.ToString().ToLowerInvariant());
            var install = Directory.Exists(machineRoot) ? DotNetInstall.FromRoot(machineRoot) : null;
            if ((outcome is SdkInstallOutcome.Installed or SdkInstallOutcome.RebootRequired) && install?.HasSdk(major) != true)
            {
                log.Write($"The installer succeeded, but {machineRoot} has no SDK {major}: {install?.ToString() ?? "no such folder"}.");
                outcome = SdkInstallOutcome.Failed;
            }
            return new SdkInstallResult(outcome, exitCode, installerLog, install?.HasSdk(major) == true ? install : null);
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.Write($"Could not delete {directory}: {e.Message}");
            }
        }
    }

    /// <summary>
    /// The installer's exit code: 0, or 3010 when Windows must restart to finish; 1602 when the user cancelled it, and
    /// 1223 (ERROR_CANCELLED, also as the HRESULT 0x800704C7) when the administrator rights were refused.
    /// </summary>
    internal static SdkInstallOutcome Classify(int exitCode) => exitCode switch
    {
        0 => SdkInstallOutcome.Installed,
        3010 => SdkInstallOutcome.RebootRequired,
        1602 or 1223 or unchecked((int)0x800704C7) => SdkInstallOutcome.Cancelled,
        _ => SdkInstallOutcome.Failed,
    };
}
