// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using static Stride.Build.Tasks.ProjectAssetsGraph;

namespace Stride.Build.Tasks;

/// <summary>
/// Returns the version of a package that restore resolved for the build, from the restore graph of <c>project.assets.json</c>.
/// </summary>
/// <remarks>
/// For a package that gives the build no item with its path or version, such as the native-only Microsoft.Direct3D.D3D12.
/// </remarks>
public class StrideGetResolvedPackageVersion : Task
{
    /// <summary>
    /// The project's <c>project.assets.json</c>.
    /// </summary>
    [Required]
    public string AssetsFile { get; set; }

    /// <summary>
    /// The target framework of the build, as the project writes it (the <c>targetAlias</c> of the assets file).
    /// </summary>
    [Required]
    public string TargetFramework { get; set; }

    /// <summary>
    /// The runtime identifier of the build, when it has one: its graph is used instead of the framework's.
    /// </summary>
    public string RuntimeIdentifier { get; set; }

    /// <summary>
    /// The id of the package.
    /// </summary>
    [Required]
    public string PackageId { get; set; }

    /// <summary>
    /// The resolved version, as in the assets file; empty when the graph doesn't hold the package.
    /// </summary>
    [Output]
    public string Version { get; set; }

    public override bool Execute()
    {
        var graph = ProjectAssetsGraph.Load(AssetsFile, TargetFramework, RuntimeIdentifier, Log);
        if (graph == null)
            return true;

        foreach (var library in graph.Elements())
        {
            var key = Name(library).Split('/');
            if (key.Length == 2 && string.Equals(key[0], PackageId, StringComparison.OrdinalIgnoreCase) && (string)Child(library, "type") == "package")
            {
                Version = key[1];
                break;
            }
        }
        return !Log.HasLoggedErrors;
    }
}
