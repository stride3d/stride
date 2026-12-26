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
    /// Describes how to generate a cylinder.
    /// </summary>
    /// <remarks>
    /// You can use this class to generate a 3D model of a cylinder procedurally using your own parameters.
    /// </remarks>
    /// <example>
    /// <code>
    /// var modelDescriptor = new CylinderProceduralModel(1f, 0.5f);
    /// Entity.Get&lt;ModelComponent&gt;().Model = modelDescriptor.Generate(Services);
    /// </code>
    /// </example>
    [DataContract("CylinderProceduralModel")]
    [Display("Cylinder")]
    public class CylinderProceduralModel : PrimitiveProceduralModelBase
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="CylinderProceduralModel"/> class with a height of 1, radius of 0.5 and tessellation factor of 32.
        /// </summary>
        public CylinderProceduralModel() : this(1f, 0.5f) { }
        
        /// <summary>
        /// Initializes a new instance of the <see cref="CylinderProceduralModel"/> class with a height, radius and an optional tessellation factor.
        /// </summary>
        /// <param name="height">Height of the cylinder.</param>
        /// <param name="radius">Radius of the cylinder.</param>
        /// <param name="tessellation">Tessellation factor of the cylinder.</param>
        public CylinderProceduralModel(float height, float radius, int tessellation = 32)
        {
            Height = height;
            Radius = radius;
            Tessellation = tessellation;
        }

        /// <summary>
        /// Gets or sets the height.
        /// </summary>
        /// <userdoc>The height of the cylinder.</userdoc>
        [DataMember(10)]
        [DefaultValue(1.0f)]
        public float Height { get; set; }

        /// <summary>
        /// Gets or sets the radius of the cylinder.
        /// </summary>
        /// <userdoc>The radius of the cylinder.</userdoc>
        [DataMember(20)]
        [DefaultValue(0.5f)]
        public float Radius { get; set; }

        /// <summary>
        /// Gets or sets the tessellation factor (default: 32). The higher the value, the smoother the cylinder will be.
        /// </summary>
        /// <userdoc>The tessellation of the cylinder. That is the number of polygons composing it. The higher the value, the smoother the cylinder will be.</userdoc>
        [DataMember(30)]
        [DefaultValue(32)]
        public int Tessellation { get; set; }

        /// <summary>
        /// Gets or sets the number of vertex rings added along the height of the side.
        /// </summary>
        /// <remarks>Negative values are treated as 0.</remarks>
        /// <userdoc>The number of rings added along the height of the cylinder, so that it can bend when its vertices are deformed.</userdoc>
        [DataMember(40)]
        [DefaultValue(0)]
        [DataMemberRange(minimum: 0, decimalPlaces: 0)]
        public int HeightRings { get; set; } = 0;

        protected override GeometricMeshData<VertexPositionNormalTexture> CreatePrimitiveMeshData()
        {
            return GeometricPrimitive.Cylinder.New(Height, Radius, Tessellation, UvScale.X, UvScale.Y, heightRings: HeightRings);
        }
    }
}
