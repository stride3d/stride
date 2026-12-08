// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Xunit;

namespace Stride.Cli.Tests;

public sealed class UpgradeRecordTests : IDisposable
{
    private readonly string project = Path.Combine(Path.GetTempPath(), "Stride.Cli.Tests", Guid.NewGuid().ToString("N"), "Game.csproj");

    public UpgradeRecordTests() => Directory.CreateDirectory(Path.GetDirectoryName(project)!);

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(project)!, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void RecordsGiveTheirUpgraderVersionStepsLeftAndBackup()
    {
        File.WriteAllText(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <StrideUpgradeRecord Include="Stride" Version="4.5.5" Unfinished="Stride-4.5.5-C1; Stride-4.5.5-P2;Put the files back as they were" Backup="upgrade-backup\20261208" />
                <StrideUpgradeRecord Include="MyPlugin" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """);

        var records = UpgradeRecord.Read(project);

        Assert.Equal(2, records.Count);
        Assert.Equal("Stride", records[0].Upgrader);
        Assert.Equal("4.5.5", records[0].Version);
        Assert.Equal(["Stride-4.5.5-C1", "Stride-4.5.5-P2", "Put the files back as they were"], records[0].Unfinished);
        Assert.Equal(@"upgrade-backup\20261208", records[0].Backup);
        Assert.Equal(("MyPlugin", "1.0.0", null), (records[1].Upgrader, records[1].Version, records[1].Backup));
        Assert.Empty(records[1].Unfinished);
        // Where the Error List of the Visual Studio extension points
        Assert.Equal([3, 4], records.Select(record => record.Line));
    }

    [Fact]
    public void AProjectThatDoesntLoadHasNoRecord()
    {
        File.WriteAllText(project, "<Project><ItemGroup>");

        Assert.Empty(UpgradeRecord.Read(project));
        Assert.Empty(UpgradeRecord.Read(Path.ChangeExtension(project, ".missing.csproj")));
    }

    [Theory]
    [InlineData("Stride-4.5.5-P2", true)]
    [InlineData("{SecondStepBlocked}-2.0.0-P12", true)]
    [InlineData("Stride-4.5.5-C1", false)]
    [InlineData("Stride-4.5.5-P", false)]
    [InlineData("Put the files back as they were", false)]
    public void OnlyProjectStepsRunAgain(string stepId, bool retryable)
        => Assert.Equal(retryable, UpgradeRecord.IsRetryable(stepId));
}
