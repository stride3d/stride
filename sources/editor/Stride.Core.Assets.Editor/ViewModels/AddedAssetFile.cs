// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Assets.Presentation.ViewModels;

namespace Stride.Core.Assets.Editor.ViewModels;

/// <summary>
/// What became of an asset file given to <see cref="SessionViewModel.AddAssetFilesAsync"/>.
/// </summary>
/// <param name="Path">The path of the file, as it was given.</param>
/// <param name="Asset">The asset of the file in the session, or <c>null</c> if it could not be added.</param>
/// <param name="Error">Why the asset could not be added, or <c>null</c>.</param>
internal sealed record AddedAssetFile(string Path, AssetViewModel? Asset, string? Error);
