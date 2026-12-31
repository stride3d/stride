// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Rendering;
using Stride.Rendering.Compositing;
using System.Numerics;

namespace Stride.Engine.Tests;

/// <summary>
/// Two views side by side in a frame of the size of the back buffer: a headset that needs no runtime.
/// </summary>
internal sealed class SideBySideViews : VirtualRealityProvider
{
    private Size2 frameSize;

    /// <summary>
    /// The distance between the eyes. By default, the one of a person, 6 cm.
    /// </summary>
    public float EyeDistance { get; init; } = 0.06f;

    /// <summary>
    /// The view matrix of the point between the eyes. By default, at the origin, looking down -Z.
    /// </summary>
    public Matrix4x4 HeadView { get; init; } = Matrix4x4.Identity;

    /// <summary>
    /// The view matrices of the left and right eyes, as last computed.
    /// </summary>
    public Matrix4x4[] ViewMatrices { get; } = new Matrix4x4[2];

    /// <summary>
    /// The projection matrix of both eyes, as last computed.
    /// </summary>
    public Matrix4x4 ProjectionMatrix { get; private set; }

    public override int ViewCount => 2;

    public override Size2 FrameSize => frameSize;

    protected internal override void Initialize(RenderContext context, CameraComponent camera)
    {
        var backBuffer = context.GraphicsDevice.Presenter.BackBuffer;
        frameSize = new Size2(backBuffer.Width, backBuffer.Height);
    }

    protected internal override void ComputeViews(RenderContext context, CameraComponent camera, Span<Matrix4x4> viewMatrices, Span<Matrix4x4> projectionMatrices)
    {
        ProjectionMatrix = Matrix4x4.CreatePerspectiveFieldOfView(MathUtil.PiOverTwo, frameSize.Width / 2.0f / frameSize.Height, camera.NearClipPlane, camera.FarClipPlane);
        for (var i = 0; i < 2; i++)
        {
            ViewMatrices[i] = HeadView * Matrix4x4.CreateTranslation(i == 0 ? EyeDistance / 2 : -EyeDistance / 2, 0, 0);
            viewMatrices[i] = ViewMatrices[i];
            projectionMatrices[i] = ProjectionMatrix;
        }
    }

    protected internal override void Submit(RenderDrawContext drawContext, Texture frame)
    {
    }
}
