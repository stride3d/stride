// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using Stride.Core;
using Stride.Core.Annotations;
using Stride.Core.Collections;
using Stride.Core.Diagnostics;
using Stride.Core.Mathematics;
using Stride.Core.MicroThreading;
using Stride.Engine.Design;
using Stride.Engine.Gizmos;
using Stride.Physics;
using Stride.Physics.Engine;
using Stride.Rendering;
using System.Numerics;

namespace Stride.Engine
{
    public enum CollisionState
    {
        Ignore,
        Detect
    }

    [DataContract("PhysicsComponent", Inherited = true)]
    [Display("Physics", Expand = ExpandRule.Once)]
    [DefaultEntityComponentProcessor(typeof(PhysicsProcessor))]
    [AllowMultipleComponents]
    [ComponentOrder(3000)]
    [ComponentCategory("Physics")]
    public abstract class PhysicsComponent : ActivableEntityComponent
    {
        protected static Logger logger = GlobalLogger.GetLogger("PhysicsComponent");

        protected PhysicsComponent()
        {
            CanScaleShape = true;

            ColliderShapes = new ColliderShapeCollection(this);

            NewPairChannel = new Channel<Collision> { Preference = ChannelPreference.PreferSender };
            PairEndedChannel = new Channel<Collision> { Preference = ChannelPreference.PreferSender };
        }

        [DataMemberIgnore]
        internal BulletSharp.CollisionObject NativeCollisionObject;

        /// <userdoc>
        /// The reference to the collider shape of this element.
        /// </userdoc>
        [DataMember(200)]
        [Category]
        [MemberCollection(NotNullItems = true)]
        public ColliderShapeCollection ColliderShapes { get; }

        /// <summary>
        /// Gets or sets the collision group.
        /// </summary>
        /// <value>
        /// The collision group.
        /// </value>
        /// <userdoc>
        /// Which collision group the component belongs to. This can't be changed at runtime. The default is DefaultFilter.
        /// </userdoc>
        /// <remarks>
        /// The collider will still produce events, to allow non trigger rigidbodies or static colliders to act as a trigger if required for certain filtering groups.
        /// </remarks>
        [DataMember(30)]
        [Display("Collision group")]
        [DefaultValue(CollisionFilterGroups.DefaultFilter)]
        public CollisionFilterGroups CollisionGroup { get; set; } = CollisionFilterGroups.DefaultFilter;

        /// <summary>
        /// Gets or sets the can collide with.
        /// </summary>
        /// <value>
        /// The can collide with.
        /// </value>
        /// <userdoc>
        /// Which collider groups this component collides with. With nothing selected, it collides with all groups. This can't be changed at runtime.
        /// </userdoc>
        /// /// <remarks>
        /// The collider will still produce events, to allow non trigger rigidbodies or static colliders to act as a trigger if required for certain filtering groups.
        /// </remarks>
        [DataMember(40)]
        [Display("Collides with...")]
        [DefaultValue(CollisionFilterGroupFlags.AllFilter)]
        public CollisionFilterGroupFlags CanCollideWith { get; set; } = CollisionFilterGroupFlags.AllFilter;

        /// <summary>
        /// Gets or sets if this element will store collisions
        /// </summary>
        /// <value>
        /// true, false
        /// </value>
        /// <userdoc>
        /// You can use collision events in scripts. If you have no scripts using collision events for this component, disable this option to save CPU. It has no effect on physics.
        /// </userdoc>
        [Display("Record collision events")]
        [DataMemberIgnore]
        [Obsolete("Always processed and stored by now")]
        public bool ProcessCollisions { get; set; } = false;

        /// <summary>
        /// Gets or sets if this element is enabled in the physics engine
        /// </summary>
        /// <value>
        /// true, false
        /// </value>
        /// <userdoc>
        /// If this element is enabled in the physics engine
        /// </userdoc>
        [DataMember(-10)]
        [DefaultValue(true)]
        public override bool Enabled
        {
            get
            {
                return base.Enabled;
            }
            set
            {
                base.Enabled = value;

                if (NativeCollisionObject == null) return;

                if (value)
                {
                    //allow collisions
                    if ((NativeCollisionObject.CollisionFlags & BulletSharp.CollisionFlags.NoContactResponse) != 0)
                    {
                        NativeCollisionObject.CollisionFlags ^= BulletSharp.CollisionFlags.NoContactResponse;
                    }

                    //allow simulation
                    NativeCollisionObject.ForceActivationState(canSleep ? BulletSharp.ActivationState.ActiveTag : BulletSharp.ActivationState.DisableDeactivation);
                }
                else
                {
                    //prevent collisions
                    NativeCollisionObject.CollisionFlags |= BulletSharp.CollisionFlags.NoContactResponse;

                    //prevent simulation
                    NativeCollisionObject.ForceActivationState(BulletSharp.ActivationState.DisableSimulation);
                }

                DebugEntity?.EnableAll(value, true);
            }
        }

