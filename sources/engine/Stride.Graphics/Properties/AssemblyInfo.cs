// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Reflection;
using System.Runtime.CompilerServices;

// Make internals Stride visible to Stride assemblies
[assembly: InternalsVisibleTo("Stride.Graphics.Serializers")]
[assembly: InternalsVisibleTo("Stride.Graphics.ShaderCompiler")]
[assembly: InternalsVisibleTo("Stride.Engine")]
[assembly: InternalsVisibleTo("Stride.Rendering")]
[assembly: InternalsVisibleTo("Stride.Games")]
[assembly: InternalsVisibleTo("Stride.UI")]
[assembly: InternalsVisibleTo("Stride.Graphics.Tests")]
[assembly: InternalsVisibleTo("Stride.Graphics.Tests.Backend")]
[assembly: InternalsVisibleTo("Stride.Engine.Tests")]
[assembly: InternalsVisibleTo("Stride.Engine.NoAssets.Tests")]
[assembly: InternalsVisibleTo("Stride.Graphics.Regression")]
[assembly: InternalsVisibleTo("Stride.Assets")]
[assembly: InternalsVisibleTo("Stride.VirtualReality")]
// ExportableTexture, which only the Avalonia editor uses for now
[assembly: InternalsVisibleTo("Stride.Editor.Avalonia")]
[assembly: InternalsVisibleTo("Stride.Assets.Editor.Wpf")]
// The previews that both editors share (the signed distance field font shader of the font previews)
[assembly: InternalsVisibleTo("Stride.Assets.Editor")]
