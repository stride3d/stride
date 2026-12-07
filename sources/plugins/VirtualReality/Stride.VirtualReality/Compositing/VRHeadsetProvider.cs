// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Stride.Core;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using Stride.Rendering;
using Stride.Rendering.Compositing;
using System.Numerics;

namespace Stride.VirtualReality
{
    /// <summary>
    /// Renders the camera to a VR headset, through the <see cref="VRDeviceSystem"/> of the game.
    /// </summary>
    [DataContract]
    [Display("VR headset")]
    public class VRHeadsetProvider : VirtualRealityProvider
    {
        private VRDeviceSystem vrSystem;
        private CameraComponent camera;
        private bool previousUseCustomProjectionMatrix;
        private bool previousUseCustomViewMatrix;
        private Matrix4x4 previousCameraProjection;

        [DataMember(10)]
        public bool Enabled { get; set; }

        [DataMember(20)]
        [DefaultValue(true)]
        public bool IgnoreCameraRotation { get; set; } = true;

        [DataMember(25)]
        [DefaultValue(false)]
        public bool IgnoreDeviceRotation { get; set; } = false;

        [DataMember(27)]
        [DefaultValue(false)]
        public bool IgnoreDevicePosition { get; set; } = false;

        /// <summary>
        /// Specifies if VR rendering should be copied to the current render target.
        /// </summary>
        /// <userdoc>Copy VR rendering to the current render target. Leave disabled to have different rendering on desktop than VR headset.</userdoc>
        [DataMember(25)]
        [DefaultValue(true)]
        public bool CopyMirror = true;

        [DataMember(30)]
        public List<VRDeviceDescription> RequiredApis { get; } = new List<VRDeviceDescription>();

        [DataMember(40)]
        public List<VROverlayRenderer> Overlays { get; } = new List<VROverlayRenderer>();

        [DataMember(50)]
        [DefaultValue(false)]
        public bool RequestPassthrough { get; set; }

        /// <summary>
        /// The device this provider renders to, or <see langword="null"/> when VR is not running.
        /// </summary>
        [DataMemberIgnore]
        public VRDevice VRDevice;

        /// <inheritdoc/>
        public override int ViewCount => Enabled && VRDevice != null ? 2 : 0;

        /// <inheritdoc/>
        public override Size2 FrameSize => VRDevice?.ActualRenderFrameSize ?? default;

        /// <inheritdoc/>
        public override bool CopyToOutput => CopyMirror;

        /// <inheritdoc/>
        protected internal override void Initialize(RenderContext context, CameraComponent camera)
        {
            vrSystem = context.Services.GetService<VRDeviceSystem>();
            if (vrSystem == null)
                return;

            if (!Enabled)
            {
                vrSystem.Enabled = false;
                vrSystem.Visible = false;
                VRDevice = null;
                return;
            }

            var requiredDescs = RequiredApis.ToArray();
            vrSystem.PreferredApis = requiredDescs.Select(x => x.Api).Distinct().ToArray();

            // remove VR API duplicates and keep first desired config only
            var preferredScalings = new Dictionary<VRApi, float>();
            foreach (var desc in requiredDescs)
            {
                if (!preferredScalings.ContainsKey(desc.Api))
                    preferredScalings[desc.Api] = desc.ResolutionScale;
            }
            vrSystem.PreferredScalings = preferredScalings;

            var backBuffer = context.GraphicsDevice.Presenter.BackBuffer;
            vrSystem.RequireMirror = CopyMirror;
            vrSystem.MirrorWidth = backBuffer.Width;
            vrSystem.MirrorHeight = backBuffer.Height;
            vrSystem.RequestPassthrough = RequestPassthrough;

            vrSystem.Enabled = true; //careful this will trigger the whole chain of initialization!
            vrSystem.Visible = true;

            VRDevice = vrSystem.Device;

            this.camera = camera;
            if (camera != null)
            {
                previousUseCustomProjectionMatrix = camera.UseCustomProjectionMatrix;
                previousUseCustomViewMatrix = camera.UseCustomViewMatrix;
                previousCameraProjection = camera.ProjectionMatrix;
            }

            if (VRDevice.SupportsOverlays)
            {
                foreach (var overlay in Overlays)
                {
                    if (overlay != null && overlay.Texture != null)
                    {
                        overlay.Overlay = VRDevice.CreateOverlay(overlay.Texture.Width, overlay.Texture.Height, overlay.Texture.MipLevelCount, (int)overlay.Texture.MultisampleCount);
                    }
                }
            }
        }

        /// <inheritdoc/>
        protected internal override void Destroy()
        {
            if (vrSystem == null || VRDevice == null)
                return;

            if (camera != null)
            {
                camera.UseCustomViewMatrix = previousUseCustomViewMatrix;
                camera.UseCustomProjectionMatrix = previousUseCustomProjectionMatrix;
                camera.ProjectionMatrix = previousCameraProjection;
                camera = null;
            }

            vrSystem.Enabled = false;
            vrSystem.Visible = false;
            VRDevice = null;
        }

        /// <inheritdoc/>
        protected internal override void ComputeViews(RenderContext context, CameraComponent camera, Span<Matrix4x4> viewMatrices, Span<Matrix4x4> projectionMatrices)
        {
            Vector3 cameraPos, cameraScale;
            Matrix4x4 cameraRot;

            if (!previousUseCustomViewMatrix)
            {
                camera.Entity.Transform.WorldMatrix.Decompose(out cameraScale, out cameraRot, out cameraPos);
            }
            else
            {
                camera.ViewMatrix.Decompose(out cameraScale, out cameraRot, out cameraPos);
                cameraRot = Matrix4x4.Transpose(cameraRot);
                cameraPos = -cameraPos;
                cameraPos = Vector3.TransformCoordinate(cameraPos, cameraRot);
            }

            if (IgnoreCameraRotation)
            {
                cameraRot = Matrix4x4.Identity;
            }

            for (var i = 0; i < 2; ++i)
                VRDevice.ReadEyeParameters(i == 0 ? Eyes.Left : Eyes.Right, camera.NearClipPlane, camera.FarClipPlane, ref cameraPos, ref cameraRot, IgnoreDeviceRotation, IgnoreDevicePosition, out viewMatrices[i], out projectionMatrices[i]);

            if (VRDevice.SupportsOverlays)
            {
                foreach (var overlay in Overlays)
                {
                    if (overlay != null && overlay.Texture != null)
                    {
                        overlay.Overlay.Position = overlay.LocalPosition;
                        overlay.Overlay.Rotation = overlay.LocalRotation;
                        overlay.Overlay.SurfaceSize = overlay.SurfaceSize;
                        overlay.Overlay.FollowHeadRotation = overlay.FollowsHeadRotation;
                    }
                }
            }
        }

        /// <inheritdoc/>
        protected internal override void Submit(RenderDrawContext drawContext, Texture frame)
        {
            if (VRDevice.SupportsOverlays)
            {
                foreach (var overlay in Overlays)
                {
                    if (overlay != null && overlay.Texture != null)
                    {
                        overlay.Overlay.UpdateSurface(drawContext.CommandList, overlay.Texture);
                    }
                }
            }

            VRDevice.Commit(drawContext.CommandList, frame);
        }
    }
}
