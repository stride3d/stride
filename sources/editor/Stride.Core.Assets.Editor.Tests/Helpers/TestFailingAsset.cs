// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Assets.Editor.ViewModels;
using Stride.Core.Assets.Presentation.ViewModels;

namespace Stride.Core.Assets.Editor.Tests.Helpers;

/// <summary>
/// An asset whose view model cannot be made (<see cref="TestFailingAssetViewModel"/>): the session that loads it fails to open.
/// </summary>
[DataContract("TestFailingAsset")]
[AssetDescription(".sdtestfailing")]
public sealed class TestFailingAsset : Asset;

/// <summary>
/// The view model of <see cref="TestFailingAsset"/>, which <see cref="FakePluginService"/> gives: it throws once the session
/// view model is made, and keeps that session for the test.
/// </summary>
public sealed class TestFailingAssetViewModel : AssetViewModel<TestFailingAsset>
{
    public const string Error = "The view model of the test asset failed.";

    public TestFailingAssetViewModel(AssetViewModelConstructionParameters parameters)
        : base(parameters)
    {
        LastSession = (SessionViewModel)Session;
        throw new InvalidOperationException(Error);
    }

    /// <summary>
    /// The session for which the last view model was made.
    /// </summary>
    public static SessionViewModel? LastSession { get; private set; }
}