        private bool canSleep;

        /// <summary>
        /// Gets or sets if this element can enter sleep state
        /// </summary>
        /// <value>
        /// true, false
        /// </value>
        /// <userdoc>
        /// Don't process this physics component when it's not moving. This saves CPU.
        /// </userdoc>
        [DataMember(55)]
        [Display("Can sleep")]
        public bool CanSleep
        {
            get
            {
                return canSleep;
            }
            set
            {
                canSleep = value;

                if (NativeCollisionObject == null) return;

                if (Enabled)
                {
                    NativeCollisionObject.ActivationState = value ? BulletSharp.ActivationState.ActiveTag : BulletSharp.ActivationState.DisableDeactivation;
                }
            }
        }

        /// <summary>
        /// Gets a value indicating whether this instance is active (awake).
        /// </summary>
        /// <value>
        ///   <c>true</c> if this instance is active; otherwise, <c>false</c>.
        /// </value>
        public bool IsActive => NativeCollisionObject?.IsActive ?? false;

        /// <summary>
        /// Attempts to awake the collider.
        /// </summary>
        /// <param name="forceActivation">if set to <c>true</c> [force activation].</param>
        public void Activate(bool forceActivation = false)
        {
            NativeCollisionObject?.Activate(forceActivation);
        }

        private float restitution;

        /// <summary>
        /// Gets or sets if this element restitution
        /// </summary>
        /// <value>
        /// true, false
        /// </value>
        /// <userdoc>
        /// The amount of kinetic energy lost or gained after a collision. If the restitution of colliding entities is 0, the entities lose all energy and stop moving immediately on impact. If the restitution is 1, they lose no energy and rebound with the same velocity they collided at. Use this to change the component "bounciness". A typical value is between 0 and 1.
        /// </userdoc>
        [DataMember(60)]
        public float Restitution
        {
            get
            {
                return restitution;
            }
            set
            {
                restitution = value;

                if (NativeCollisionObject != null)
                {
                    NativeCollisionObject.Restitution = restitution;
                }
            }
        }

        private float friction = 0.5f;

        /// <summary>
        /// Gets or sets the friction of this element
        /// </summary>
        /// <value>
        /// true, false
        /// </value>
        /// <userdoc>
        /// The friction
        /// </userdoc>
        /// <remarks>
        /// It's important to realise that friction and restitution are not values of any particular surface, but rather a value of the interaction of two surfaces.
        /// So why is it defined for each object? In order to determine the overall friction and restitution between any two surfaces in a collision.
        /// </remarks>
        [DataMember(65)]
        public float Friction
        {
            get
            {
                return friction;
            }
            set
            {
                friction = value;

                if (NativeCollisionObject != null)
                {
                    NativeCollisionObject.Friction = friction;
                }
            }
        }

        private float rollingFriction;

        /// <summary>
        /// Gets or sets the rolling friction of this element
        /// </summary>
        /// <value>
        /// true, false
        /// </value>
        /// <userdoc>
        /// The rolling friction
        /// </userdoc>
        [DataMember(66)]
        public float RollingFriction
        {
            get
            {
                return rollingFriction;
            }
            set
            {
                rollingFriction = value;

                if (NativeCollisionObject != null)
                {
                    NativeCollisionObject.RollingFriction = rollingFriction;
                }
            }
        }

        private float ccdMotionThreshold;

        [DataMember(67)]
        public float CcdMotionThreshold
        {
            get
            {
                return ccdMotionThreshold;
            }
            set
            {
                ccdMotionThreshold = value;

                if (NativeCollisionObject != null)
                {
                    NativeCollisionObject.CcdMotionThreshold = ccdMotionThreshold;
                }
            }
        }

        private float ccdSweptSphereRadius;

        [DataMember(68)]
        public float CcdSweptSphereRadius
        {
            get
            {
                return ccdSweptSphereRadius;
            }
            set
            {
                ccdSweptSphereRadius = value;

                if (NativeCollisionObject != null)
                {
                    NativeCollisionObject.CcdSweptSphereRadius = ccdSweptSphereRadius;
                }
            }
        }


