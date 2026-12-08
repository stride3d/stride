// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Rendering.Compositing;

namespace Stride.VirtualReality;

/// <summary>
/// The VR headset settings of a <see cref="ForwardRenderer"/>, <c>renderer.VRSettings</c>.
/// </summary>
public static class ForwardRendererVRExtensions
{
    extension(ForwardRenderer renderer)
    {
        /// <summary>
        /// Gets or sets the <see cref="VRHeadsetProvider"/> of the renderer's <see cref="ForwardRenderer.VirtualReality"/>; getting it sets a disabled one when the renderer has none.
        /// </summary>
        /// <exception cref="InvalidOperationException">The renderer has another kind of <see cref="VirtualRealityProvider"/>.</exception>
        public VRHeadsetProvider VRSettings
        {
            get => renderer.VirtualReality switch
            {
                VRHeadsetProvider headset => headset,
                null => (VRHeadsetProvider)(renderer.VirtualReality = new VRHeadsetProvider()),
                var other => throw new InvalidOperationException($"The renderer's {nameof(ForwardRenderer.VirtualReality)} is a {other.GetType().Name}, not a {nameof(VRHeadsetProvider)}."),
            };
            set => renderer.VirtualReality = value;
        }
    }
}
