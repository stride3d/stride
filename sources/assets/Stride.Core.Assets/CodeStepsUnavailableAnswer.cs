// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Core.Assets;

/// <summary>
/// What to do with the projects whose code steps can't run (see <see cref="PackageLoadParameters.CodeStepsUnavailable"/>).
/// </summary>
public enum CodeStepsUnavailableAnswer
{
    /// <summary>Their upgrade stops before changing anything: it runs once the reason is fixed.</summary>
    Stop,

    /// <summary>
    /// They are upgraded without their code steps: the upgrade report lists each of these steps as not run, with the places of
    /// the code that have a name it changes.
    /// </summary>
    UpgradeWithoutCodeSteps,
}
