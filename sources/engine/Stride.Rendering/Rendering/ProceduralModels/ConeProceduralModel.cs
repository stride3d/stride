// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;

using Stride.Core;
using Stride.Graphics;
using Stride.Graphics.GeometricPrimitives;

namespace Stride.Rendering.ProceduralModels
{
    /// <summary>
    /// Describes how to generate a cone.
    /// </summary>
    /// <remarks>
    /// You can use this class to generate a 3D model of a cone procedurally using your own parameters.
    /// </remarks>
    /// <example>
    /// <code>
    /// var modelDescriptor = new ConeProceduralModel(1f, 0.5f);
    /// Entity.Get&lt;ModelComponent&gt;().Model = modelDescriptor.Generate(Services);
    /// </code>
    /// </example>
    [DataContract("ConeProceduralModel")]
    [Display("Cone")]
    public class ConeProceduralModel : PrimitiveProceduralModelBase
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="ConeProceduralModel"/> class with the hgith of 1, radius of 0.5 and a tessellation factor of 16.
        /// </summary>
        public ConeProceduralModel() : this(1f, 0.5f) { }
        
        /// <summary>
        /// Initializes a new instance of the <see cref="ConeProceduralModel"/> class with a height, radius and an optional tessellation factor.
        /// </summary>
        /// <param name="height">Height of the cone.</param>
        /// <param name="radius">Radius of the cone's base.</param>
        /// <param name="tessellation">Tessellation factor of the cone's base.</param>
        public ConeProceduralModel(float height, float radius, int tessellation = 16)
        {
            Height = height;
            Radius = radius;
            Tessellation = tessellation;
        }

        /// <summary>
        /// Gets or sets the height.
        /// </summary>
        /// <userdoc>The height of the cone.</userdoc>
        [DataMember(10)]
        [DefaultValue(1.0f)]
        public float Height { get; set; }

        /// <summary>
        /// Gets or sets the radius of the cone's base.
        /// </summary>
        /// <userdoc>The radius of the cone's base.</userdoc>
        [DataMember(20)]
        [DefaultValue(0.5f)]
        public float Radius { get; set; }

        /// <summary>
        /// Gets or sets the tessellation factor (default: 16). The higher the value, the smoother the cone will be.
        /// </summary>
        /// <userdoc>The tessellation of the cone. That is the number of polygons composing it. The higher the value, the smoother the cone will be.</userdoc>
        [DataMember(30)]
        [DefaultValue(16)]
        public int Tessellation { get; set; }

        protected override GeometricMeshData<VertexPositionNormalTexture> CreatePrimitiveMeshData()
        {
            return GeometricPrimitive.Cone.New(Radius, Height, Tessellation, UvScale.X, UvScale.Y);
        }
    }
}
