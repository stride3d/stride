// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Graphics;

/// <summary>
///   How soon the GPU needs the initial data of a resource.
/// </summary>
/// <remarks>
///   Direct3D 11 uploads the data when it creates the resource, whatever the urgency.
/// </remarks>
internal enum UploadUrgency
{
    /// <summary>
    ///   Before the first submission of the graphics queue that uses the resource.
    /// </summary>
    Frame,

    /// <summary>
    ///   Within the upload budget (<see cref="GraphicsDevice.UploadBudget"/>), such as a texture
    ///   that streaming swaps in once its upload completed. A Command List or a CPU access that uses the resource earlier
    ///   gets it sooner.
    /// </summary>
    Background,
}

public partial class GraphicsDevice
{
    /// <summary>
    ///   The bytes the background uploads (<see cref="UploadUrgency.Background"/>) have in flight at most, submitted and
    ///   not completed, unless a single piece is larger. The end of each frame submits pieces up to it, so a copy queue
    ///   slower than the frames holds no more. Streaming sets it from <c>StreamingSettings.UploadBudget</c>.
    /// </summary>
    internal long UploadBudget = 64 << 20;
}
