// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Core.Assets;
using Stride.Core.Annotations;
using Stride.Core.Reflection;
using Stride.Editor.Preview.View;
using Stride.Editor.Preview;

#nullable enable

namespace Stride.Editor.Annotations;

/// <summary>
/// Annotates a type that implements an asset preview.
/// </summary>
/// <remarks>
/// A preview deriving from another one does not serve its base's asset type.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public abstract class AssetPreviewAttribute : Attribute
{
    /// <summary>
    /// The asset type described by this attribute.
    /// </summary>
    public abstract Type AssetType { get; }
}

/// <inheritdoc />
// The usage is read from the attribute's own class, not from its base
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
[BaseTypeRequired(typeof(IAssetPreview))]
public sealed class AssetPreviewAttribute<TAsset> : AssetPreviewAttribute
    where TAsset : Asset
{
    /// <inheritdoc />
    public override Type AssetType => typeof(TAsset);
}

