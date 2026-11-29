// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.IO;
using System.Runtime.CompilerServices;
using Stride.Core.Assets;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Stride.XunitRunner;

/// <summary>
///   Loads the engine assemblies of the graphics API that <c>STRIDE_GRAPHICS_API</c> or <c>--graphics-api</c> names from
///   their subfolder of the output, before the first of them loads.
/// </summary>
/// <remarks>
///   The test SDK compiles this into the test assemblies built for every graphics API. The module initializer runs before
///   the test executable starts. Under <c>dotnet test</c> nothing of the test assembly runs before xunit discovers the tests,
///   which loads the engine through their base types, but xunit creates this test framework first.
/// </remarks>
public sealed class GraphicsApiTestFramework : XunitTestFramework
{
    public GraphicsApiTestFramework(IMessageSink messageSink) : base(messageSink)
    {
        SetUp();
    }

    [ModuleInitializer]
    internal static void SetUp()
    {
        // Loaded by another program (the asset compiler reads its asset types): that program loads its own API
        var assemblyDirectory = Path.GetDirectoryName(typeof(GraphicsApiTestFramework).Assembly.Location);
        if (!string.Equals(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), assemblyDirectory, StringComparison.OrdinalIgnoreCase))
            return;

        GraphicsApiHostResolver.Setup(GraphicsApiSelector.Resolve());
        if (GraphicsApiSelector.StartupError is { } error)
            throw new InvalidOperationException(error);
    }
}
