// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Xml;
using System.Xml.Linq;

// Shared by source between the launcher, the CLI and Game Studio, which all start Game Studio in its macOS bundle. Requests
// of one version are run by the bundle stub of another: keys are only added, and the stub ignores those it doesn't know.
namespace Stride;

/// <summary>
/// Starts Game Studio in its macOS application bundle, <see cref="GameStudioPath"/>, which Game Studio writes: the start line
/// goes in a request, and the bundle is opened with the name of the request. Its stub (<c>MacAppStub/stride-app-stub.c</c>)
/// reads the request, starts Game Studio as its child and waits for it.
/// </summary>
/// <remarks>
/// Any program can open a bundle with arguments, so they name a request in the user's temporary folder, never a program.
/// </remarks>
internal static class MacBundleStart
{
    /// <summary>The name of the bundle that Game Studio runs in.</summary>
    public const string GameStudioName = "Stride Game Studio";

    /// <summary>
    /// Set by the stub for the Game Studio it starts, to the path of its bundle: that Game Studio starts its next processes
    /// there too, so that the Dock keeps showing its name.
    /// </summary>
    public const string GameStudioVariable = "STRIDE_GAMESTUDIO_BUNDLE";

    /// <summary>The first <c>CFBundleVersion</c> of the Game Studio bundle whose stub runs the requests.</summary>
    public const int MinimumGameStudioVersion = 2;

    // confstr(3): the per-user temporary folder, which the stub reads too; TMPDIR is the same unless a shell changed it.
    const int DarwinUserTempDir = 65537;

    public static string GameStudioPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications", GameStudioName + ".app");

    [SupportedOSPlatform("macos")]
    public static string RequestFolder => Path.Combine(UserTempFolder(), "stride", "gamestudio-start");

    /// <summary>The start line of a Game Studio, with its whole environment.</summary>
    public sealed record Request(string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory, IReadOnlyDictionary<string, string> Environment);

