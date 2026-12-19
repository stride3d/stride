// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Diagnostics.CodeAnalysis;
using System.IO;
using Stride.Core.Extensions;
using Stride.Core.Solutions;

namespace Stride.Core.Assets;

internal partial class PackageSessionHelper
{
    // Not used since Xenko 3.1 anymore, so doesn't apply to Stride
    private static readonly string[] SolutionPackageIdentifier = ["XenkoPackage", "SiliconStudioPackage"];

    /// <summary>
    /// Gets the Stride version a solution or a project references, read from its files without MSBuild or a restore.
    /// </summary>
    public static PackageVersion? GetPackageVersion(string fullPath)
    {
        try
        {
            // A project opened on its own: a .csproj, or a .sdpkg, which the session loads with the .csproj next to it (Package.LoadProject).
            // Else the C# projects of the solution
            var extension = Path.GetExtension(fullPath);
            var projectPaths = extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ? [fullPath]
                : extension.Equals(".sdpkg", StringComparison.OrdinalIgnoreCase) ? [Path.ChangeExtension(fullPath, ".csproj")]
                : Solution.FromFile(fullPath).Projects
                    .Where(project => project.TypeGuid == KnownProjectTypeGuid.CSharp || project.TypeGuid == KnownProjectTypeGuid.CSharpLegacy)
                    .Select(project => project.FullPath);

            foreach (var projectPath in projectPaths)
            {
                // The restored version, or the one written in the project when edited since its restore
                if (ProjectVersionReader.ReadVersion(projectPath, "Stride.Engine", "Xenko.Engine") is { } version
                    && PackageVersion.TryParse(version, out var packageVersion))
                {
                    return packageVersion;
                }
            }
        }
        catch (Exception e)
        {
            e.Ignore();
        }

        return null;
    }

    internal static bool IsPackage(Project project)
    {
        return IsPackage(project, out _);
    }

    internal static bool IsPackage(Project project, [MaybeNullWhen(false)] out string packagePathRelative)
    {
        packagePathRelative = null;
        if (project.IsSolutionFolder)
        {
            foreach (var solutionPackageIdentifier in SolutionPackageIdentifier)
            {
                if (project.Sections.Contains(solutionPackageIdentifier))
                {
                    var propertyItem = project.Sections[solutionPackageIdentifier].Properties.FirstOrDefault();
                    if (propertyItem != null)
                    {
                        packagePathRelative = propertyItem.Name;
                        return true;
                    }
                }
            }
        }
        return false;
    }

    internal static void RemovePackageSections(Project project)
    {
        if (project.IsSolutionFolder)
        {
            foreach (var solutionPackageIdentifier in SolutionPackageIdentifier)
                project.Sections.Remove(solutionPackageIdentifier);
        }
    }
}
