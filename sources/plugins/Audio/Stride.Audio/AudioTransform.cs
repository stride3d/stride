// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Mathematics;
using System.Numerics;

namespace Stride.Audio
{
    /// <summary>
    /// The world matrix that the audio layer gets for a listener or an emitter.
    /// </summary>
    internal static class AudioTransform
    {
        /// <summary>
        /// Builds the world matrix of a position and an orientation.
        /// </summary>
        /// <remarks>
        /// The audio layer takes distances and directions from this matrix and inverts it, so it holds no scale.
        /// </remarks>
        public static Matrix4x4 Create(Vector3 position, Vector3 forward, Vector3 up)
        {
            // Rows as in the world matrix of an entity: right, up, forward (its Z axis) and position.
            var right = Vector3.NormalizeSafe(Vector3.Cross(up, forward));
            up = Vector3.Cross(forward, right);
            return new Matrix4x4(
                right.X, right.Y, right.Z, 0,
                up.X, up.Y, up.Z, 0,
                forward.X, forward.Y, forward.Z, 0,
                position.X, position.Y, position.Z, 1);
        }
    }
}
