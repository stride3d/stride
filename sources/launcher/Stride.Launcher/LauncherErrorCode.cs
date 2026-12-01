// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.DotNetEnvironment;

namespace Stride.Launcher;

/// <summary>
/// An enum representing error codes returned by the launcher process.
/// </summary>
public enum LauncherErrorCode
{
    Success = 0,

    // Non-error values (positive)
    ServerAlreadyRunning = 1,
    UpdateRunning = 2,

    // RunServer errors: -1 to -100
    ErrorWhileRunningServer = -1, // We don't have a more accurate error for the moment.
    ErrorWhileInitializingServer = -2,

    // UpdateTargets errors: -101 to -200
    ErrorUpdatingTargetFiles = -101, // We don't have a more accurate error for the moment.

    // Uninstall errors: -201 to -300
    UninstallCancelled = BootstrapperContract.UninstallCancelledExitCode,
    ErrorWhileUninstalling = -202, // We don't have a more accurate error for the moment.

    UnknownError = -10000
}
