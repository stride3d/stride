// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Core;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using System.Numerics;

namespace Stride.Rendering.Compositing;

/// <summary>
/// Gives a <see cref="ForwardRenderer"/> the views of its camera for each eye, to draw side by side in one frame,
/// and takes the frame once they are drawn, for example to submit it to a headset.
/// </summary>
/// <remarks>
/// The <c>Stride.VirtualReality</c> package implements it. A <see cref="ForwardRenderer"/> supports 2 views (stereo) or none.
/// </remarks>
[DataContract(Inherited = true)]
public abstract class VirtualRealityProvider
{
    /// <summary>
    /// Gets the number of views of this frame: 2 for stereo, or 0 when there is nothing to render to, and the renderer draws its single view.
    /// </summary>
    [DataMemberIgnore]
    public abstract int ViewCount { get; }

    /// <summary>
    /// Gets the size of the frame that holds the views side by side.
    /// </summary>
    [DataMemberIgnore]
    public abstract Size2 FrameSize { get; }

    /// <summary>
    /// Gets whether the renderer also copies the frame to its output, as a mirror on the desktop.
    /// </summary>
    [DataMemberIgnore]
    public virtual bool CopyToOutput => true;

    /// <summary>
    /// Called by the renderer before its first frame with this provider, for example to start the device.
    /// </summary>
    /// <param name="context">The render context.</param>
    /// <param name="camera">The camera the renderer draws, or <see langword="null"/>.</param>
    protected internal virtual void Initialize(RenderContext context, CameraComponent camera)
    {
    }

    /// <summary>
    /// Called by the renderer when it is destroyed or stops using this provider, for example to give the camera back its own matrices.
    /// </summary>
    protected internal virtual void Destroy()
    {
    }

    /// <summary>
    /// Computes the view and projection matrices of each view from the camera, once per frame before the renderer collects.
    /// </summary>
    /// <param name="context">The render context.</param>
    /// <param name="camera">The camera the renderer draws.</param>
    /// <param name="viewMatrices">Receives the view matrix of each view, <see cref="ViewCount"/> of them.</param>
    /// <param name="projectionMatrices">Receives the projection matrix of each view, <see cref="ViewCount"/> of them.</param>
    protected internal abstract void ComputeViews(RenderContext context, CameraComponent camera, Span<Matrix4x4> viewMatrices, Span<Matrix4x4> projectionMatrices);

    /// <summary>
    /// Takes the frame once every view is drawn into it, for example to submit it to the headset.
    /// </summary>
    /// <param name="drawContext">The draw context.</param>
    /// <param name="frame">The frame, of <see cref="FrameSize"/>, with the views side by side.</param>
    protected internal abstract void Submit(RenderDrawContext drawContext, Texture frame);
}
