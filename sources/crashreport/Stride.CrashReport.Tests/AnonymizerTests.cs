// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Text;
using Xunit;

namespace Stride.CrashReport.Tests;

/// <summary>
/// The user name is replaced only where it is one, so a user named like a word of Stride's names (the Mac test machine's
/// <c>stride</c>) keeps the <c>Stride.*</c> names of the report readable.
/// </summary>
public class AnonymizerTests
{
    [Fact]
    public void TextKeepsStrideNamesOfAUserNamedStride()
    {
        var report = """
            CurrentDirectory: /Users/stride/gs-crash-reporter/sources/editor/Stride.GameStudio.Avalonia.Desktop
            at Stride.GameStudio.Avalonia.Program.Main() in /Users/stride/gs-crash-reporter/sources/editor/Stride.GameStudio.Avalonia.Desktop/Program.cs
            at Stride.Core.Assets.Package.Load() in C:\Users\Stride\stride\sources\assets\Stride.Core.Assets\Package.cs
            at Stride.Editor.Run() in /home/stride/stride/sources/editor/Stride.Editor/Editor.cs
            at Stride.Core.Load() in /home/striders/Stride.Core/Load.cs
            """;

        var scrubbed = CrashReportAnonymizer.Scrub(report, "/Users/stride", "stride");

        Assert.Equal("""
            CurrentDirectory: %USERPROFILE%/gs-crash-reporter/sources/editor/Stride.GameStudio.Avalonia.Desktop
            at Stride.GameStudio.Avalonia.Program.Main() in %USERPROFILE%/gs-crash-reporter/sources/editor/Stride.GameStudio.Avalonia.Desktop/Program.cs
            at Stride.Core.Assets.Package.Load() in C:\Users\%USERNAME%\stride\sources\assets\Stride.Core.Assets\Package.cs
            at Stride.Editor.Run() in /home/%USERNAME%/stride/sources/editor/Stride.Editor/Editor.cs
            at Stride.Core.Load() in /home/striders/Stride.Core/Load.cs
            """, scrubbed);
    }

    [Theory]
    [InlineData("stride", "%USERNAME%")]
    [InlineData("Stride", "%USERNAME%")]
    [InlineData("stride studio", "stride studio")]
    [InlineData("Stride.GameStudio", "Stride.GameStudio")]
    public void TextReplacesTheUserNameAsAWholeValue(string value, string expected)
        => Assert.Equal(expected, CrashReportAnonymizer.Scrub(value, null, "stride"));

    [Fact]
    public void DumpKeepsStrideNamesOfAUserNamedStride()
    {
        // Module paths and memory as a dump holds them: NUL-terminated strings, ASCII and UTF-16.
        var dump = Bytes(
            "/Users/stride/x.so\0Stride.GameStudio.dll\0stride\0Stride\0striders\0",
            "USER=stride\0C:\\Users\\Stride\\stride\\Stride.Core.dll\0Stride.Core.Assets\0/home/STRIDE\0");

        CrashReportAnonymizer.Scrub(dump, 0, dump.Length, null, "stride");

        Assert.Equal(Bytes(
            "/Users/xxxxxx/x.so\0Stride.GameStudio.dll\0xxxxxx\0xxxxxx\0striders\0",
            "USER=xxxxxx\0C:\\Users\\xxxxxx\\stride\\Stride.Core.dll\0Stride.Core.Assets\0/home/xxxxxx\0"), dump);
    }

    [Fact]
    public void DumpRegionBoundsAWholeString()
    {
        // A region that holds only the name (a MINIDUMP_STRING without its NUL) is a whole string.
        var dump = Bytes("Stride.stride.", "");

        CrashReportAnonymizer.Scrub(dump, 7, 6, null, "stride");

        Assert.Equal(Bytes("Stride.xxxxxx.", ""), dump);
    }

    private static byte[] Bytes(string ascii, string utf16)
        => Encoding.ASCII.GetBytes(ascii).Concat(Encoding.Unicode.GetBytes(utf16)).ToArray();
}
