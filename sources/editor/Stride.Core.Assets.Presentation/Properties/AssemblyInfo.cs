// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable disable
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Stride.Core.Assets.Editor.Wpf")]
[assembly: InternalsVisibleTo("Stride.GameStudio")]
[assembly: InternalsVisibleTo("Stride.GameStudio.Avalonia")]
[assembly: InternalsVisibleTo("Stride.GameStudio.Avalonia.Tests")]
[assembly: InternalsVisibleTo("Stride.Core.Assets.Editor.Wpf.Tests")]
// The cross-platform editor layers
[assembly: InternalsVisibleTo("Stride.Core.Assets.Editor")]
[assembly: InternalsVisibleTo("Stride.Core.Assets.Editor.Avalonia")]
[assembly: InternalsVisibleTo("Stride.Core.Assets.Editor.Tests")]
[assembly: InternalsVisibleTo("Stride.Core.Assets.Editor.Avalonia.Tests")]
// The shared Stride layers, which call the session plumbing (ISessionInternals)
[assembly: InternalsVisibleTo("Stride.Assets.Presentation")]
[assembly: InternalsVisibleTo("Stride.Assets.Editor")]