        private Dictionary<PhysicsComponent, CollisionState> ignoreCollisionBuffer;
        

        #region Ignore or Private/Internal

        [DataMemberIgnore]
        public TrackingHashSet<Collision> Collisions { get; } = new TrackingHashSet<Collision>();

        [DataMemberIgnore]
        internal Channel<Collision> NewPairChannel;

        public ChannelMicroThreadAwaiter<Collision> NewCollision()
        {
            return NewPairChannel.Receive();
        }

        [DataMemberIgnore]
        internal Channel<Collision> PairEndedChannel;

        public ChannelMicroThreadAwaiter<Collision> CollisionEnded()
        {
            return PairEndedChannel.Receive();
        }

        [DataMemberIgnore]
        public Simulation Simulation { get; internal set; }

        [DataMemberIgnore]
        internal PhysicsShapesRenderingService DebugShapeRendering;

        [DataMemberIgnore]
        public bool ColliderShapeChanged { get; private set; }

        [DataMemberIgnore]
        protected ColliderShape colliderShape;

        [DataMemberIgnore]
        protected bool attachInProgress = false;

        [DataMemberIgnore]
        public virtual ColliderShape ColliderShape
        {
            get
            {
                return colliderShape;
            }
            set
            {
                colliderShape = value;

                if (value == null)
                    return;

                if (NativeCollisionObject != null)
                    NativeCollisionObject.CollisionShape = value.InternalShape;
            }
        }

        [DataMemberIgnore]
        public bool CanScaleShape { get; set; }

        [DataMemberIgnore]
        public Matrix4x4 PhysicsWorldTransform
        {
            get
            {
                return NativeCollisionObject.WorldTransform;
            }
            set
            {
                NativeCollisionObject.WorldTransform = value;
            }
        }

        /// <summary>
        /// Gets or sets the tag.
        /// </summary>
        /// <value>
        /// The tag.
        /// </value>
        [DataMemberIgnore]
        public string Tag { get; set; }

        [DataMemberIgnore]
        public Matrix4x4 BoneWorldMatrix;

        [DataMemberIgnore]
        public Matrix4x4 BoneWorldMatrixOut;

        [DataMemberIgnore]
        public int BoneIndex = -1;

        [DataMemberIgnore]
        protected PhysicsProcessor.AssociatedData Data { get; set; }

        [DataMemberIgnore]
        public Entity DebugEntity { get; set; }

        public void AddDebugEntity(Scene scene, RenderGroup renderGroup = IEntityGizmo.PickingRenderGroup, bool alwaysAddOffset = false)
        {
            if (DebugEntity != null) return;

            var entity = Data?.PhysicsComponent?.DebugShapeRendering?.CreateDebugEntity(this, renderGroup, alwaysAddOffset);
            DebugEntity = entity;

            if (DebugEntity == null) return;

            scene.Entities.Add(entity);
        }

        public void RemoveDebugEntity(Scene scene)
        {
            if (DebugEntity == null) return;

            scene.Entities.Remove(DebugEntity);
            DebugEntity = null;
        }

        #endregion Ignore or Private/Internal

        #region Utility

        /// <summary>
        /// Computes the physics transformation from the Bone or TransformComponent values
        /// </summary>
        /// <param name="derivedTransformation">The resulting transformation matrix</param>
        /// <param name="forceUpdateTransform">Ensure that the Transform.WorldMatrix we are reading from is up to date</param>
        internal void DerivePhysicsTransformation(out Matrix4x4 derivedTransformation, bool forceUpdateTransform = true)
        {
            if (BoneIndex == -1)
            {
                if (forceUpdateTransform)
                    Entity.Transform.UpdateWorldMatrix();
                derivedTransformation = Entity.Transform.WorldMatrix;
            }
            else
            {
                derivedTransformation = BoneWorldMatrix;
            }
            
            derivedTransformation.Decompose(out Vector3 scale, out Matrix4x4 rotation, out Vector3 translation);
            
            var translationMatrix = Matrix4x4.CreateTranslation(translation);
            derivedTransformation = rotation * translationMatrix;

            //handle dynamic scaling if allowed (aka not using assets)
            if (CanScaleShape)
            {
                // With a tolerance: the scale is read back from a matrix, and setting it updates the shape
                if (!ColliderShape.Scaling.NearEquals(scale))
                {
                    ColliderShape.Scaling = scale;
                }
            }

            //Handle collider shape offset
            if (ColliderShape.LocalOffset != Vector3.Zero || ColliderShape.LocalRotation != Quaternion.Identity)
            {
                derivedTransformation = ColliderShape.PositiveCenterMatrix * derivedTransformation;
            }
        }

