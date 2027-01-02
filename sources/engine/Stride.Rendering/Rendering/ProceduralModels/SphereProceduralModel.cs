// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;

using Stride.Core;
using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Graphics.GeometricPrimitives;

namespace Stride.Rendering.ProceduralModels
{
    /// <summary>
    /// Describes how to generate a sphere.
    /// </summary>
    /// <remarks>
    /// You can use this class to generate a 3D model of a sphere procedurally using your own parameters.
    /// 
    /// The main difference between this descriptor and <see cref="GeoSphereProceduralModel"/> is that this one uses the traditional method of connecting rings of vertices together in order to construct the model.
    /// 
    /// The downside of this method is that the top and bottom rings are more densely populated, resulting in a higher detail in those areas. For a more even result, consider using a <see cref="GeoSphereProceduralModel"/>.
    /// </remarks>
    /// <example>
    /// <code>
    /// var modelDescriptor = new SphereProceduralModel(3f);
    /// Entity.Get&lt;ModelComponent&gt;().Model = modelDescriptor.Generate(Services);
    /// </code>
    /// </example>
    [DataContract("SphereProceduralModel")]
    [Display("Sphere")]
    public class SphereProceduralModel : PrimitiveProceduralModelBase
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="SphereProceduralModel"/> class with a radius of 0.5 and tessellation factor of 16.
        /// </summary>
        public SphereProceduralModel() : this(0.5f) { }

        
        /// <summary>
        /// Initializes a new instance of the <see cref="SphereProceduralModel"/> class with a radius and an optional tessellation factor.
        /// </summary>
        /// <param name="radius">Radius of the sphere.</param>
        /// <param name="tessellation">Tessellation factor of the sphere.</param>
        public SphereProceduralModel(float radius, int tessellation = 16)
        {
            Radius = radius;
            Tessellation = tessellation;
        }
        
        /// <summary>
        /// Gets or sets the radius of the sphere.
        /// </summary>
        /// <userdoc>The radius of the sphere.</userdoc>
        [DataMember(10)]
        [DefaultValue(0.5f)]
        public float Radius { get; set; }

        /// <summary>
        /// Gets or sets the tessellation factor (default: 16). The higher the value, the smoother the sphere will be.
        /// </summary>
        /// <userdoc>The tessellation of the sphere. That is the number of polygons composing it. The higher the value, the smoother the sphere will be.</userdoc>
        [DataMember(20)]
        [DefaultValue(16)]
        public int Tessellation { get; set; }

        protected override GeometricMeshData<VertexPositionNormalTexture> CreatePrimitiveMeshData()
        {
            return GeometricPrimitive.Sphere.New(Radius, Tessellation, UvScale.X, UvScale.Y);
        }
    }
}
