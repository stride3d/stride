// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Core.Assets;

/// <summary>
/// An enum representing the user answer to a package upgrade request.
/// </summary>
public enum PackageUpgradeRequestedAnswer
{
    /// <summary>
    /// The related package should be upgraded.
    /// </summary>
    Upgrade,
    /// <summary>
    /// The related package and all following packages should be upgraded.
    /// </summary>
    UpgradeAll,
    /// <summary>
    /// The related package should not be upgraded.
    /// </summary>
    DoNotUpgrade,
    /// <summary>
    /// The related package and all following packages should not be upgraded.
    /// </summary>
    DoNotUpgradeAny,
    /// <summary>
    /// The related package should be upgraded from the versions its references were raised to by hand (a NuGet update), not from
    /// its upgrade record: the steps between the two count as done by hand.
    /// </summary>
    UpgradeFromReferences,
    /// <summary>
    /// The related package and all following packages should be upgraded as with <see cref="UpgradeFromReferences"/>.
    /// </summary>
    UpgradeAllFromReferences,
}
