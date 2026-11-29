// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Graphics.Regression;

namespace Stride.Graphics.Tests;

/// <summary>
///   A test game with the device settings of the Stride.Graphics.Tests games, without content.
/// </summary>
public class BackendTestGameBase : GameTestBase
{
    public BackendTestGameBase()
    {
        GraphicsDeviceManager.PreferredBackBufferWidth = 800;
        GraphicsDeviceManager.PreferredBackBufferHeight = 480;
        GraphicsDeviceManager.DeviceCreationFlags = DeviceCreationFlags.Debug;
        GraphicsDeviceManager.PreferredDepthStencilFormat = PixelFormat.D24_UNorm_S8_UInt;
        GraphicsDeviceManager.PreferredGraphicsProfile = [ GraphicsProfile.Level_11_0 ];
    }
}