        /// <summary>
        /// Updates the graphics transformation from the given physics transformation
        /// </summary>
        /// <param name="physicsTransform"></param>
        internal void UpdateTransformationComponent(ref Matrix4x4 physicsTransform)
        {
            var entity = Entity;

            if (ColliderShape.LocalOffset != Vector3.Zero || ColliderShape.LocalRotation != Quaternion.Identity)
            {
                physicsTransform = ColliderShape.NegativeCenterMatrix * physicsTransform;
            }

            var transform = entity.Transform;
            var parentMatrix = transform.Parent?.WorldMatrix ?? entity.Scene?.WorldMatrix ?? Matrix4x4.Identity;
            Matrix4x4.InvertSafe(parentMatrix, out var inverseParentMatrix);

            Vector3 scale, translation;
            Quaternion rotQuat;
            (physicsTransform * inverseParentMatrix).Decompose(out scale, out rotQuat, out translation);
            transform.Position = translation;
            transform.Rotation = rotQuat;

            if (transform.UseTRS)
            {
                transform.UpdateLocalMatrix();
            }
            else
            {
                //we need to extract scale only..
                transform.LocalMatrix.Decompose(out scale, out Matrix4x4 _, out Vector3 _);
                transform.LocalMatrix = Matrix4x4.CreateTransformation(scale, rotQuat, translation);
            }

            // The same product as in TransformComponent, so that the version stays the same while the body is at rest.
            // UpdateWorldMatrix would also update the skeleton of the model.
            var worldMatrix = transform.LocalMatrix * parentMatrix;
            if (worldMatrix != transform.WorldMatrix)
            {
                transform.WorldMatrix = worldMatrix;
                transform.MarkWorldMatrixChanged();
            }

            if (DebugEntity == null) return;

            if (ColliderShape.LocalOffset != Vector3.Zero || ColliderShape.LocalRotation != Quaternion.Identity)
            {
                physicsTransform = ColliderShape.PositiveCenterMatrix * physicsTransform;
            }

            physicsTransform.Decompose(out scale, out rotQuat, out translation);
            DebugEntity.Transform.Position = translation;
            DebugEntity.Transform.Rotation = rotQuat;
        }

        /// <summary>
        /// Updates the graphics transformation from the given physics transformation
        /// </summary>
        /// <param name="physicsTransform"></param>
        internal void UpdateBoneTransformation(ref Matrix4x4 physicsTransform)
        {
            if (ColliderShape.LocalOffset != Vector3.Zero || ColliderShape.LocalRotation != Quaternion.Identity)
            {
                physicsTransform = ColliderShape.NegativeCenterMatrix * physicsTransform;
            }

            //we need to extract scale only..
            Vector3 scale, translation;
            Matrix4x4 rotation;
            BoneWorldMatrix.Decompose(out scale, out rotation, out translation);

            var scaling = Matrix4x4.CreateScale(scale);
            BoneWorldMatrixOut = scaling * physicsTransform;

            //todo propagate to other bones? need to review this.

            if (DebugEntity == null) return;

            if (ColliderShape.LocalOffset != Vector3.Zero || ColliderShape.LocalRotation != Quaternion.Identity)
            {
                physicsTransform = ColliderShape.PositiveCenterMatrix * physicsTransform;
            }

            physicsTransform.Decompose(out scale, out rotation, out translation);
            DebugEntity.Transform.Position = translation;
            DebugEntity.Transform.Rotation = Quaternion.CreateFromRotationMatrix(rotation);
        }

        /// <summary>
        /// Forces an update from the TransformComponent to the Collider.PhysicsWorldTransform.
        /// Useful to manually force movements.
        /// In the case of dynamic rigidbodies a velocity reset should be applied first.
        /// </summary>
        /// <param name="forceUpdateTransform">Ensure that the Transform.WorldMatrix we are reading from is up to date</param>
        public void UpdatePhysicsTransformation(bool forceUpdateTransform = true)
        {
            DerivePhysicsTransformation(out var transform, forceUpdateTransform);
            
            //finally copy back to bullet
            PhysicsWorldTransform = transform;

            if (DebugEntity != null)
            {
                transform.Decompose(out _, out Quaternion rotation, out var translation);
                DebugEntity.Transform.Position = translation;
                DebugEntity.Transform.Rotation = rotation;
            }
        }

