// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;

using Stride.Core;
using Stride.Core.Annotations;
using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Graphics.GeometricPrimitives;
using System.Numerics;

namespace Stride.Rendering.ProceduralModels
{
    /// <summary>
    /// Describes how to generate a cube.
    /// </summary>
    /// <remarks>
    /// You can use this class to generate a 3D model of a cube procedurally using your own parameters.
    /// </remarks>
    /// <example>
    /// <code>
    /// var modelDescriptor = new CubeProceduralModel(10f, 1f, 10f);
    /// Entity.Get&lt;ModelComponent&gt;().Model = modelDescriptor.Generate(Services);
    /// </code>
    /// </example>
    [DataContract("CubeProceduralModel")]
    [Display("Cube")]
    public class CubeProceduralModel : PrimitiveProceduralModelBase
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="CubeProceduralModel"/> class with a 1x1x1 size.
        /// </summary>
        public CubeProceduralModel() : this(Vector3.One) { }

        /// <summary>
        /// Initializes a new instance of the <see cref="CubeProceduralModel"/> class with a size.
        /// </summary>
        /// <param name="sizeX">Size of the cube in the X axis.</param>
        /// <param name="sizeY">Size of the cube in the Y axis.</param>
        /// <param name="sizeZ">Size of the cube in the Z axis.</param>
        public CubeProceduralModel(float sizeX, float sizeY, float sizeZ) : this(new(sizeX, sizeY, sizeZ)) { }
        
        /// <summary>
        /// Initializes a new instance of the <see cref="CubeProceduralModel"/> class with a size.
        /// </summary>
        /// <param name="size">Size of the cube</param>
        public CubeProceduralModel(Vector3 size)
        {
            Size = size;
        }

        /// <summary>
        /// Gets or sets the size of the cube.
        /// </summary>
        /// <userdoc>The size of the cube along the X, Y and Z axis.</userdoc>
        [DataMember(10)]
        public Vector3 Size { get; set; }

        /// <summary>
        /// Gets or sets the number of cuts added along each edge of a face.
        /// </summary>
        /// <remarks>Negative values are treated as 0.</remarks>
        /// <userdoc>The number of cuts added along each edge, splitting every face into a grid, so that the cube can bend when its vertices are deformed.</userdoc>
        [DataMember(20)]
        [DefaultValue(0)]
        [DataMemberRange(minimum: 0, decimalPlaces: 0)]
        public int Subdivisions { get; set; } = 0;

        protected override GeometricMeshData<VertexPositionNormalTexture> CreatePrimitiveMeshData()
        {
            return GeometricPrimitive.Cube.New(Size, UvScale.X, UvScale.Y, subdivisions: Subdivisions);
        }
    }
}
