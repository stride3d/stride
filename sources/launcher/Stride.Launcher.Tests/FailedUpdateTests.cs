// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Launcher.Services;
using Xunit;

namespace Stride.Launcher.Tests;

public sealed class FailedUpdateTests : IDisposable
{
    static readonly DateTime Now = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    readonly string folder = Path.Combine(Path.GetTempPath(), "stride-failed-update-" + Guid.NewGuid().ToString("N"));

    string FilePath => Path.Combine(folder, "failed");

    public void Dispose()
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, true);
    }

    [Fact]
    public void Offer_WithoutFailure_IsMandatory()
    {
        Assert.Equal(UpdateOffer.Mandatory, FailedUpdate.Offer(null, "7.0.2", Now));
    }

    [Fact]
    public void Offer_OfANewerVersionThanTheFailedOne_IsMandatory()
    {
        Assert.Equal(UpdateOffer.Mandatory, FailedUpdate.Offer(new FailedUpdate("7.0.2", Now.AddDays(3)), "7.0.3", Now));
    }

    [Fact]
    public void Offer_OfTheFailedVersion_Asks()
    {
        Assert.Equal(UpdateOffer.Ask, FailedUpdate.Offer(new FailedUpdate("7.0.2"), "7.0.2", Now));
    }

    [Fact]
    public void Offer_OfTheFailedVersion_PutOff_IsPutOffUntilTheEnd()
    {
        var failed = new FailedUpdate("7.0.2", Now + FailedUpdate.PutOffTime);

        Assert.Equal(UpdateOffer.PutOff, FailedUpdate.Offer(failed, "7.0.2", Now.AddDays(6)));
        Assert.Equal(UpdateOffer.Ask, FailedUpdate.Offer(failed, "7.0.2", Now.AddDays(7).AddMinutes(1)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WriteThenRead_GivesTheSameFailure(bool putOff)
    {
        var failed = new FailedUpdate("7.0.2", putOff ? Now + FailedUpdate.PutOffTime : null);

        failed.Write(FilePath);

        Assert.Equal(failed, FailedUpdate.Read(FilePath));
    }

    [Fact]
    public void Read_WithoutFile_IsNull()
    {
        Assert.Null(FailedUpdate.Read(FilePath));
    }

    [Fact]
    public void Read_OfAnEmptyFile_IsNull()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(FilePath, "");

        Assert.Null(FailedUpdate.Read(FilePath));
    }
}