    /// <summary>
    /// Starts <paramref name="start"/> in <see cref="GameStudioPath"/>, and returns whether it did. It doesn't when the bundle
    /// is missing or older than <see cref="MinimumGameStudioVersion"/>, when the program is not a full path, which the stub
    /// requires, or when <c>open</c> fails, as without a GUI session (SSH): why is in <paramref name="log"/>, and the caller
    /// starts Game Studio itself.
    /// </summary>
    [SupportedOSPlatform("macos")]
    public static bool StartGameStudio(ProcessStartInfo start, Action<string> log)
    {
        if (InstalledVersion(GameStudioPath) < MinimumGameStudioVersion)
            return false;
        if (!Path.IsPathRooted(start.FileName))
        {
            log($"The bundle starts a program by its full path only, not {start.FileName}.");
            return false;
        }
        var folder = RequestFolder;
        string id;
        try
        {
            var environment = start.Environment.Where(e => e.Value != null).ToDictionary(e => e.Key, e => e.Value!);
            var workingDirectory = start.WorkingDirectory is { Length: > 0 } directory ? directory : Environment.CurrentDirectory;
            id = Write(folder, new Request(start.FileName, [.. start.ArgumentList], workingDirectory, environment), DateTime.UtcNow);
        }
        // ArgumentException: a character that XML can't hold, in the program, an argument or the folder
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log($"Could not write the request to start Game Studio: {e.Message}");
            return false;
        }
        if (Open(OpenArguments(GameStudioPath, [id]), log))
            return true;
        TryDelete(RequestPath(folder, id));
        return false;
    }

    /// <summary>A request older than this is not run: the bundle opened for it didn't start. The stub has the same limit.</summary>
    static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(1);

    /// <summary>Writes <paramref name="request"/> in <paramref name="folder"/>, deletes the requests that are too old, and returns its name.</summary>
    public static string Write(string folder, Request request, DateTime now)
    {
        Directory.CreateDirectory(folder);
        foreach (var old in Directory.EnumerateFiles(folder, "*.plist"))
        {
            if (now - File.GetLastWriteTimeUtc(old) > MaxAge)
                TryDelete(old);
        }
        var id = Guid.NewGuid().ToString("N");
        File.WriteAllText(RequestPath(folder, id), RequestPlist(request), new UTF8Encoding(false));
        return id;
    }

    /// <summary>
    /// The property list of <paramref name="request"/>, which the stub reads with CoreFoundation. The environment is data: the
    /// variables as <c>NAME=value</c>, each ended by a NUL byte, since values can hold characters that XML can't, as the escape
    /// sequences of a terminal's <c>LESS_TERMCAP_*</c>.
    /// </summary>
    internal static string RequestPlist(Request request)
    {
        static XElement Text(string value) => new("string", value);
        var dictionary = new XElement("dict",
            new XElement("key", "Program"), Text(request.FileName),
            new XElement("key", "Arguments"), new XElement("array", request.Arguments.Select(Text)),
            new XElement("key", "WorkingDirectory"), Text(request.WorkingDirectory),
            new XElement("key", "Environment"), new XElement("data", Convert.ToBase64String(EnvironmentBlock(request.Environment))));
        var document = new XDocument(new XDeclaration("1.0", "UTF-8", null),
            new XDocumentType("plist", "-//Apple//DTD PLIST 1.0//EN", "http://www.apple.com/DTDs/PropertyList-1.0.dtd", null),
            new XElement("plist", new XAttribute("version", "1.0"), dictionary));
        using var writer = new Utf8StringWriter();
        document.Save(writer);
        return writer.ToString();
    }

    /// <summary>The variables as <c>NAME=value</c> in UTF-8, each ended by a NUL byte, as a C environment holds them.</summary>
    internal static byte[] EnvironmentBlock(IReadOnlyDictionary<string, string> environment)
    {
        var block = new StringBuilder();
        foreach (var (name, value) in environment.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            // Neither can be a variable of a C environment.
            if (name.Length == 0 || name.Contains('=') || name.Contains('\0') || value.Contains('\0'))
                continue;
            block.Append(name).Append('=').Append(value).Append('\0');
        }
        return Encoding.UTF8.GetBytes(block.ToString());
    }

    /// <summary>
    /// The <c>CFBundleVersion</c> of the bundle at <paramref name="bundle"/>; 0 when no bundle is there, or one without it, as
    /// those whose executable was a script.
    /// </summary>
    public static int InstalledVersion(string bundle)
    {
        var plist = Path.Combine(bundle, "Contents", "Info.plist");
        try
        {
            if (!File.Exists(plist))
                return 0;
            using var reader = XmlReader.Create(plist, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
            var entries = XDocument.Load(reader).Root?.Element("dict")?.Elements().ToList() ?? [];
            var key = entries.FindIndex(e => e.Name == "key" && e.Value == "CFBundleVersion");
            return key >= 0 && key + 1 < entries.Count && int.TryParse(entries[key + 1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var version) ? version : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException)
        {
            return 0;
        }
    }

    /// <summary>The arguments of <c>/usr/bin/open</c> that start a new instance of <paramref name="bundle"/> with <paramref name="arguments"/>.</summary>
    public static IReadOnlyList<string> OpenArguments(string bundle, IReadOnlyList<string> arguments)
        => arguments.Count == 0 ? ["-n", bundle] : ["-n", bundle, "--args", .. arguments];

    /// <summary>
    /// Runs <c>/usr/bin/open</c> with <paramref name="arguments"/>, and returns whether it started the bundle. It fails, for
    /// example, without a GUI session (SSH); why is in <paramref name="log"/>.
    /// </summary>
    [SupportedOSPlatform("macos")]
    public static bool Open(IReadOnlyList<string> arguments, Action<string> log)
    {
        var start = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false, RedirectStandardError = true };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start) ?? throw new InvalidOperationException("open did not start.");
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode == 0)
                return true;
            log($"open {string.Join(' ', arguments)} ended with {process.ExitCode}: {error.Trim()}");
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            log($"Could not run open: {e.Message}");
        }
        return false;
    }

    static string RequestPath(string folder, string id) => Path.Combine(folder, id + ".plist");

    [SupportedOSPlatform("macos")]
    static string UserTempFolder()
    {
        var buffer = new byte[1024];
        var length = (int)Confstr(DarwinUserTempDir, buffer, (nuint)buffer.Length);
        return length > 1 && length <= buffer.Length ? Encoding.UTF8.GetString(buffer, 0, length - 1) : Path.GetTempPath();
    }

    static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Deleted by the next request, once too old.
        }
    }

    [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "confstr")]
    static extern nuint Confstr(int name, byte[] buffer, nuint length);

    // XDocument.Save writes the encoding of its writer into the declaration: UTF-8, not StringWriter's UTF-16.
    sealed class Utf8StringWriter : StringWriter
    {
        public override Encoding Encoding => new UTF8Encoding(false);
    }
}
