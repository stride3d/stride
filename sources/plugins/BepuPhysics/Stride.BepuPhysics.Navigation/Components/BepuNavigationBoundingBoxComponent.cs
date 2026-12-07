// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.BepuPhysics.Navigation.Processors;
using Stride.Core;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Engine.Design;
using System.Numerics;

namespace Stride.BepuPhysics.Navigation.Components;

/// <summary>
/// A box, scaled by the owning entity, that limits the area in which navigation meshes are generated.
/// </summary>
[DefaultEntityComponentProcessor(typeof(RecastDynamicMeshProcessor), ExecutionMode = ExecutionMode.Runtime)]
[ComponentCategory("Bepu")]
[Display("Navigation bounding box")]
[DataContract("BepuNavigationBoundingBoxComponent")]
public class BepuNavigationBoundingBoxComponent : EntityComponent, IEntityComponentBounds
{
#warning right now this is unimplemented, but when we end up looking into a way to configure navigation, we should compare bounding-box based to unity's hierarchy/filter

    /// <summary>
    /// The half extent of the box on each axis.
    /// </summary>
    [DataMember(0)]
    public Vector3 Size { get; set; } = Vector3.One;

    /// <inheritdoc />
    [DataMemberIgnore]
    public BoundingBox LocalBounds => new(-Size, Size);
}
