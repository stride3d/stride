// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;

using Stride.Core;
using Stride.Graphics;
using Stride.Graphics.GeometricPrimitives;

namespace Stride.Rendering.ProceduralModels
{
    /// <summary>
    /// Describes how to generate a utah teapot model.
    /// </summary>
    /// <remarks>
    /// You can use this class to generate a 3D model of an utah teapot procedurally using your own parameters.
    /// 
    /// This model has been historically used as a test for 3D applications and doesn't serve much use for typical games, aside from being a placeholder or an easter egg. For more information, see wikipedia: https://en.wikipedia.org/wiki/Utah_teapot.
    /// </remarks>
    /// <example>
    /// <code>
    /// var modelDescriptor = new TeapotProceduralModel();
    /// Entity.Get&lt;ModelComponent&gt;().Model = modelDescriptor.Generate(Services);
    /// </code>
    /// </example>
    [DataContract("TeapotProceduralModel")]
    [Display("Teapot")]
    public class TeapotProceduralModel : PrimitiveProceduralModelBase
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="TeapotProceduralModel"/> class with the size of 1 and tessellation factor of 8.
        /// </summary>
        public TeapotProceduralModel() : this(1f) { }
        
        /// <summary>
        /// Initializes a new instance of the <see cref="TeapotProceduralModel"/> class with a size and an optional tessellation factor.
        /// </summary>
        /// <param name="size">Size of the model.</param>
        /// <param name="tessellation">Tessellation factor of the model.</param>
        public TeapotProceduralModel(float size, int tessellation = 8)
        {
            Size = size;
            Tessellation = tessellation;
        }

        /// <summary>
        /// Gets or sets the size of the teapot.
        /// </summary>
        /// <userdoc>The size of the teapot.</userdoc>
        [DataMember(10)]
        [DefaultValue(1.0f)]
        public float Size { get; set; }

        /// <summary>
        /// Gets or sets the tessellation factor (default: 8). The higher the value, the smoother the teapot will be.
        /// </summary>
        /// <userdoc>The tessellation of the teapot. That is the number of polygons composing it. The higher the value, the smoother the teapot will be.</userdoc>
        [DataMember(20)]
        [DefaultValue(8)]
        public int Tessellation { get; set; }

        protected override GeometricMeshData<VertexPositionNormalTexture> CreatePrimitiveMeshData()
        {
            return GeometricPrimitive.Teapot.New(Size, Tessellation, UvScale.X, UvScale.Y);
        }
    }
}
