// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using StrideAssetPlugin;

namespace Demo;

// A script of the game made from a type of the plugin: the game compiles only with the plugin's package
public class FastSpinScript : SpinScript
{
    public FastSpinScript()
    {
        Speed = 5.0f;
    }
}
