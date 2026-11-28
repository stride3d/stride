// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Stride.DotNetEnvironment;

namespace Stride.Launcher.Bootstrapper;

/// <summary>A version of the tool on nuget.org, with the rules of its <c>update:</c> line.</summary>
internal sealed record ToolPackage(DotNetVersion Version, UpdateLine Rules);

/// <summary>
/// The tool version that the bootstrapper installs, and the SDK it needs. Read from nuget.org's registration, which also says
/// which versions are unlisted, as <c>dotnet tool</c> skips them. Without it (offline, or a company mirror only),
/// <c>dotnet tool</c> takes the latest version of the sources it reaches, with the SDK of <see cref="UpdateLine.MinimumSdkMajor"/>.
/// </summary>
internal static class ToolRelease
{
    /// <summary>The registration of SemVer 2 versions, gzip-compressed, from nuget.org's service index.</summary>
    const string RegistrationBase = "https://api.nuget.org/v3/registration5-gz-semver2/";

    /// <summary>The versions before this one are the self-contained launcher, not a .NET tool.</summary>
    const int FirstToolMajor = 7;

    public static async Task<ToolPackage?> FindAsync(HttpClient http, StrideLog log, CancellationToken cancellationToken)
    {
        var url = $"{RegistrationBase}{ToolShim.LauncherPackageId.ToLowerInvariant()}/index.json";
        try
        {
            var entries = new List<CatalogEntry>();
            using var index = JsonDocument.Parse(await http.GetStringAsync(url, cancellationToken));
            foreach (var page in Array(index.RootElement, "items"))
            {
                // Small registrations inline their versions in the index; larger ones are pages of their own.
                if (page.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                {
                    entries.AddRange(ReadLeaves(page));
                }
                else if (String(page, "@id") is { } pageUrl)
                {
                    using var pageDocument = JsonDocument.Parse(await http.GetStringAsync(pageUrl, cancellationToken));
                    entries.AddRange(ReadLeaves(pageDocument.RootElement));
                }
            }
            var chosen = Choose(entries);
            log.Write(chosen != null ? $"nuget.org: {ToolShim.LauncherPackageId} {chosen.Version}, SDK {chosen.Rules.RequiredSdkMajor} or later." : $"nuget.org lists no {ToolShim.LauncherPackageId} {FirstToolMajor}.0 or later.");
            return chosen;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            log.Write($"Could not read {url}: {e.Message}");
            return null;
        }
    }

    internal sealed record CatalogEntry(string Version, bool Listed, string? Description);

    static IEnumerable<CatalogEntry> ReadLeaves(JsonElement page)
    {
        foreach (var leaf in Array(page, "items"))
        {
            if (leaf.ValueKind != JsonValueKind.Object || !leaf.TryGetProperty("catalogEntry", out var entry) || String(entry, "version") is not { } version)
                continue;
            var listed = !entry.TryGetProperty("listed", out var listedElement) || listedElement.ValueKind != JsonValueKind.False;
            yield return new CatalogEntry(version, listed, String(entry, "description"));
        }
    }

    /// <summary>The newest listed release of the tool, else its newest listed pre-release; null when there is none.</summary>
    internal static ToolPackage? Choose(IEnumerable<CatalogEntry> entries)
    {
        var tools = entries
            .Where(x => x.Listed)
            .Select(x => DotNetVersion.TryParse(x.Version.Split('+')[0], out var version) ? new ToolPackage(version, UpdateLine.Parse(x.Description)) : null)
            .OfType<ToolPackage>()
            .Where(x => x.Version.Major >= FirstToolMajor)
            .ToList();
        return tools.Where(x => x.Version.Prerelease.Length == 0).MaxBy(x => x.Version) ?? tools.MaxBy(x => x.Version);
    }

    /// <summary>Parses a registration index or page, for the tests.</summary>
    internal static List<CatalogEntry> ReadEntries(string json)
    {
        using var document = JsonDocument.Parse(json);
        return [.. Array(document.RootElement, "items").SelectMany(ReadLeaves)];
    }

    static IEnumerable<JsonElement> Array(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];

    static string? String(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
