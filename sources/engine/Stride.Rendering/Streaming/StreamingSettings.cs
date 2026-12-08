// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Stride.Core;
using Stride.Core.Annotations;
using Stride.Data;

namespace Stride.Streaming
{
    [DataContract]
    [Display("Streaming")]
    public sealed class StreamingSettings : Configuration
    {
        /// <summary>
        /// Gets or sets a value indicating whether resource streaming should be disabled.
        /// </summary>
        /// <userdoc>
        /// Enable streaming
        /// </userdoc>
        /// <seealso cref="Games.GameSystemBase.Enabled"/>
        [DataMember]
        [DefaultValue(true)]
        public bool Enabled { get; set; } = true;

        /// <inheritdoc cref="StreamingManager.ManagerUpdatesInterval"/>
        /// <userdoc>
        /// How frequently Stride updates the streaming. Smaller intervals mean the streaming system reacts faster, but use more CPU and cause more memory fluctuations.
        /// </userdoc>
        /// <seealso cref="StreamingManager.ManagerUpdatesInterval"/>
        [DataMember]
        [Display("Update interval")]
        [DataMemberRange(minimum: 0.001, decimalPlaces: 3)]
        public TimeSpan ManagerUpdatesInterval { get; set; } = TimeSpan.FromMilliseconds(33);

        /// <inheritdoc cref="StreamingManager.MaxResourcesPerUpdate"/>
        /// <userdoc>
        /// The maximum number of textures loaded or unloaded per streaming update. Higher numbers reduce pop-in but might slow down the framerate.
        /// </userdoc>
        /// <seealso cref="StreamingManager.MaxResourcesPerUpdate"/>
        [DataMember]
        [Display("Max resources per update")]
        [DataMemberRange(minimum: 1, decimalPlaces: 0)]
        [DefaultValue(8)]
        public int MaxResourcesPerUpdate { get; set; } = 8;

        /// <inheritdoc cref="StreamingManager.ResourceLiveTimeout"/>
        /// <userdoc>
        /// How long resources stay loaded after they're no longer used (when the memory budget is exceeded)
        /// </userdoc>
        /// <seealso cref="StreamingManager.ResourceLiveTimeout"/>
        [DataMember]
        [Display("Resource timeout (ms)")]
        [DataMemberRange(minimum: 0, decimalPlaces: 3)]
        public TimeSpan ResourceLiveTimeout { get; set; } = TimeSpan.FromSeconds(8);

        /// <inheritdoc cref="StreamingManager.TargetedMemoryBudget"/>
        /// <userdoc>
        /// When the memory used by streaming exceeds this budget, Stride unloads unused textures. You can increase this to keep more textures loaded when you have memory to spare, and vice versa.
        /// </userdoc>
        /// <seealso cref="StreamingManager.TargetedMemoryBudget"/>
        [DataMember]
        [Display("Memory budget (in MB)")]
        [DataMemberRange(minimum: 0, decimalPlaces: 0)]
        [DefaultValue(512)]
        public int TargetedMemoryBudget { get; set; } = 512;

        /// <summary>
        /// Gets or sets the data that the streamed textures have in flight to the GPU at most, in megabytes: submitted
        /// and not copied yet.
        /// </summary>
        /// <remarks>
        /// The upload of a texture goes in pieces, which the end of each frame submits up to the budget, and at least one
        /// when none is in flight. A lower budget leaves more of the copy engine to the uploads the rendering needs at once;
        /// a higher one loads the textures sooner. Direct3D 12 and Vulkan only: Direct3D 11 and OpenGL upload a texture
        /// whole when they create it.
        /// </remarks>
        /// <userdoc>
        /// The texture data that streaming has on its way to the GPU at most. Lower values keep frames smoother while textures load; higher values load them faster. Direct3D 12 and Vulkan only.
        /// </userdoc>
        [DataMember]
        [Display("Upload budget (in MB)")]
        [DataMemberRange(minimum: 1, decimalPlaces: 0)]
        [DefaultValue(64)]
        public int UploadBudget { get; set; } = 64;
    }
}
