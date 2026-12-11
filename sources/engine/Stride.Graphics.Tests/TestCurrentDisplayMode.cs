// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#if STRIDE_GRAPHICS_API_DIRECT3D11 || STRIDE_GRAPHICS_API_DIRECT3D12

using System.Collections.Generic;

using Silk.NET.DXGI;
using Stride.Core.Diagnostics;
using Xunit;

namespace Stride.Graphics.Tests;

/// <summary>
///   On Direct3D, an output reads its current display mode from a device on its own adapter, without logging an error.
/// </summary>
public class TestCurrentDisplayMode
{
    [SkippableFact]
    public void CurrentDisplayModeLogsNoError()
    {
        var errors = new List<string>();
        void Collect(ILogMessage message)
        {
            if (message.Type >= LogMessageType.Error)
                lock (errors) errors.Add(message.Text);
        }

        var outputCount = 0;
        GlobalLogger.GlobalMessageLogged += Collect;
        try
        {
            foreach (var adapter in GraphicsAdapterFactory.Adapters)
            {
                foreach (var existingOutput in adapter.Outputs)
                {
                    // A new output of the same native one: the outputs of the factory may have read their mode already
                    var nativeOutput = existingOutput.NativeOutput;
                    nativeOutput.AddRef();
                    using var output = new GraphicsOutput(adapter, nativeOutput);

                    Assert.True(output.CurrentDisplayMode.HasValue, $"{output.Description} of {adapter.Description} has no current display mode");
                    outputCount++;
                }
            }
        }
        finally
        {
            GlobalLogger.GlobalMessageLogged -= Collect;
        }

        // WARP, which the tests use unless STRIDE_TESTS_GPU=1, has no output
        Skip.If(outputCount == 0, "No adapter has an output.");
        Assert.True(errors.Count == 0, string.Join("\n", errors));
    }
}

#endif
