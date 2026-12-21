// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;

using Stride.Core;
using Stride.Core.Annotations;
using Stride.Graphics;
using Stride.Graphics.GeometricPrimitives;

namespace Stride.Rendering.ProceduralModels
{
    /// <summary>
    /// Describes how to generate a capsule.
    /// </summary>
    /// <remarks>
    /// You can use this class to generate a 3D model of a capsule procedurally using your own parameters.
    /// </remarks>
    /// <example>
    /// <code>
    /// var modelDescriptor = new CapsuleProceduralModel(1f, 0.5f);
    /// Entity.Get&lt;ModelComponent&gt;().Model = modelDescriptor.Generate(Services);
    /// </code>
    /// </example>
    [DataContract("CapsuleProceduralModel")]
    [Display("Capsule")]
    public class CapsuleProceduralModel : PrimitiveProceduralModelBase
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="CapsuleProceduralModel"/> class with the length of 0.5, radius of 0.5 and a tessellation factor of 8.
        /// </summary>
        public CapsuleProceduralModel() : this(1f, 0.5f) { }

        /// <summary>
        /// Initializes a new instance of the <see cref="CapsuleProceduralModel"/> class with a length, radius and an optional tessellation factor.
        /// </summary>
        /// <param name="length">Length of the capsule (distance between the centers of two extermity spheres).</param>
        /// <param name="radius">Radius of the capsule.</param>
        /// <param name="tessellation">The tessellation factor of the capsule.</param>
        public CapsuleProceduralModel(float length, float radius, int tessellation = 8)
        {
            Length = length;
            Radius = radius;
            Tessellation = tessellation;
        }

        /// <summary>
        /// Gets or sets the length.
        /// </summary>
        /// <remarks>
        /// Length is the distance between the center of two extermity spheres and <b>not</b> the total height. The actual height is equal to length + 2 * Radius
        /// </remarks>
        /// <value>The length.</value>
        /// <userdoc>The length of the capsule. That is the distance between the center of two extremity spheres.</userdoc>
        [DataMember(10)]
        [DefaultValue(1f)]
        public float Length { get; set; }

        /// <summary>
        /// Gets or sets the radius of the base of the Capsule.
        /// </summary>
        /// <value>The radius.</value>
        /// <userdoc>The radius of the capsule.</userdoc>
        [DataMember(20)]
        [DefaultValue(0.5f)]
        public float Radius { get; set; }

        /// <summary>
        /// Gets or sets the tessellation factor (default: 8). The higher the value, the smoother the capsule will be.
        /// </summary>
        /// <userdoc>The tessellation of the capsule. That is the number of polygons composing it. The higher the value, the smoother the capsule will be.</userdoc>
        [DataMember(30)]
        [DefaultValue(8)]
        public int Tessellation { get; set; }

        /// <summary>
        /// Gets or sets the number of vertex rings added along the length, between the two hemispheres.
        /// </summary>
        /// <remarks>Negative values are treated as 0.</remarks>
        /// <userdoc>The number of rings added along the straight part of the capsule, so that it can bend when its vertices are deformed.</userdoc>
        [DataMember(40)]
        [DefaultValue(0)]
        [DataMemberRange(minimum: 0, decimalPlaces: 0)]
        public int LengthRings { get; set; } = 0;

        protected override GeometricMeshData<VertexPositionNormalTexture> CreatePrimitiveMeshData()
        {
            return GeometricPrimitive.Capsule.New(Length, Radius, Tessellation, UvScale.X, UvScale.Y, lengthRings: LengthRings);
        }
    }
}
