// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core;
using Stride.Data;

namespace Stride.VirtualReality;

/// <summary>
/// The VR settings of a game that apply before its graphics device is created.
/// </summary>
[DataContract]
[Display("Virtual reality")]
public class VirtualRealitySettings : Configuration
{
    /// <summary>
    /// Whether the VR runtime starts before the graphics device, which is then created on the headset's GPU.
    /// </summary>
    /// <userdoc>
    /// Starts the VR runtime before the graphics device, so that the device is created on the GPU the headset is on. OpenXR on Vulkan needs it. The game can still turn VR on and off in the graphics compositor.
    /// </userdoc>
    [DataMember(10)]
    public VRStartup Startup { get; set; }
}
