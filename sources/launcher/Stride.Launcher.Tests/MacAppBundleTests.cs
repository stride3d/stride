// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using Stride.DotNetEnvironment;
using Stride.Launcher.Services;
using Xunit;

namespace Stride.Launcher.Tests;

public sealed class MacAppBundleTests : IDisposable
{
    static readonly byte[] Stub = [0xcf, 0xfa, 0xed, 0xfe];
    static readonly byte[] Icns = [1, 2, 3];

    readonly string folder = Path.Combine(Path.GetTempPath(), "stride-bundle-tests-" + Guid.NewGuid().ToString("N"));
    readonly string bundle;
    readonly StrideLog log;
    readonly List<string> signed = [];

    public MacAppBundleTests()
    {
        bundle = Path.Combine(folder, "Stride Launcher.app");
        Directory.CreateDirectory(folder);
        log = new StrideLog("test", folder);
    }

    public void Dispose() => Directory.Delete(folder, recursive: true);

    /// <summary>
    /// A bundle is written once per <see cref="MacAppBundle.Version"/>, and macOS asks again when its contents change: a new
    /// <c>Info.plist</c> or icon needs a new version. The icon is read as the launcher reads it before Avalonia starts, when it
    /// hands off to the bundle.
    /// </summary>
    [Fact]
    public void Contents_ChangeOnlyWithTheVersion()
    {
        var icns = DesktopEntry.Icns(DesktopEntry.IconPng()!);

        Assert.Equal(1, MacAppBundle.Version);
        Assert.Equal("1530cc6bd222e51c7086c5421fff71e4c3cf2a413ba8d0dd84a0c418ab431e1c", Sha256(System.Text.Encoding.UTF8.GetBytes(MacAppBundle.Launcher.InfoPlist())));
        Assert.Equal("d98f01267ba2356436b36d2e36801cc871f3c1904dbb85ce89ab4d4ece73404f", Sha256(icns));
    }

    [Fact]
    public void InfoPlist_RunsTheStubAndAsksForDocuments()
    {
        var entries = Entries(MacAppBundle.Launcher.InfoPlist());

        Assert.Equal(MacAppBundle.LauncherIdentifier, entries["CFBundleIdentifier"].Value);
        Assert.Equal(MacAppBundle.Version.ToString(), entries["CFBundleVersion"].Value);
        Assert.Equal("stride-app-stub", entries["CFBundleExecutable"].Value);
        Assert.Contains("Documents folder", entries["NSDocumentsFolderUsageDescription"].Value);
        Assert.Equal("true", entries["LSUIElement"].Name.LocalName);
    }

    [Fact]
    public void InstalledVersion_IsZeroWithoutAVersion()
    {
        Assert.Equal(0, MacAppBundle.InstalledVersion(bundle));
        WritePlist("<?xml version=\"1.0\"?><plist version=\"1.0\"><dict><key>CFBundleExecutable</key><string>stride-launcher</string></dict></plist>");
        Assert.Equal(0, MacAppBundle.InstalledVersion(bundle));
        WritePlist("bplist00");
        Assert.Equal(0, MacAppBundle.InstalledVersion(bundle));
        WritePlist(MacAppBundle.Launcher.InfoPlist());
        Assert.Equal(MacAppBundle.Version, MacAppBundle.InstalledVersion(bundle));
    }

    [Fact]
    public void Update_WritesASignedBundle_OnlyWhenMissingOrOlder()
    {
        Assert.True(Update());
        Assert.Equal([Staging], signed);
        Assert.Equal(Stub, File.ReadAllBytes(Path.Combine(bundle, "Contents", "MacOS", "stride-app-stub")));
        Assert.Equal(Icns, File.ReadAllBytes(Path.Combine(bundle, "Contents", "Resources", "AppIcon.icns")));
        Assert.Equal(MacAppBundle.Launcher.InfoPlist(), File.ReadAllText(Path.Combine(bundle, "Contents", "Info.plist")));
        Assert.False(Directory.Exists(Staging));

        // Signed again, codesign changed the stub: the version tells that it is up to date, not the bytes.
        File.WriteAllBytes(Path.Combine(bundle, "Contents", "MacOS", "stride-app-stub"), [9]);
        Assert.True(Update());
        Assert.Single(signed);

        WritePlist(MacAppBundle.Launcher.InfoPlist().Replace($"<string>{MacAppBundle.Version}</string>", $"<string>{MacAppBundle.Version + 1}</string>"));
        Assert.True(Update());
        Assert.Single(signed);
    }

    /// <summary>The bundle of the script that the launcher wrote before the stub is replaced as a whole.</summary>
    [Fact]
    public void Update_ReplacesTheBundleOfAScript()
    {
        var script = Path.Combine(bundle, "Contents", "MacOS", "stride-launcher");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, "#!/bin/sh\n");
        WritePlist("<?xml version=\"1.0\"?><plist version=\"1.0\"><dict><key>CFBundleExecutable</key><string>stride-launcher</string></dict></plist>");

        Assert.True(Update());

        Assert.False(File.Exists(script));
        Assert.Equal(MacAppBundle.Version, MacAppBundle.InstalledVersion(bundle));
        // Neither the new bundle nor the old one is left next to it.
        Assert.Empty(Directory.GetDirectories(folder, ".*"));
    }

    [Fact]
    public void Update_KeepsTheBundle_WhenSigningFails()
    {
        WritePlist("<?xml version=\"1.0\"?><plist version=\"1.0\"><dict/></plist>");

        Assert.False(Update(sign: false));

        Assert.Equal("<?xml version=\"1.0\"?><plist version=\"1.0\"><dict/></plist>", File.ReadAllText(Path.Combine(bundle, "Contents", "Info.plist")));
        Assert.False(Directory.Exists(Staging));
    }

    [Fact]
    public void OpenArguments_StartANewInstance()
    {
        Assert.Equal(["-n", "/A.app"], MacAppBundle.OpenArguments("/A.app", []));
        Assert.Equal(["-n", "/A.app", "--args", "a b", "-c"], MacAppBundle.OpenArguments("/A.app", ["a b", "-c"]));
    }

    string Staging => Path.Combine(folder, ".Stride Launcher.app.new");

    bool Update(bool sign = true) => MacAppBundle.Launcher.Update(bundle, () => Stub, () => Icns, path =>
    {
        signed.Add(path);
        return sign;
    }, log);

    void WritePlist(string text)
    {
        var plist = Path.Combine(bundle, "Contents", "Info.plist");
        Directory.CreateDirectory(Path.GetDirectoryName(plist)!);
        File.WriteAllText(plist, text);
    }

    /// <summary>The value of each key of the plist's dictionary.</summary>
    static Dictionary<string, XElement> Entries(string plist)
    {
        using var reader = XmlReader.Create(new StringReader(plist), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
        var elements = XDocument.Load(reader).Root!.Element("dict")!.Elements().ToList();
        return Enumerable.Range(0, elements.Count / 2).ToDictionary(i => elements[2 * i].Value, i => elements[2 * i + 1]);
    }

    static string Sha256(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
}
