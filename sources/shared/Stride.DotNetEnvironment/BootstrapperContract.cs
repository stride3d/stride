// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.DotNetEnvironment;

/// <summary>
/// All that the Windows bootstrapper and the launcher tool know of each other, besides the arguments it passes on and
/// <see cref="StartHandshake.TokenVariable"/>. It stays this small, so that any bootstrapper version can start any tool version.
/// </summary>
internal static class BootstrapperContract
{
    /// <summary>The path of the bootstrapper that started the launcher.</summary>
    public const string PathVariable = "STRIDE_LAUNCHER_BOOTSTRAPPER";

    /// <summary>The launcher runs it after it installed the bootstrapper: it finds dotnet and the tool's executable, and exits with 0.</summary>
    public const string SelfTestArgument = "/self-test";

    /// <summary>The launcher's exit code when the user cancelled <c>/uninstall</c>: the bootstrapper then keeps the tool.</summary>
    public const int UninstallCancelledExitCode = -201;
}
