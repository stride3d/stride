// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.CommandLine;
using System.Text;
using Xunit;

namespace Stride.Cli.Tests;

public sealed class CompletionCommandTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "Stride.Cli.Tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("bash", "complete -o default -F _stride_complete stride")]
    [InlineData("pwsh", "Register-ArgumentCompleter -Native -CommandName stride")]
    [InlineData("powershell", "Register-ArgumentCompleter -Native -CommandName stride")]
    public void PrintsTheScriptOfTheShell(string shell, string expected)
    {
        var command = new RootCommand();
        command.Subcommands.Add(CompletionCommand.Create());
        using var output = new StringWriter();
        var previousOutput = Console.Out;
        try
        {
            Console.SetOut(output);
            Assert.Equal(0, command.Parse(["completion", shell]).Invoke());
        }
        finally
        {
            Console.SetOut(previousOutput);
        }
        Assert.Contains(expected, output.ToString());
        if (shell == "bash")
            Assert.DoesNotContain('\r', output.ToString());
    }

    [Fact]
    public void AnotherShellIsRefused()
    {
        var command = new RootCommand();
        command.Subcommands.Add(CompletionCommand.Create());

        Assert.NotEmpty(command.Parse(["completion", "zsh"]).Errors);
    }

    [Fact]
    public void TheBashScriptHasUnixLineEndings()
    {
        var file = CompletionCommand.InstallBash(Path.Combine(root, "completions"));

        Assert.Equal(Path.Combine(root, "completions", "stride"), file);
        Assert.DoesNotContain('\r', File.ReadAllText(file));
    }

    [Fact]
    public void TheProfileGetsTheLineOnce()
    {
        var first = CompletionCommand.InstallPowerShell(root);
        var second = CompletionCommand.InstallPowerShell(root);

        Assert.True(first.Added);
        Assert.False(second.Added);
        Assert.True(File.Exists(first.Script));
        Assert.Single(File.ReadAllLines(first.Profile), line => line.Contains("stride-completion.ps1"));
    }

    [Fact]
    public void AUtf16ProfileStaysUtf16()
    {
        // As Windows PowerShell's '>' writes it: UTF-16 with its BOM, here without a last line break
        Directory.CreateDirectory(root);
        var profile = Path.Combine(root, "profile.ps1");
        File.WriteAllText(profile, "Set-Alias g git", Encoding.Unicode);

        CompletionCommand.InstallPowerShell(root);

        var bytes = File.ReadAllBytes(profile);
        Assert.Equal([0xFF, 0xFE], bytes[..2]);
        Assert.Equal(["Set-Alias g git", ". (Join-Path $PSScriptRoot 'stride-completion.ps1')"], File.ReadAllLines(profile, Encoding.Unicode));
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }
}
