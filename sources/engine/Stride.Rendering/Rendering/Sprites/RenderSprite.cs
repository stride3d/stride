// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using Stride.Core;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Graphics;
using System.Numerics;

namespace Stride.Rendering.Sprites
{
    public enum SpriteSampler
    {
        [Display("Point (Nearest)")]
        PointClamp,

        [Display("Linear")]
        LinearClamp,

        [Display("Anisotropic")]
        AnisotropicClamp,

        // Note These values are left out on purpose, but can be included if needed
        //PointWrap,
        //LinearWrap,
        //AnisotropicWrap,
    }
    public enum SpriteBlend
    {
        ///<userdoc>No blending, the sprite is drawn as-is.</userdoc>
        None,

        ///<userdoc>Use alpha blending if the sprite has transparent pixels, disable the blending otherwise.</userdoc>
        Auto,

        /// <userdoc>Use the alpha component for blending the source and sprite.</userdoc>
        [Display("Alpha blend")]
        AlphaBlend,

        /// <userdoc>The sprite color is added to the source without using the alpha.</userdoc>
        [Display("Additive blend")]
        AdditiveBlend,

        ///<userdoc>Do not render the colors of the sprite. Renders only the depth to the stencil buffer.</userdoc>
        [Display("No color")]
        NoColor,
    }

    public class RenderSprite : RenderObject
    {
        // Cached states
        private Matrix4x4 lastWorldMatrix;
        private Vector2 lastHalfSpriteSize;
        private Vector2 lastCenterOffset;
        private SpriteType lastSpriteType;

        public Matrix4x4 WorldMatrix;
        public float RotationEulerZ;

        public Sprite Sprite;
        public SpriteType SpriteType;
        public bool IgnoreDepth;
        public SpriteSampler Sampler;
        public SpriteBlend BlendMode;
        public SwizzleMode Swizzle;
        public bool IsAlphaCutoff;
        public bool PremultipliedAlpha;
        public Color4 Color;

        internal static Vector2 CalculateCenterOffset(Sprite sprite)
        {
            if (sprite == null)
                return Vector2.Zero;

            var sourceRegion = sprite.Region;
            var normalizedCenter = new Vector2(
                sourceRegion.Width != 0f ? sprite.Center.X / sourceRegion.Width - 0.5f : 0f,
                sourceRegion.Height != 0f ? 0.5f - sprite.Center.Y / sourceRegion.Height : 0f);

            if (sprite.Orientation == ImageOrientation.Rotated90)
            {
                var oldCenterX = normalizedCenter.X;
                normalizedCenter.X = -normalizedCenter.Y;
                normalizedCenter.Y = oldCenterX;
            }

            return Vector2.Multiply(normalizedCenter, sprite.SizeInternal);
        }

        internal void CalculateBoundingBox()
        {
            // update the sprite bounding box
            var halfSpriteSize = Sprite?.Size / 2 ?? Vector2.Zero;
            var centerOffset = CalculateCenterOffset(Sprite);

            // Only calculate if we've changed...
            if (!lastWorldMatrix.NearEquals(WorldMatrix) || !lastHalfSpriteSize.NearEquals(halfSpriteSize) || !lastCenterOffset.NearEquals(centerOffset) || lastSpriteType != SpriteType)
            {
                Vector3 halfBoxSize;
                var boxWorldPosition = WorldMatrix.Translation;

                if (SpriteType == SpriteType.Billboard)
                {
                    // Make a gross estimation here as we don't have access to the camera view matrix
                    // TODO: move this code or grant camera view matrix access to this processor
                    var maxScale = Math.Max(WorldMatrix.X.Length(), Math.Max(WorldMatrix.Y.Length(), WorldMatrix.Z.Length()));
                    var maxLocalExtent = new Vector2(MathF.Abs(centerOffset.X) + halfSpriteSize.X, MathF.Abs(centerOffset.Y) + halfSpriteSize.Y);
                    halfBoxSize = maxScale * maxLocalExtent.Length() * Vector3.One;
                }
                else
                {
                    boxWorldPosition.X -= centerOffset.X * WorldMatrix.M11 + centerOffset.Y * WorldMatrix.M21;
                    boxWorldPosition.Y -= centerOffset.X * WorldMatrix.M12 + centerOffset.Y * WorldMatrix.M22;
                    boxWorldPosition.Z -= centerOffset.X * WorldMatrix.M13 + centerOffset.Y * WorldMatrix.M23;

                    halfBoxSize = new Vector3(
                        Math.Abs(WorldMatrix.M11 * halfSpriteSize.X) + Math.Abs(WorldMatrix.M21 * halfSpriteSize.Y),
                        Math.Abs(WorldMatrix.M12 * halfSpriteSize.X) + Math.Abs(WorldMatrix.M22 * halfSpriteSize.Y),
                        Math.Abs(WorldMatrix.M13 * halfSpriteSize.X) + Math.Abs(WorldMatrix.M23 * halfSpriteSize.Y));
                }

                // Update bounding box
                BoundingBox = new BoundingBoxExt(boxWorldPosition - halfBoxSize, boxWorldPosition + halfBoxSize);

                // Save current state for next check
                lastWorldMatrix = WorldMatrix;
                lastHalfSpriteSize = halfSpriteSize;
                lastCenterOffset = centerOffset;
                lastSpriteType = SpriteType;
            }
        }
    }
}
