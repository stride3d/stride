// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;

using Stride.Core;
using Stride.Graphics;
using Stride.Graphics.GeometricPrimitives;

namespace Stride.Rendering.ProceduralModels
{
    /// <summary>
    /// Describes how to generate a geodesic polyhedron sphere.
    /// </summary>
    /// <remarks>
    /// You can use this class to generate a 3D model of a geometric sphere procedurally using your own parameters.
    /// 
    /// A geodesic polyhedron is a type of sphere constructed from an octahedron, which is then subdivided by adding vertices on each of its faces, that then get smoothed over in order to create a sphere-like shape.
    /// 
    /// What this means in practice is that every vertex is evenly spaced from each other, which produces a better looking result at the cost of making it more difficult to modify the mesh.
    /// 
    /// As an alternative, you can use <see cref="SphereProceduralModel"/> which creates its model using a more traditional method of creating rings and connecting them together. This has the downside of making the mesh more dense at the bottom and top.
    /// </remarks>
    /// <example>
    /// <code>
    /// var modelDescriptor = new GeoSphereProceduralModel(3f, 5);
    /// Entity.Get&lt;ModelComponent&gt;().Model = modelDescriptor.Generate(Services);
    /// </code>
    /// </example>
    [DataContract("GeoSphereProceduralModel")]
    [Display("GeoSphere")]
    public class GeoSphereProceduralModel : PrimitiveProceduralModelBase
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="GeoSphereProceduralModel"/> class with a radius of 0.5f and tessellation factor of 3.
        /// </summary>
        public GeoSphereProceduralModel() : this(0.5f) { }
        
        /// <summary>
        /// Initializes a new instance of the <see cref="GeoSphereProceduralModel"/> class with a radius and tessellation factor.
        /// </summary>
        /// <param name="radius">Radius of the sphere.</param>
        /// <param name="tessellation">Tessellation factor of the sphere.</param>
        public GeoSphereProceduralModel(float radius, int tessellation = 3)
        {
            Radius = radius;
            Tessellation = tessellation;
        }

        /// <summary>
        /// Gets or sets the radius of the geosphere.
        /// </summary>
        /// <userdoc>The radius of the geosphere.</userdoc>
        [DataMember(10)]
        [DefaultValue(0.5f)]
        public float Radius { get; set; }

        /// <summary>
        /// Gets or sets the tessellation factor (default: 3). The higher the value, the smoother the sphere will be.
        /// </summary>
        /// <userdoc>The tessellation of the geosphere. That is the number of polygons composing it. The higher the value, the smoother the sphere will be.</userdoc>
        [DataMember(20)]
        [DefaultValue(3)]
        public int Tessellation { get; set; }

        protected override GeometricMeshData<VertexPositionNormalTexture> CreatePrimitiveMeshData()
        {
            return GeometricPrimitive.GeoSphere.New(Radius, Tessellation, UvScale.X, UvScale.Y);
        }
    }
}
