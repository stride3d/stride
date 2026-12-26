// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;

using Stride.Core;
using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Graphics.GeometricPrimitives;
using System.Numerics;

namespace Stride.Rendering.ProceduralModels
{
    /// <summary>
    /// Describes how to generate a plane.
    /// </summary>
    /// <remarks>
    /// You can use this class to generate a 3D model of a plane procedurally using your own parameters.
    /// </remarks>
    /// <example>
    /// <code>
    /// var modelDescriptor = new PlaneProceduralModel(10f, 10f);
    /// Entity.Get&lt;ModelComponent&gt;().Model = modelDescriptor.Generate(Services);
    /// </code>
    /// </example>
    [DataContract("PlaneProceduralModel")]
    [Display("Plane")]
    public class PlaneProceduralModel : PrimitiveProceduralModelBase
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="PlaneProceduralModel"/> class with a size of 1x1 using the <seee cref="NormalDirection.UpY"/> normal direction.
        /// </summary>
        public PlaneProceduralModel() : this(Vector2.One) { }
        
        /// <summary>
        /// Initializes a new instance of the <see cref="PlaneProceduralModel"/> class with a size and an optional normal direction.
        /// </summary>
        /// <param name="sizeX">Size of the plane in the X axis.</param>
        /// <param name="sizeY">Size of the plane in the Y axis.</param>
        /// <param name="normal">Normal direction of the plane.</param>
        public PlaneProceduralModel(float sizeX, float sizeY, NormalDirection normal = NormalDirection.UpY) : this (new(sizeX, sizeY), normal) { }

        /// <summary>
        /// Initializes a new instance of the <see cref="PlaneProceduralModel"/> class with a size and an optional normal direction.
        /// </summary>
        /// <param name="size">Size of the plane.</param>
        /// <param name="normal">Normal direction of the plane.</param>
        public PlaneProceduralModel(Vector2 size, NormalDirection normal = NormalDirection.UpY)
        {
            Size = size;
            Normal = normal;
        }

        /// <summary>
        /// Gets or sets the size of the plane.
        /// </summary>
        /// <userdoc>The size of the plane.</userdoc>
        [DataMember(10)]
        [Display("Size")]
        public Vector2 Size { get; set; } = new Vector2(1.0f);

        /// <summary>
        /// Gets or sets the tessellation of the plane.
        /// </summary>
        /// <userdoc>The tessellation of the plane along the X/Y axis. That is the number polygons the plane is made of.</userdoc>
        [DataMember(20)]
        [Display("Tessellation")]
        public Int2 Tessellation { get; set; } = new Int2(1);

        /// <summary>
        /// Gets or sets the normal direction of the plane.
        /// </summary>
        /// <userdoc>Direction of the normal of the plane. This changes the default orientation of the plane.</userdoc>
        [DataMember(40)]
        [DefaultValue(NormalDirection.UpY)]
        [Display("Normal")]
        public NormalDirection Normal { get; set; } = NormalDirection.UpY;

        /// <summary>
        /// Gets or sets a value indicating if the plane should have a back face.
        /// </summary>
        /// <userdoc>When enabled, the plane will be generated with a back face.</userdoc>
        [DataMember(50)]
        [DefaultValue(false)]
        [Display("Back Face")]
        public bool GenerateBackFace { get; set; }

        protected override GeometricMeshData<VertexPositionNormalTexture> CreatePrimitiveMeshData()
        {
            return GeometricPrimitive.Plane.New(Size.X, Size.Y, Tessellation.X, Tessellation.Y, UvScale.X, UvScale.Y, GenerateBackFace, false, Normal);
        }
    }
}
