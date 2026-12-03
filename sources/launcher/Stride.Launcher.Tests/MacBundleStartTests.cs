// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Xml;
using System.Xml.Linq;
using Xunit;

namespace Stride.Launcher.Tests;

public sealed class MacBundleStartTests : IDisposable
{
    static readonly DateTime Now = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    readonly string folder = Path.Combine(Path.GetTempPath(), "stride-gamestudio-start-tests-" + Guid.NewGuid().ToString("N"));

    public MacBundleStartTests() => Directory.CreateDirectory(folder);

    public void Dispose() => Directory.Delete(folder, recursive: true);

    static MacBundleStart.Request Request => new("/usr/local/share/dotnet/dotnet", ["exec", "/a b/Stride.GameStudio.Avalonia.Desktop.dll", "<&>", ""], "/a b",
        new Dictionary<string, string> { ["PATH"] = "/usr/bin:/bin", ["LANG"] = "en_NZ.UTF-8", ["EMPTY"] = "", ["LESS_TERMCAP_md"] = "\e[01;31m" });

    /// <summary>The stub reads the request with CoreFoundation: an XML property list of one dictionary, named by a Guid.</summary>
    [Fact]
    public void Write_GivesAPropertyList()
    {
        var id = MacBundleStart.Write(folder, Request, Now);

        Assert.True(Guid.TryParseExact(id, "N", out _));
        Assert.Equal(id, id.ToLowerInvariant());
        var entries = Entries(File.ReadAllText(Path.Combine(folder, id + ".plist")));
        Assert.Equal(Request.FileName, entries["Program"].Value);
        Assert.Equal(Request.Arguments, entries["Arguments"].Elements("string").Select(e => e.Value));
        Assert.Equal(Request.WorkingDirectory, entries["WorkingDirectory"].Value);
        // Data, since XML can't hold the escape character of the terminal's variables.
        Assert.Equal("data", entries["Environment"].Name.LocalName);
        var environment = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(entries["Environment"].Value));
        Assert.Equal("EMPTY=\0LANG=en_NZ.UTF-8\0LESS_TERMCAP_md=\e[01;31m\0PATH=/usr/bin:/bin\0", environment);
    }

    /// <summary>A name with <c>=</c> can't be a variable of a C environment.</summary>
    [Fact]
    public void EnvironmentBlock_LeavesOutWhatCantBeAVariable()
        => Assert.Equal("A=1\0"u8.ToArray(), MacBundleStart.EnvironmentBlock(new Dictionary<string, string> { ["A"] = "1", ["B=C"] = "2", [""] = "3" }));

    /// <summary>A program or an argument that XML can't hold makes the caller start Game Studio itself.</summary>
    [Fact]
    public void RequestPlist_RefusesWhatXmlCannotHold()
        => Assert.Throws<ArgumentException>(() => MacBundleStart.RequestPlist(Request with { Arguments = ["\e"] }));

    [Fact]
    public void Write_DeclaresUtf8()
        => Assert.StartsWith("<?xml version=\"1.0\" encoding=\"utf-8\"?>", MacBundleStart.RequestPlist(Request), StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void Write_DeletesTheOldRequests()
    {
        var old = Write(Now.AddMinutes(-5));
        var recent = Write(Now.AddSeconds(-5));

        Write(Now);

        Assert.False(File.Exists(Path.Combine(folder, old + ".plist")));
        Assert.True(File.Exists(Path.Combine(folder, recent + ".plist")));
    }

    // Written at the time it is said to be.
    string Write(DateTime time)
    {
        var id = MacBundleStart.Write(folder, Request, time);
        File.SetLastWriteTimeUtc(Path.Combine(folder, id + ".plist"), time);
        return id;
    }

    /// <summary>The value of each key of the plist's dictionary.</summary>
    static Dictionary<string, XElement> Entries(string plist)
    {
        using var reader = XmlReader.Create(new StringReader(plist), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
        var elements = XDocument.Load(reader).Root!.Element("dict")!.Elements().ToList();
        return Enumerable.Range(0, elements.Count / 2).ToDictionary(i => elements[2 * i].Value, i => elements[2 * i + 1]);
    }
}
