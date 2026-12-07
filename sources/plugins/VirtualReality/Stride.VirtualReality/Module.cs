// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Reflection;
using Stride.Core;
using Stride.Core.Reflection;

namespace Stride.VirtualReality;

internal class Module
{
    [ModuleInitializer]
    public static void Initialize()
    {
        // Registered, so that games create the VRDeviceSystem it declares
        AssemblyRegistry.Register(typeof(Module).GetTypeInfo().Assembly, AssemblyCommonCategories.Assets);
    }
}
