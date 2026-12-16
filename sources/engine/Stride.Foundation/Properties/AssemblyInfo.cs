// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Reflection;
using System.Runtime.CompilerServices;

// Make internals Stride visible to Stride assemblies
[assembly: InternalsVisibleTo("Stride.Serializers")]
[assembly: InternalsVisibleTo("Stride.Graphics.ShaderCompiler")]
[assembly: InternalsVisibleTo("Stride.Engine")]
[assembly: InternalsVisibleTo("Stride.Rendering ")]
[assembly: InternalsVisibleTo("Stride.Graphics")]
[assembly: InternalsVisibleTo("Stride.Games")]
[assembly: InternalsVisibleTo("Stride.Graphics.Regression")]
[assembly: InternalsVisibleTo("Stride.Graphics.Tests")]
[assembly: InternalsVisibleTo("Stride.ImageComparerService")]
