// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Reflection;
using System.Runtime.CompilerServices;
using Stride.Audio;
using Stride.Core.Serialization;
using Stride.Engine.Design;

// Sounds are shared, not copied, when an entity is cloned
[assembly: DataSerializerGlobal(typeof(CloneSerializer<Sound>), Profile = "Clone")]

[assembly: InternalsVisibleTo("Stride.Audio.Serializers")]
[assembly: InternalsVisibleTo("Stride.Audio.Tests")]
[assembly: InternalsVisibleTo("StrideAudioTests")]
[assembly: InternalsVisibleTo("Stride.Audio.Assets")]
