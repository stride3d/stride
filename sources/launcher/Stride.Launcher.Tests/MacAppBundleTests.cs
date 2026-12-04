// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using Stride.Launcher.Services;
using Xunit;

namespace Stride.Launcher.Tests;

public sealed class MacAppBundleTests : IDisposable
{
    static readonly byte[] Stub = [0xcf, 0xfa, 0xed, 0xfe];
    static readonly byte[] Icns = [1, 2, 3];

    readonly string folder = Path.Combine(Path.GetTempPath(), "stride-bundle-tests-" + Guid.NewGuid().ToString("N"));
    readonly string bundle;
    readonly List<string> log = [];
    readonly List<string> signed = [];

    public MacAppBundleTests()
    {
        bundle = Path.Combine(folder, "Stride Launcher.app");
        Directory.CreateDirectory(folder);
    }

    public void Dispose()
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
    }

    static MacAppBundle Launcher => LauncherBundle.Bundle;

    /// <summary>
    /// A bundle is written once per version, and macOS asks again when its contents change: a change of the <c>Info.plist</c>
    /// or the icon raises the version when the bundles already written need it. The launcher's icon is read as the launcher
    /// reads it before Avalonia starts, when it hands off to the bundle.
    /// </summary>
    [Fact]
    public void Contents_ArePinned()
    {
        Assert.Equal(1, Launcher.Version);
        Assert.Equal("295813db68b054da1e161b0b8f175fd0a8f3c72f6e4328e77f9bcb1e579f9ccf", Sha256(System.Text.Encoding.UTF8.GetBytes(Launcher.InfoPlist())));
        Assert.Equal("d98f01267ba2356436b36d2e36801cc871f3c1904dbb85ce89ab4d4ece73404f", Sha256(LauncherBundle.Icns()));
        Assert.Equal(2, MacAppBundle.GameStudio.Version);
        Assert.Equal("5429b630b364d7dc43daf0ebea4711afe9b1336d8df2b369a18349da20737a62", Sha256(System.Text.Encoding.UTF8.GetBytes(MacAppBundle.GameStudio.InfoPlist())));
    }

    /// <summary>The requests that Game Studio, the launcher and the CLI write run only in a bundle whose stub reads them.</summary>
    [Fact]
    public void GameStudio_RunsTheRequests()
        => Assert.True(MacAppBundle.GameStudio.Version >= MacBundleStart.MinimumGameStudioVersion);

    [Theory]
    [InlineData(LauncherBundle.Identifier)]
    [InlineData("com.stride3d.gamestudio")]
    public void InfoPlist_RunsTheStubAndAsksForDocuments(string identifier)
    {
        var bundle = identifier == LauncherBundle.Identifier ? Launcher : MacAppBundle.GameStudio;
        var entries = Entries(bundle.InfoPlist());

        Assert.Equal(identifier, entries["CFBundleIdentifier"].Value);
        Assert.Equal(bundle.Version.ToString(), entries["CFBundleVersion"].Value);
        Assert.Equal("stride-app-stub", entries["CFBundleExecutable"].Value);
        Assert.Contains("Documents folder", entries["NSDocumentsFolderUsageDescription"].Value);
        Assert.Equal("true", entries["LSUIElement"].Name.LocalName);
        // Finder shows the bundle as an app: the note says where the program is.
        Assert.Equal(bundle.Note, entries["CFBundleGetInfoString"].Value);
        Assert.Contains(identifier == LauncherBundle.Identifier ? "stride-launcher" : "Stride.GameStudio.Avalonia.Desktop", bundle.Note);
    }

    [Fact]
    public void InstalledVersion_IsZeroWithoutAVersion()
    {
        Assert.Equal(0, MacBundleStart.InstalledVersion(bundle));
        WritePlist("<?xml version=\"1.0\"?><plist version=\"1.0\"><dict><key>CFBundleExecutable</key><string>stride-launcher</string></dict></plist>");
        Assert.Equal(0, MacBundleStart.InstalledVersion(bundle));
        WritePlist("bplist00");
        Assert.Equal(0, MacBundleStart.InstalledVersion(bundle));
        WritePlist(Launcher.InfoPlist());
        Assert.Equal(Launcher.Version, MacBundleStart.InstalledVersion(bundle));
    }

    [Fact]
    public void Update_WritesASignedBundle_OnlyWhenMissingOrOlder()
    {
        Assert.True(Update());
        Assert.Equal([Staging], signed);
        Assert.Equal(Stub, File.ReadAllBytes(Path.Combine(bundle, "Contents", "MacOS", "stride-app-stub")));
        Assert.Equal(Icns, File.ReadAllBytes(Path.Combine(bundle, "Contents", "Resources", "AppIcon.icns")));
        Assert.Equal(Launcher.InfoPlist(), File.ReadAllText(Path.Combine(bundle, "Contents", "Info.plist")));
        Assert.Equal(Launcher.ReadMe(), File.ReadAllText(Path.Combine(bundle, "Contents", "Resources", "README.txt")));
        Assert.False(Directory.Exists(Staging));

        // Signed again, codesign changed the stub: the version tells that it is up to date, not the bytes.
        File.WriteAllBytes(Path.Combine(bundle, "Contents", "MacOS", "stride-app-stub"), [9]);
        Assert.True(Update());
        Assert.Single(signed);

        WritePlist(Launcher.InfoPlist().Replace($"<string>{Launcher.Version}</string>", $"<string>{Launcher.Version + 1}</string>"));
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
        Assert.Equal(Launcher.Version, MacBundleStart.InstalledVersion(bundle));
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

    /// <summary>Several Game Studios can start at once: one writes the bundle, the others wait, then find it written.</summary>
    [Fact]
    public async Task Update_WaitsForAnotherWriter()
    {
        var writing = new FileStream(Path.Combine(folder, ".Stride Launcher.app.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var waiting = Task.Run(() => Update());
        await Task.Delay(500);
        Assert.False(waiting.IsCompleted);

        // The other writer finishes.
        WritePlist(Launcher.InfoPlist());
        File.WriteAllBytes(Path.Combine(bundle, "Contents", "MacOS", "stride-app-stub"), Stub);
        writing.Dispose();

        Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(signed);
    }

    [Fact]
    public void Remove_DeletesTheBundleAndWhatWritingLeft()
    {
        Assert.True(Update());
        Directory.CreateDirectory(Staging);

        MacAppBundle.Remove(bundle, log.Add);

        Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
        Assert.Equal($"Deleted {bundle}.", log[^1]);
    }

    /// <summary>Without a bundle, nothing is written, not even the lock: <c>~/Applications</c> may not exist.</summary>
    [Fact]
    public void Remove_WithoutBundle_DoesNothing()
    {
        Directory.Delete(folder);

        MacAppBundle.Remove(bundle, log.Add);

        Assert.False(Directory.Exists(folder));
        Assert.Empty(log);
    }

    [Fact]
    public void OpenArguments_StartANewInstance()
    {
        Assert.Equal(["-n", "/A.app"], MacBundleStart.OpenArguments("/A.app", []));
        Assert.Equal(["-n", "/A.app", "--args", "a b", "-c"], MacBundleStart.OpenArguments("/A.app", ["a b", "-c"]));
    }

    string Staging => Path.Combine(folder, ".Stride Launcher.app.new");

    bool Update(bool sign = true) => Launcher.Update(bundle, () => Stub, () => Icns, path =>
    {
        signed.Add(path);
        return sign;
    }, log.Add);

    void WritePlist(string text)
    {
        var plist = Path.Combine(bundle, "Contents", "Info.plist");
        Directory.CreateDirectory(Path.Combine(bundle, "Contents", "MacOS"));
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
