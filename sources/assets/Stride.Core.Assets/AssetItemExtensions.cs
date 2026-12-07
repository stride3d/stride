// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Core.Assets;

public static class AssetItemExtensions
{
    /// <summary>
    /// Gets the asset filename relative to its .csproj file for <see cref="IProjectAsset"/>.
    /// </summary>
    /// <param name="assetItem">The asset item.</param>
    /// <returns></returns>
    public static string GetProjectInclude(this AssetItem assetItem)
    {
        var assetFullPath = assetItem.FullPath;
        var projectFullPath = (assetItem.Package?.Container as SolutionProject)?.FullPath;
        return assetFullPath.MakeRelative(projectFullPath.GetFullDirectory()).ToOSPath();
    }
}
