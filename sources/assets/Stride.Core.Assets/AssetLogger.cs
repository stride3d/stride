// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Assets.Diagnostics;
using Stride.Core.Diagnostics;
using Stride.Core.Serialization.Contents;

namespace Stride.Core.Assets;

internal sealed class AssetLogger : Logger
{
    private readonly Package? package;
    private readonly IReference? assetReference;
    private readonly string assetFullPath;
    private readonly ILogger loggerToForward;

    public AssetLogger(Package? package, IReference? assetReference, string assetFullPath, ILogger loggerToForward)
    {
        this.package = package;
        this.assetReference = assetReference;
        this.assetFullPath = assetFullPath;
        this.loggerToForward = loggerToForward;
        ActivateLog(LogMessageType.Debug);
    }

    protected override void LogRaw(ILogMessage logMessage)
    {
        // A message that names its file keeps it, with its position: an error in a shader is in the shader, not in the asset
        loggerToForward?.Log(logMessage is AssetLogMessage { File.Length: > 0 } ? logMessage : AssetLogMessage.From(package, assetReference, logMessage, assetFullPath));
    }
}
