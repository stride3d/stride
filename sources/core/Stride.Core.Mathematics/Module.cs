// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Numerics;
using System.Reflection;
using Stride.Core;
using Stride.Core.Reflection;

// The full names that asset files have for the math types of Stride that these types replaced, such as the argument of a generic type
[assembly: DataContractAlias("Stride.Core.Mathematics.Vector2,Stride.Core.Mathematics", typeof(Vector2))]
[assembly: DataContractAlias("Stride.Core.Mathematics.Vector3,Stride.Core.Mathematics", typeof(Vector3))]
[assembly: DataContractAlias("Stride.Core.Mathematics.Vector4,Stride.Core.Mathematics", typeof(Vector4))]
[assembly: DataContractAlias("Stride.Core.Mathematics.Quaternion,Stride.Core.Mathematics", typeof(Quaternion))]
[assembly: DataContractAlias("Stride.Core.Mathematics.Matrix,Stride.Core.Mathematics", typeof(Matrix4x4))]
[assembly: DataContractAlias("Stride.Core.Mathematics.Plane,Stride.Core.Mathematics", typeof(Plane))]
[assembly: DataContractAlias("Stride.Core.Mathematics.Half,Stride.Core.Mathematics", typeof(Half))]

// The names of the math types in asset files and in animation paths: after the full names, as the last alias is the one written
[assembly: DataContractAlias("float2", typeof(Vector2))]
[assembly: DataContractAlias("float3", typeof(Vector3))]
[assembly: DataContractAlias("float4", typeof(Vector4))]
[assembly: DataContractAlias("quaternion", typeof(Quaternion))]
[assembly: DataContractAlias("float4x4", typeof(Matrix4x4))]

namespace Stride.Core.Mathematics;

/// <summary>
/// Module initializer.
/// </summary>
internal class Module
{
    /// <summary>
    /// Module initializer.
    /// </summary>
    [ModuleInitializer]
    public static void Initialize()
    {
        AssemblyRegistry.Register(typeof(Module).GetTypeInfo().Assembly, AssemblyCommonCategories.Assets);
    }
}
