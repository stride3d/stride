// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;
using Stride.Core;

namespace Stride.Cli.Core;

/// <summary>
///   Downloads the packages a GitHub Actions run of Stride built: its <c>stride-packages-&lt;version&gt;</c> artifact, which
///   the Release and Nightly workflows upload.
/// </summary>
internal static class RunPackages
{
    /// <summary>The repository whose runs <c>stride sdk install --run</c> reads when none is given.</summary>
    public const string DefaultRepository = "stride3d/stride";

    private const string ArtifactPrefix = "stride-packages-";

    /// <summary>A package artifact: its name, the version its name gives, its download URL and its size in bytes.</summary>
    internal sealed record Artifact(string Name, PackageVersion Version, string Url, long Size);

    /// <summary>The package artifact of run <paramref name="runId"/> of <paramref name="repository"/> (<c>owner/name</c>).</summary>
    public static async Task<Artifact> Find(string repository, long runId, CancellationToken cancellationToken)
    {
        using var http = CreateClient();
        using var list = await http.GetAsync($"https://api.github.com/repos/{repository}/actions/runs/{runId}/artifacts?per_page=100", cancellationToken);
        if (!list.IsSuccessStatusCode)
            throw new InvalidOperationException($"Could not list the artifacts of run {runId} of {repository}: {(int)list.StatusCode} {list.ReasonPhrase}.");
        return ChooseArtifact(await list.Content.ReadAsStringAsync(cancellationToken), repository, runId);
    }

    /// <summary>Downloads the packages of <paramref name="artifact"/> into <paramref name="folder"/>, which is emptied first.</summary>
    public static async Task Download(Artifact artifact, string folder, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Downloading {artifact.Name} ({artifact.Size / (1024 * 1024)} MB)...");
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(folder);

        using var http = CreateClient();
        // The download URL sends to a storage address: HttpClient doesn't pass the token on through the redirect
        var archive = folder + ".zip";
        try
        {
            await using (var download = await http.GetStreamAsync(artifact.Url, cancellationToken))
            await using (var file = File.Create(archive))
                await download.CopyToAsync(file, cancellationToken);
            await ZipFile.ExtractToDirectoryAsync(archive, folder, cancellationToken);
        }
        finally
        {
            File.Delete(archive);
        }
    }

    private static HttpClient CreateClient()
    {
        // GitHub lists the artifacts of a public repository without a token, but never downloads one without
        var token = Token.Value
            ?? throw new InvalidOperationException("Downloading the packages of a run needs a GitHub token: log in with 'gh auth login', or set GH_TOKEN.");

        var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Stride.Cli", null));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    /// <summary>
    ///   Chooses the package artifact in <paramref name="artifactsJson"/>, the answer of GitHub's "list workflow run artifacts".
    /// </summary>
    internal static Artifact ChooseArtifact(string artifactsJson, string repository, long runId)
    {
        using var document = JsonDocument.Parse(artifactsJson);
        var packages = document.RootElement.GetProperty("artifacts").EnumerateArray()
            .Where(artifact => artifact.GetProperty("name").GetString()!.StartsWith(ArtifactPrefix, StringComparison.Ordinal))
            .ToList();

        if (packages.Count == 0)
            throw new InvalidOperationException($"Run {runId} of {repository} has no Stride packages (an artifact named {ArtifactPrefix}<version>).");
        if (packages.Count > 1)
            throw new InvalidOperationException($"Run {runId} of {repository} has several package artifacts: {string.Join(", ", packages.Select(artifact => artifact.GetProperty("name").GetString()))}.");

        var package = packages[0];
        var name = package.GetProperty("name").GetString()!;
        if (package.GetProperty("expired").GetBoolean())
            throw new InvalidOperationException($"The packages of run {runId} of {repository} ({name}) have expired.");
        if (!PackageVersion.TryParse(name[ArtifactPrefix.Length..], out var version))
            throw new InvalidOperationException($"The artifact {name} of run {runId} of {repository} doesn't end with a version.");

        return new Artifact(name, version, package.GetProperty("archive_download_url").GetString()!, package.GetProperty("size_in_bytes").GetInt64());
    }

    // GH_TOKEN and GITHUB_TOKEN as gh reads them, else the token of gh's login
    private static readonly Lazy<string?> Token = new(FindToken);

    private static string? FindToken()
    {
        foreach (var variable in (string[])["GH_TOKEN", "GITHUB_TOKEN"])
        {
            if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } token)
                return token;
        }

        try
        {
            using var gh = Process.Start(new ProcessStartInfo("gh", "auth token -h github.com")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (gh is null)
                return null;
            var output = gh.StandardOutput.ReadToEnd().Trim();
            gh.WaitForExit();
            return gh.ExitCode == 0 && output.Length > 0 ? output : null;
        }
        catch (Win32Exception)
        {
            // gh isn't installed
            return null;
        }
    }
}
