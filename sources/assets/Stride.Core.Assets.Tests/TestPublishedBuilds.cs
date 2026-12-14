// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Core.Assets.Tests;

/// <summary>
/// The published builds that the code steps of an upgrade run against when no feed has the version a project names.
/// </summary>
public class TestPublishedBuilds
{
    [Fact]
    public void TheSameNumberComesFirstThenTheNumbersBelowTheFirstGateThenTheOlderOnes()
    {
        var builds = Order("4.5.4-dev14", "4.5.8", "4.5.8", "4.5.3", "4.5.5", "4.5.4-nightly.20261117.80", "4.5.4-nightly.20261118.81", "4.5.4-dev8", "4.5.7", "4.5.9");

        // Newest first for the same number, lowest first above it, then newest first below it; never a local build, or one at the gate
        Assert.Equal(["4.5.4-nightly.20261118.81", "4.5.4-nightly.20261117.80", "4.5.5", "4.5.7", "4.5.3"], builds);
    }

    [Fact]
    public void OlderBuildsGoDownToTheMinimumVersionOfTheUpgrader()
    {
        Assert.Equal(["4.5.3", "4.5.0-nightly.20261017.4", "4.4.4"], Order("4.5.4-dev14", "4.5.5", "4.4.4", "3.9.0", "4.5.3", "4.5.2-dev3", "4.5.0-nightly.20261017.4"));
    }

    [Fact]
    public void ABuildAtTheFirstGateIsNeverTaken()
    {
        Assert.Empty(Order("4.5.4-dev14", "4.5.5", "4.5.5", "4.5.6"));
    }

    [Fact]
    public void AForkTakesStridesBuildOfItsNumberWhenItHasNoneOfItsOwn()
    {
        // Stride's 4.5.10 has every name the steps up to 4.5.10 gave the code; 4.5.7 has none of them, and comes last
        Assert.Equal(["4.5.10", "4.5.7"], Order("4.5.10-mystudio.7", "4.5.12", "4.5.7", "4.5.10", "4.5.10-other.2"));
        // A fork's local build too
        Assert.Equal(["4.5.10", "4.5.7"], Order("4.5.10-mystudio-dev3", "4.5.12", "4.5.7", "4.5.10"));
    }

    [Fact]
    public void AForkTakesItsOwnBuildsBeforeStrides()
    {
        Assert.Equal(["4.5.10-mystudio.9", "4.5.11-mystudio.10"], Order("4.5.10-mystudio.7", "4.5.12", "4.5.10", "4.5.10-mystudio.9", "4.5.11-mystudio.10", "4.5.12-mystudio.11"));
        // Stride's builds only when the fork has none: an older build of the fork comes before them
        Assert.Equal(["4.5.8-mystudio.3"], Order("4.5.10-mystudio.7", "4.5.12", "4.5.10", "4.5.8-mystudio.3"));
    }

    [Theory]
    [InlineData("4.5.10-mystudio.7", "mystudio")]
    [InlineData("4.5.10-mystudio.7.nightly.20261114.3", "mystudio")]
    [InlineData("4.5.10-mystudio-dev3", "mystudio")]
    [InlineData("4.5.5-dev8", null)]
    [InlineData("4.4.0-beta7-dev4", null)]
    [InlineData("4.5.4-nightly.20261117.80", null)]
    [InlineData("4.5.10", null)]
    public void TheTagOfABuild(string version, string? tag)
    {
        Assert.Equal(tag, PublishedBuilds.TagOf(new PackageVersion(version)));
    }

    // The builds to try in place of a version, when the first gate of its code steps is below, for an upgrader from 4.0.0
    private static string[] Order(string from, string below, params string[] available)
        => [.. PublishedBuilds.Order(available.Select(x => new PackageVersion(x)), new PackageVersion(from), new PackageVersion(below), new PackageVersion("4.0.0")).Select(x => x.ToString())];
}
