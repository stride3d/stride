// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;

using Stride.Core;
using Stride.Graphics;
using Stride.Graphics.GeometricPrimitives;

namespace Stride.Rendering.ProceduralModels
{
    /// <summary>
    /// Describes how to generate a torus.
    /// </summary>
    /// <remarks>
    /// You can use this class to generate a 3D model of a torus (commonly refered to as a donut) procedurally using your own parameters.
    /// </remarks>
    /// <example>
    /// <code>
    /// var modelDescriptor = new TorusProceduralModel(0.5f, 0.1f);
    /// Entity.Get<ModelComponent>().Model = modelDescriptor.Generate(Services);
    /// </code>
    /// </example>
    [DataContract("TorusProceduralModel")]
    [Display("Torus")]
    public class TorusProceduralModel : PrimitiveProceduralModelBase
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="TorusProceduralModel"/> class with a radius of 0.375, thickness of 0.125 and tessellation factor of 32.
        /// </summary>
        public TorusProceduralModel() : this(0.375f, 0.125f) { }
        
        /// <summary>
        /// Initializes a new instance of the <see cref="TorusProceduralModel"/> class with a radius, thickness and an optional tessellation factor.
        /// </summary>
        /// <para name="radius">Radius of the torus.</para>
        /// <para name="radius">Thickness of the torus.</para>
        /// <para name="radius">Tessellation factor of the torus.</para>
        public TorusProceduralModel(float radius, float thickness, int tessellation = 32)
        {
            Radius = radius;
            Thickness = thickness;
            Tessellation = tessellation;
        }

        /// <summary>
        /// Gets or sets the radius of the torus.
        /// </summary>
        /// <userdoc>The major radius of the torus.</userdoc>
        [DataMember(10)]
        [DefaultValue(0.375f)]
        public float Radius { get; set; } = 0.375f;

        /// <summary>
        /// Gets or sets the thickness of the torus. That is the radius of the ring.
        /// </summary>
        /// <userdoc>Thickness of the torus. That is the radius of the ring.</userdoc>
        [DataMember(20)]
        [DefaultValue(0.125f)]
        public float Thickness { get; set; } = 0.125f;

        /// <summary>
        /// Gets or sets the tessellation factor (default: 3). The higher the value, the smoother the torus will be.
        /// </summary>
        /// <userdoc>The tessellation of the torus. That is the number of polygons composing it. The higher the value, the smoother the torus will be.</userdoc>
        [DataMember(30)]
        [DefaultValue(32)]
        public int Tessellation { get; set; } = 32;

        protected override GeometricMeshData<VertexPositionNormalTexture> CreatePrimitiveMeshData()
        {
            return GeometricPrimitive.Torus.New(Radius, Thickness, Tessellation, UvScale.X, UvScale.Y);
        }
    }
}
