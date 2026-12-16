// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// General Information about an assembly is controlled through the following 
// set of attributes. Change these attribute values to modify the information
// associated with an assembly.

// Setting ComVisible to false makes the types in this assembly not visible 
// to COM components.  If you need to access a type in this assembly from 
// COM, set the ComVisible attribute to true on that type.
[assembly: ComVisible(false)]

// The following GUID is for the ID of the typelib if this project is exposed to COM
[assembly: Guid("a9968d1f-7e75-4d89-8411-27390a47e4d0")]

// Make internals Stride visible to Stride assemblies
// TODO: Needed for ParameterCollection getters, but it would be better to avoid this kind of dependency.
[assembly: InternalsVisibleTo("Stride.Assets")]
[assembly: InternalsVisibleTo("Stride.Assets.Editor.Wpf")]
[assembly: InternalsVisibleTo("Stride.Editor.Wpf")]
[assembly: InternalsVisibleTo("Stride.Editor")]
[assembly: InternalsVisibleTo("Stride.Assets.Editor")]
[assembly: InternalsVisibleTo("Stride.Engine.Serializers")]
[assembly: InternalsVisibleTo("Stride.Engine.Shaders")]
[assembly: InternalsVisibleTo("Stride.Assets.Tests")]
[assembly: InternalsVisibleTo("Stride.Graphics.Regression")]
[assembly: InternalsVisibleTo("Stride.Debugger")]
[assembly: InternalsVisibleTo("Stride.Audio.Tests")]
[assembly: InternalsVisibleTo("Stride.Engine.Audio.Tests")]
[assembly: InternalsVisibleTo("Stride.Graphics.Tests")]
[assembly: InternalsVisibleTo("Stride.Engine.Tests")]
[assembly: InternalsVisibleTo("Stride.Engine.NoAssets.Tests")]
[assembly: InternalsVisibleTo("Stride.VirtualReality")]
