// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core;
using Stride.Core.Packages;
using Stride.Launcher.ViewModels;
using Xunit;
using static Stride.Core.Packages.NugetStore.VsixSupportedVsVersion;

namespace Stride.Launcher.Tests;

public sealed class VsixVersionTests
{
    [Theory]
    [InlineData("4.1.0", VS2022)]
    [InlineData("4.3.0", VS2022)]
    [InlineData("4.3.1", VS2022)]
    [InlineData("4.4.0", VS2026)]
    // A pre-release is a package of its line, though it sorts before the line's first release
    [InlineData("4.4.0-beta1", VS2026)]
    [InlineData("4.5.2", VS2026)]
    public void EachPackageIsForOneVisualStudio(string version, NugetStore.VsixSupportedVsVersion visualStudio)
    {
        var packageVersion = PackageVersion.Parse(version);
        Assert.True(VsixVersionViewModel.IsFor(visualStudio, packageVersion));
        Assert.False(VsixVersionViewModel.IsFor(visualStudio == VS2022 ? VS2026 : VS2022, packageVersion));
    }

    // 4.0.x is for Visual Studio 2019, which the launcher no longer offers
    [Fact]
    public void ThePackagesOfVisualStudio2019AreForNone()
    {
        var packageVersion = PackageVersion.Parse("4.0.6");
        Assert.False(VsixVersionViewModel.IsFor(VS2022, packageVersion));
        Assert.False(VsixVersionViewModel.IsFor(VS2026, packageVersion));
    }

    [Theory]
    [InlineData(VS2022, "16.11.40", false)]
    [InlineData(VS2022, "17.14.37930", true)]
    [InlineData(VS2022, "18.12.1", false)]
    [InlineData(VS2026, "17.14.37930", false)]
    // The VisualStudio.Extensibility SDK of the extension needs 18.11
    [InlineData(VS2026, "18.10.5", false)]
    [InlineData(VS2026, "18.11.0", true)]
    [InlineData(VS2026, "19.0", true)]
    [InlineData(VS2026, null, false)]
    public void EachExtensionInstallsOnItsVisualStudio(NugetStore.VsixSupportedVsVersion visualStudio, string? installationVersion, bool installs)
        => Assert.Equal(installs, VsixVersionViewModel.InstallsOn(visualStudio, installationVersion is null ? null : Version.Parse(installationVersion)));
}
