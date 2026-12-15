// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Cli.Core;
using Stride.Core;
using Xunit;

namespace Stride.Cli.Tests;

// Which artifact of a run 'stride sdk install --run' downloads, from GitHub's list of the run's artifacts.
public sealed class RunPackagesTests
{
    private static string Artifacts(params (string Name, bool Expired)[] artifacts)
        => $$"""{"total_count":{{artifacts.Length}},"artifacts":[{{string.Join(",", artifacts.Select((artifact, i) =>
            $$"""{"id":{{i + 1}},"name":"{{artifact.Name}}","size_in_bytes":145000000,"archive_download_url":"https://api.github.com/repos/stride3d/stride/actions/artifacts/{{i + 1}}/zip","expired":{{(artifact.Expired ? "true" : "false")}}}"""))}}]}""";

    [Fact]
    public void ChooseArtifact_TakesThePackagesAndTheirVersion()
    {
        var (name, version, url, size) = RunPackages.ChooseArtifact(Artifacts(("test-results", false), ("stride-packages-4.4.0-beta1", false)), "stride3d/stride", 42);

        Assert.Equal("stride-packages-4.4.0-beta1", name);
        Assert.Equal(new PackageVersion("4.4.0-beta1"), version);
        Assert.Equal("https://api.github.com/repos/stride3d/stride/actions/artifacts/2/zip", url);
        Assert.Equal(145000000, size);
    }

    [Fact]
    public void ChooseArtifact_TakesANightlyVersion()
    {
        var (_, version, _, _) = RunPackages.ChooseArtifact(Artifacts(("stride-packages-4.5.0-nightly.20261213.1", false)), "stride3d/stride", 42);

        Assert.True(version.IsNightly);
    }

    [Fact]
    public void ChooseArtifact_RefusesARunWithoutPackages()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => RunPackages.ChooseArtifact(Artifacts(("test-results", false)), "stride3d/stride", 42));

        Assert.Contains("has no Stride packages", exception.Message);
    }

    [Fact]
    public void ChooseArtifact_RefusesExpiredPackages()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => RunPackages.ChooseArtifact(Artifacts(("stride-packages-4.4.4", true)), "stride3d/stride", 42));

        Assert.Contains("expired", exception.Message);
    }

    [Fact]
    public void ChooseArtifact_RefusesSeveralPackageArtifacts()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => RunPackages.ChooseArtifact(Artifacts(("stride-packages-4.4.4", false), ("stride-packages-4.4.5", false)), "stride3d/stride", 42));

        Assert.Contains("stride-packages-4.4.4, stride-packages-4.4.5", exception.Message);
    }
}
