// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;

using Stride.Core;
using Stride.Core.Annotations;
using Stride.Core.Collections;
using Stride.Core.Mathematics;
using Stride.Core.Serialization;
using Stride.Core.Serialization.Contents;
using Stride.Graphics;
using Stride.Graphics.Data;
using System.Numerics;

using Buffer = Stride.Graphics.Buffer;

namespace Stride.Rendering
{
    /// <summary>
    /// A collection of <see cref="Mesh"/>es, each of which has a LOD level (<see cref="Mesh.LodLevel"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each view draws only the meshes of one level, which the Screen size of the model in that view picks from <see cref="Lods"/>.
    /// A view does not draw the model when that Screen size is below the Cull size, which is the Screen size of the entry of the last level.
    /// </para>
    /// <para>
    /// The Screen size is the projected diameter of the bounding sphere of the model, divided by the height of the view.
    /// The center of this sphere follows the animation, but the animation does not change the radius. The radius is the one of
    /// <see cref="BoundingSphere"/> with the scale of the entity, and of the instance. A model without that sphere uses its mesh
    /// spheres on the default transforms of their nodes. A mesh without a sphere uses the one around its bounding box.
    /// A model which none of these gives a size draws level 0 and is never culled.
    /// </para>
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
        /// Gets the settings of the LOD levels: entry <c>i</c> belongs to level <c>i</c>.
        /// </summary>
        /// <value>
        /// The level <c>i</c> is drawn down to <see cref="ModelLod.ScreenSize"/> of entry <c>i</c>; below it, the level <c>i + 1</c> is
        /// drawn. Enter the Screen sizes from the largest to the smallest.
        /// The Screen size of the entry of the last level is the Cull size: the model is not drawn below it, and 0 means that
        /// it is never culled. A missing entry counts as 0, so that the levels after it are not drawn and the model is never
        /// culled. Entries beyond the last level are ignored.
        /// When the list is empty, the model always draws level 0.
        /// </value>
        /// <remarks>
        /// Each instance of an instanced model has its own Screen size. Instances which only the GPU knows are all drawn
        /// at level 0, or at the forced level, and are never culled.
        /// </remarks>
        [DataMember]
        [MemberCollection(NotNullItems = true)]
        public List<ModelLod> Lods { get; } = new();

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
        /// Gets the radius of the model in its default pose. This is the radius of <see cref="BoundingSphere"/>.
        /// A model without that sphere merges the spheres of its meshes, each moved by the default transform of its node.
        /// </summary>
        internal float GetDefaultPoseRadius()
        {
            if (BoundingSphere.Radius > 0)
                return BoundingSphere.Radius;

            var nodes = Skeleton?.Nodes;
            var result = BoundingSphere.Empty;
            foreach (var mesh in Meshes)
            {
                var sphere = GetBoundingSphere(mesh);
                if (sphere.Radius == 0)
                    continue;

                var nodeWorld = Matrix4x4.Identity;
                if (nodes != null)
                {
                    // The transform of the entity replaces the one of the root
                    for (int node = mesh.NodeIndex; node > 0; node = nodes[node].ParentIndex)
                    {
                        var transform = nodes[node].Transform;
                        nodeWorld *= Matrix4x4.CreateTransformation(transform.Scale, transform.Rotation, transform.Position);
                    }
                }
                var meshSphere = BoundingSphere.Transform(sphere, nodeWorld);
                result = BoundingSphere.Merge(result, meshSphere);
            }
            return result.Radius;
        }

        /// <summary>
        /// Gets the bounding sphere of a mesh, or the sphere around its bounding box when it has none.
        /// </summary>
        internal static BoundingSphere GetBoundingSphere(Mesh mesh)
        {
            return mesh.BoundingSphere.Radius > 0 ? mesh.BoundingSphere : BoundingSphere.FromBox(mesh.BoundingBox);
        }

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
            result.BoundingSphere = BoundingSphere;
            foreach (var lod in Lods)
            {
                result.Lods.Add(new ModelLod(lod));
            }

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
