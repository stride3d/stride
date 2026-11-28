// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Stride.Core.Mathematics;
using Stride.Graphics;
using Stride.Rendering.Sprites;
using Xunit;

namespace Stride.Engine.Tests
{
    /// <summary>
    /// Tests that <see cref="RenderSprite"/> bounding box takes <see cref="Sprite.Center"/> into account.
    /// </summary>
    public class SpriteBoundingBoxTests
    {
        private static RenderSprite Create(Vector2 center, ImageOrientation orientation = ImageOrientation.AsIs, float width = 100, float height = 100)
        {
            var sprite = new Sprite
            {
                PixelsPerUnit = new Vector2(1),
                Region = new RectangleF(0, 0, width, height),
                Orientation = orientation,
                Center = center,
            };

            return new RenderSprite
            {
                Sprite = sprite,
                WorldMatrix = Matrix.Identity,
                SpriteType = SpriteType.Sprite,
            };
        }

        [Fact]
        public void DefaultCenter_BoxIsCenteredOnEntity()
        {
            var rs = Create(new Vector2(50, 50));
            rs.CalculateBoundingBox();

            Assert.Equal(Vector3.Zero, rs.BoundingBox.Center);
            Assert.Equal(new Vector3(50, 50, 0), rs.BoundingBox.Extent);
        }

        [Fact]
        public void BottomCenter_BoxIsShiftedUp()
        {
            var rs = Create(new Vector2(50, 100));
            rs.CalculateBoundingBox();

            Assert.Equal(new Vector3(0, 50, 0), rs.BoundingBox.Center);
            Assert.Equal(new Vector3(50, 50, 0), rs.BoundingBox.Extent);
        }

        [Fact]
        public void ChangingCenter_InvalidatesCachedBox()
        {
            var rs = Create(new Vector2(50, 50));
            rs.CalculateBoundingBox();

            rs.Sprite.Center = new Vector2(50, 100);
            rs.CalculateBoundingBox();

            Assert.Equal(new Vector3(0, 50, 0), rs.BoundingBox.Center);
        }

        [Fact]
        public void Rotated90_CenterOffsetUsesSwappedAxes()
        {
            var rs = Create(new Vector2(50, 60), ImageOrientation.Rotated90, width: 100, height: 60);
            rs.CalculateBoundingBox();

            Assert.Equal(new Vector3(-30, 0, 0), rs.BoundingBox.Center);
            Assert.Equal(new Vector3(30, 50, 0), rs.BoundingBox.Extent);
        }

        [Fact]
        public void Billboard_BoxIsGrownByPivotOffset_NotShifted()
        {
            var rs = Create(new Vector2(50, 100));
            rs.SpriteType = SpriteType.Billboard;
            rs.CalculateBoundingBox();

            var expected = MathF.Sqrt(50 * 50 + 50 * 50) + 50;

            Assert.Equal(Vector3.Zero, rs.BoundingBox.Center);
            Assert.Equal(expected, rs.BoundingBox.Extent.X, 3);
            Assert.Equal(expected, rs.BoundingBox.Extent.Y, 3);
            Assert.Equal(expected, rs.BoundingBox.Extent.Z, 3);
        }
    }
}
