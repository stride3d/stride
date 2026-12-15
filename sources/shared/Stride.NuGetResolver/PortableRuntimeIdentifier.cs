// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.InteropServices;

namespace Stride.Core.Assets;

/// <summary>
/// The portable runtime identifier of this process, such as <c>linux-x64</c>: packages put their native libraries under it,
/// and the tool packages are made for it.
/// </summary>
internal static class PortableRuntimeIdentifier
{
    /// <summary>Gets the portable runtime identifier of this process.</summary>
    /// <remarks>
    /// <see cref="RuntimeInformation.RuntimeIdentifier"/> can be another one: a .NET that a Linux distribution builds
    /// reports its own, such as <c>ubuntu.24.04-x64</c>, and no package has files for it.
    /// </remarks>
    public static string Current { get; } = Compute();

    static string Compute()
    {
        var runtimeIdentifier = RuntimeInformation.RuntimeIdentifier;
        string os;
        if (OperatingSystem.IsWindows())
            os = "win";
        else if (OperatingSystem.IsMacOS())
            os = "osx";
        else if (OperatingSystem.IsLinux())
            os = IsMusl(runtimeIdentifier) ? "linux-musl" : "linux";
        else
            return runtimeIdentifier;
        return $"{os}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";
    }

    // Microsoft's .NET for musl reports linux-musl-<arch>, and Alpine's own build alpine.<version>-<arch>.
    static bool IsMusl(string runtimeIdentifier)
        => runtimeIdentifier.StartsWith("linux-musl-", StringComparison.Ordinal) || runtimeIdentifier.StartsWith("alpine", StringComparison.Ordinal);
}
