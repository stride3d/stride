// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Stride.Core.Design")]
[assembly: InternalsVisibleTo("Stride.Core.IO.Serializers")]
[assembly: InternalsVisibleTo("Stride.Engine")]
[assembly: InternalsVisibleTo("Stride.Engine.Step1")]
[assembly: InternalsVisibleTo("Stride.Core.Tests")]

#if STRIDE_PLATFORM_IOS
[assembly: InternalsVisibleTo("StrideCoreTests")]
#endif