        /// <summary>
        /// Made virtual for added behavior in CharacterComponent with UAF exception
        /// </summary>
        public virtual void ComposeShape()
        {
            ColliderShapeChanged = false;

            if (ColliderShape != null)
            {
                if (!ColliderShape.IsPartOfAsset)
                {
                    ColliderShape.Dispose();
                    ColliderShape = null;
                }
                else
                {
                    ColliderShape = null;
                }
            }

            CanScaleShape = true;
            foreach (var desc in ColliderShapes)
            {
                if(desc is ColliderShapeAssetDesc)
                    CanScaleShape = false;
            }
            
            var services = Entity?.EntityManager?.Services;
            if (ColliderShapes.Count == 1) //single shape case
            {
                ColliderShape = ColliderShapes[0]?.CreateShape(services);
            }
            else if (ColliderShapes.Count > 1) //need a compound shape in this case
            {
                var compound = new CompoundColliderShape();
                foreach (var desc in ColliderShapes)
                {
                    if (desc == null) continue;

                    var subShape = desc.CreateShape(services);
                    if (subShape != null)
                    {
                        compound.AddChildShape(subShape);
                    }
                }

                ColliderShape = compound;
            }

            if (ColliderShape != null)
            {
                // Force update internal shape and gizmo scaling
                ColliderShape.Scaling = ColliderShape.Scaling;
            }
        }

        #endregion Utility

        internal void Attach(PhysicsProcessor.AssociatedData data)
        {
            Data = data;
            attachInProgress = true;

            if (ColliderShapes.Count == 0 && ColliderShape == null)
            {
                logger.Error($"Entity {Entity.Name} has a PhysicsComponent without any collider shape.");
                attachInProgress = false;
                return; //no shape no purpose
            }

            //this is mostly required for the game studio gizmos
            if (Simulation.IsDisabled)
            {
                attachInProgress = false;
                return;
            }

            //this is not optimal as UpdateWorldMatrix will end up being called twice this frame.. but we need to ensure that we have valid data.
            Entity.Transform.UpdateWorldMatrix();

            if (ColliderShape == null)
            {
                ComposeShape();
                if (ColliderShape == null)
                {
                    logger.Error($"Entity {Entity.Name}'s PhysicsComponent failed to compose its collider shape.");
                    attachInProgress = false;
                    return; //no shape no purpose
                }
            }

            BoneIndex = -1;

            OnAttach();

            if(ignoreCollisionBuffer != null && NativeCollisionObject != null)
            {
                foreach(var kvp in ignoreCollisionBuffer)
                {
                    IgnoreCollisionWith(kvp.Key, kvp.Value);
                }
                ignoreCollisionBuffer = null;
            }

            attachInProgress = false;
        }

        /// <summary>
        /// Ran when properties of Components may not be fully setup and need to be reintegrated (eg GetOrCreate<RigidbodyComponent> and adding collidershapes)
        /// </summary>
        internal void ReAttach()
        {
            if (Data == null)
            {
                throw new InvalidOperationException("PhysicsComponent has not been attached yet.");
            }
            //TODO: Could consider fully detaching and then rebuilding, but ideally this would cause null refs on Rigidbody OnDetach calls
            //Shouldnt call detach, because at this point the user has added new components and this runs as a check to rebuild as needed.
            //Entire wipes to rebuild causes loss in the data that the user has just added (and is slower)

            Entity.Transform.UpdateWorldMatrix();

            BoneIndex = -1;

            OnAttach();

            //ensure ignore collisions
            if (ignoreCollisionBuffer != null && NativeCollisionObject != null)
            {
                foreach (var kvp in ignoreCollisionBuffer)
                {
                    IgnoreCollisionWith(kvp.Key, kvp.Value);
                }
                ignoreCollisionBuffer = null;
            }
        }

        internal void Detach()
        {
            Data = null;

            //this is mostly required for the game studio gizmos
            if (Simulation.IsDisabled)
            {
                return;
            }

            // Actually call the detach
            OnDetach();

            if (ColliderShape != null && !ColliderShape.IsPartOfAsset)
            {
                ColliderShape.Dispose();
                ColliderShape = null;
            }
        }

