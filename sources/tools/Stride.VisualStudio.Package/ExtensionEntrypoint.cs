// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Microsoft.VisualStudio.Extensibility;

namespace Stride.VisualStudio;

/// <summary>
/// Entry point of the Stride out-of-process Visual Studio extension.
/// </summary>
[VisualStudioContribution]
internal sealed class ExtensionEntrypoint : Extension
{
#if DEBUG
    // The released extension installs for all users, so every instance of VS loads it, the experimental one too, and a
    // copy with the same Id that F5 deploys there doesn't run. Its own Id makes it load next to the released one.
    private const string Id = "Stride.VisualStudio.Package.Dev";
    private const string DisplayName = "Stride (Dev)";
#else
    private const string Id = "Stride.VisualStudio.Package";
    private const string DisplayName = "Stride";
#endif

    public override ExtensionConfiguration ExtensionConfiguration => new()
    {
        Metadata = new(
            id: Id,
            version: this.ExtensionAssemblyVersion,
            publisherName: "Stride",
            displayName: DisplayName,
            description: "Visual Studio integration for the Stride game engine.")
        {
            Icon = "Resources/GameStudio.png",
        },
        LoadedWhen = StrideSolution,
    };

    /// <summary>
    /// A Stride solution: one with the "Stride" project capability (Stride 4.4+, from Stride.Core.props) or the
    /// StrideAssemblyProcessor build property (already-released 4.1-4.3). The extension loads, and its commands show, only there.
    /// </summary>
    internal static ActivationConstraint StrideSolution =>
        ActivationConstraint.SolutionHasProjectCapability("Stride") |
        ActivationConstraint.SolutionHasProjectBuildProperty("StrideAssemblyProcessor", ".+");
}
