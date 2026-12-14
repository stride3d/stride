// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core;

namespace Stride.VirtualReality;

/// <summary>
/// Whether the VR runtime starts before the graphics device: see <see cref="VirtualRealitySettings.Startup"/>.
/// </summary>
[DataContract]
public enum VRStartup
{
    /// <summary>
    /// The VR runtime starts when the graphics compositor turns VR on, on the device the game already has.
    /// </summary>
    Off,

    /// <summary>
    /// The VR runtime starts before the device. When there is no runtime or no headset, the game runs without VR.
    /// </summary>
    [Display("If available")]
    IfAvailable,

    /// <summary>
    /// The VR runtime starts before the device. When there is no runtime or no headset, the game stops with an error.
    /// </summary>
    Required,
}