        /// <summary>
        /// Called whenever an entity with this component is added to scene.
        /// </summary>
        protected virtual void OnAttach()
        {
            //set pre-set post deserialization properties
            Enabled = base.Enabled;
            CanSleep = canSleep;
            Restitution = restitution;
            Friction = friction;
            RollingFriction = rollingFriction;
            CcdMotionThreshold = ccdMotionThreshold;
            CcdSweptSphereRadius = ccdSweptSphereRadius;
        }

        protected virtual void OnDetach()
        {
            if (NativeCollisionObject == null) return;

            NativeCollisionObject.UserObject = null;
            NativeCollisionObject.Dispose();
            NativeCollisionObject = null;
        }

        internal void UpdateBones()
        {
            if (!Enabled)
            {
                return;
            }

            OnUpdateBones();
        }

        internal void UpdateDraw()
        {
            if (!Enabled)
            {
                return;
            }

            OnUpdateDraw();
        }

        protected internal virtual void OnUpdateDraw()
        {
        }

        protected virtual void OnUpdateBones()
        {
            //read from ModelViewHierarchy
            var model = Data.ModelComponent;
            BoneWorldMatrix = model.Skeleton.NodeTransformations[BoneIndex].WorldMatrix;
        }

        public void IgnoreCollisionWith(PhysicsComponent other, CollisionState state)
        {
            var otherNative = other.NativeCollisionObject;
            if(NativeCollisionObject == null || other.NativeCollisionObject == null)
            {
                if(ignoreCollisionBuffer != null || other.ignoreCollisionBuffer == null)
                {
                    ignoreCollisionBuffer ??= [];
                    ignoreCollisionBuffer[other] = state;
                }
                else
                {
                    other.IgnoreCollisionWith(this, state);
                }
                return;
            }
            
            switch(state)
            {
                // Note that we're calling 'SetIgnoreCollisionCheck' on both objects as bullet doesn't
                // do it itself ; One of the object in the pair will report that it doesn't ignore
                // collision with the other even though you set the other as ignoring the former.
                case CollisionState.Ignore:
                {
                    // Bullet uses an array per collision object to store all of the objects to ignore,
                    // when calling this method it adds the referenced object without checking for duplicates,
                    // so if a user where to call 'Ignore' of this function on this object n-times he'll have to call it
                    // that same amount of time to re-detect them instead of just once.
                    // We're calling false here to remove a previous ignore if there was any and re-ignoring
                    // to force it to have only a single instance.
                    otherNative.SetIgnoreCollisionCheck(NativeCollisionObject, false);
                    NativeCollisionObject.SetIgnoreCollisionCheck(otherNative, false);
                    otherNative.SetIgnoreCollisionCheck(NativeCollisionObject, true);
                    NativeCollisionObject.SetIgnoreCollisionCheck(otherNative, true);
                    break;
                }
                case CollisionState.Detect:
                {
                    otherNative.SetIgnoreCollisionCheck(NativeCollisionObject, false);
                    NativeCollisionObject.SetIgnoreCollisionCheck(otherNative, false);
                    break;
                }
            }
        }

        public bool IsIgnoringCollisionWith(PhysicsComponent other)
        {
            if(ignoreCollisionBuffer != null)
            {
                return ignoreCollisionBuffer.TryGetValue(other, out var state) && state == CollisionState.Ignore;
            }
            else if(other.ignoreCollisionBuffer != null)
            {
                return other.IsIgnoringCollisionWith(this);
            }
            else if(other.NativeCollisionObject == null || NativeCollisionObject == null)
            {
                return false;
            }
            else
            {
                return ! NativeCollisionObject.CheckCollideWith(other.NativeCollisionObject);
            }
        }

        [DataContract]
        public class ColliderShapeCollection : FastCollection<IInlineColliderShapeDesc>
        {
            PhysicsComponent component;

            public ColliderShapeCollection(PhysicsComponent componentParam)
            {
                component = componentParam;
            }

            /// <inheritdoc/>
            protected override void InsertItem(int index, IInlineColliderShapeDesc item)
            {
                base.InsertItem(index, item);
                component.ColliderShapeChanged = true;
            }

            /// <inheritdoc/>
            protected override void RemoveItem(int index)
            {
                base.RemoveItem(index);
                component.ColliderShapeChanged = true;
            }

            /// <inheritdoc/>
            protected override void ClearItems()
            {
                base.ClearItems();
                component.ColliderShapeChanged = true;
            }

            /// <inheritdoc/>
            protected override void SetItem(int index, IInlineColliderShapeDesc item)
            {
                base.SetItem(index, item);
                component.ColliderShapeChanged = true;
            }
        }
    }
}
