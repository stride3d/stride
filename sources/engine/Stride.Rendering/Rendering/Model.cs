// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;

using Stride.Core;
using Stride.Core.Annotations;
using Stride.Core.Collections;
using Stride.Core.Mathematics;
using Stride.Core.Serialization;
using Stride.Core.Serialization.Contents;
using Stride.Graphics;
using Stride.Graphics.Data;

using Buffer = Stride.Graphics.Buffer;

namespace Stride.Rendering
{
    /// <summary>
    /// A collection of <see cref="Mesh"/>es, each of which has a LOD level (<see cref="Mesh.LodLevel"/>).
    /// Each view draws only the meshes of one level, which the Screen size of the model in that view picks from <see cref="LodScreenSizes"/>.
    /// A view does not draw the model when that Screen size is below <see cref="CullScreenSize"/>.
    /// </summary>
    /// <remarks>
    /// The Screen size is the projected diameter of the bounding sphere of the model, divided by the height of the view.
    /// </remarks>
    [ReferenceSerializer, DataSerializerGlobal(typeof(ReferenceSerializer<Model>), Profile = "Content")]
    [ContentSerializer(typeof(DataContentSerializer<Model>))]
    [DataContract]
    public class Model : IEnumerable
    {
        private Model parent;

        /// <summary>
        /// Gets the views.
        /// </summary>
        /// <value>
        /// The views.
        /// </value>
        [MemberCollection(NotNullItems = true)]
        public IList<Model> Children { get; set; }

        /// <summary>
        /// Gets the materials.
        /// </summary>
        /// <value>
        /// The materials.
        /// </value>
        [MemberCollection(NotNullItems = true)]
        public List<MaterialInstance> Materials { get; } = new();

        /// <summary>
        /// Gets the meshes.
        /// </summary>
        /// <value>
        /// The meshes.
        /// </value>
        [MemberCollection(NotNullItems = true)]
        public List<Mesh> Meshes { get; set; } = new();

        /// <summary>
        /// Gets the Screen sizes at which the LOD levels change, in descending order.
        /// </summary>
        /// <value>
        /// Entry <c>i</c> is the Screen size below which the model changes from level <c>i</c> to level <c>i + 1</c>.
        /// When the list is empty, the model always draws level 0.
        /// </value>
        [DataMember]
        public List<float> LodScreenSizes { get; } = new();

        /// <summary>
        /// Gets or sets the Screen size below which the model is not drawn.
        /// </summary>
        /// <value>
        /// The Cull size, or 0 (default) to draw the model at every Screen size.
        /// </value>
        /// <remarks>
        /// Each instance of an instanced model has its own Screen size. Instances which only the GPU knows are all drawn
        /// at level 0, or at the forced level, and are never culled.
        /// </remarks>
        [DataMember]
        [DefaultValue(0f)]
        public float CullScreenSize { get; set; }

        /// <summary>
        /// Gets or sets the hierarchy definition, which describes nodes name, default transformation and hierarchical parent.
        /// </summary>
        /// <value>
        /// The hierarchy, which describes nodes name, default transformation and hierarchical parent.
        /// </value>
        public Skeleton Skeleton { get; set; }

        /// <summary>
        /// Gets or sets the bounding box encompassing all the <see cref="Meshes"/> (not including animation).
        /// </summary>
        /// <value>
        /// The bounding box.
        /// </value>
        public BoundingBox BoundingBox { get; set; }

        /// <summary>
        /// Gets or sets the bounding sphere encompassing all the <see cref="Meshes"/> (not including animation).
        /// </summary>
        /// <value>The bounding sphere.</value>
        public BoundingSphere BoundingSphere { get; set; }

        // Temporarily removed
        //[DataMemberConvert]
        //public ParameterCollection Parameters
        //{
        //    get { return parameters; }
        //}

        /// <summary>
        /// Adds the specified model view (for collection Initializers).
        /// </summary>
        /// <param name="model">The model view.</param>
        public void Add(Model model)
        {
            Children.Add(model);
        }

        /// <summary>
        /// Adds the specified mesh (for collection Initializers).
        /// </summary>
        /// <param name="mesh">The mesh.</param>
        public void Add(Mesh mesh)
        {
            Meshes.Add(mesh);
        }

        /// <summary>
        /// Adds the specified material (for collection Initializers).
        /// </summary>
        /// <param name="material">The mesh.</param>
        public void Add(MaterialInstance material)
        {
            Materials.Add(material);
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return Meshes.Cast<object>().Concat(Materials).GetEnumerator();
        }

        /// <summary>
        /// Create a clone with its own ParameterCollection.
        /// It allows reuse of a single Model for multiple ModelComponent.
        /// </summary>
        public Model Instantiate()
        {
            var result = new Model();
            if (Children != null)
            {
                result.Children = new List<Model>();
                foreach (var child in Children)
                {
                    result.Children.Add(child.Instantiate());
                }
            }

            foreach (var mesh in Meshes)
            {
                var meshCopy = new Mesh(mesh);
                result.Meshes.Add(meshCopy);
            }

            result.Skeleton = Skeleton;
            result.BoundingBox = BoundingBox;
            result.LodScreenSizes.AddRange(LodScreenSizes);
            result.CullScreenSize = CullScreenSize;

            return result;
        }

        private void Children_CollectionChanged(object sender, TrackingCollectionChangedEventArgs e)
        {
            var child = (Model)e.Item;
            switch (e.Action)
            {
                case NotifyCollectionChangedAction.Add:
                    if (child.parent != null)
                        throw new InvalidOperationException("Model already have a parent.");
                    child.parent = this;
                    break;
                case NotifyCollectionChangedAction.Remove:
                    if (child.parent != this)
                        throw new InvalidOperationException("Model doesn't have expected parent.");
                    child.parent = null;
                    break;
            }
        }
    }
}
