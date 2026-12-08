// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;

using Xunit;

using Stride.Graphics.Regression;

namespace Stride.Graphics.Tests;

/// <summary>
///   <see cref="CommandList.SetDescriptorSets"/> binds from the set index 0 only, on every API.
/// </summary>
public class TestSetDescriptorSets : GraphicTestGameBase
{
    [Fact]
    public void ANonZeroIndexThrows()
    {
        PerformTest(game =>
        {
            var commandList = game.GraphicsContext.CommandList;

            var exception = Assert.Throws<NotImplementedException>(() => commandList.SetDescriptorSets(1, []));
            Assert.Contains("index 0", exception.Message);
        });
    }
}
