// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Stride.Core.Assets.Editor;
using Stride.Core.Assets.Editor.Settings;

namespace Stride.GameStudio.AutoTesting;

/// <summary>
/// Stride.GameStudio.AutoTesting runner entry point. Hosts Stride.GameStudio in-process and
/// wires <see cref="UITestHost"/> into the WPF Application via the appHosted callback.
///
/// CLI:
///   AutoTesting.exe --test-dll &lt;path&gt; --run-dir &lt;dir&gt; [--test-name &lt;class&gt;] [project.sln] [GS args...]
/// </summary>
internal static class Program
{
    /// <summary>The file Game Studio and the capture client write their checkpoints to, in the folder of the run.</summary>
    internal static string GameStudioDiagLogPath { get; private set; } = null!;

    [ThreadStatic]
    private static bool inFirstChanceDiag;

    [STAThread]
    public static int Main(string[] osArgs)
    {
        // Bypasses the adapter-needs-an-output filter in GraphicsDeviceManager.FindBestDevices,
        // so headless runners (no DXGI outputs) can still pick a hardware adapter or fall back
        // to WARP. Must be set before any Stride code runs.
        Environment.SetEnvironmentVariable("STRIDE_GRAPHICS_SOFTWARE_RENDERING", "1");

        // The pinned WARP (d3d10warp.dll, 1.0.13 or later) makes DWM crash in a loop while a Direct3D 12
        // Swap-Chain presents on an indirect display (IDD) virtual monitor: present through Direct3D 11.
        // Remove once the pinned WARP has a fix.
        Environment.SetEnvironmentVariable("STRIDE_GRAPHICS_PRESENT_THROUGH_D3D11", "1");

        // Graphics assemblies live in per-API subfolders; pick one (--graphics-api or STRIDE_GRAPHICS_API)
        // before anything loads them. Game Studio's own exe does this through its NuGet resolver startup.
        Stride.Core.Assets.GraphicsApiHostResolver.Setup(Stride.Core.Assets.GraphicsApiSelector.Resolve());
        if (Stride.Core.Assets.GraphicsApiSelector.StartupError is { } graphicsApiError)
        {
            Console.Error.WriteLine(graphicsApiError);
            return 2;
        }

        // Parse our own args. Anything we don't recognise is forwarded to Stride.GameStudio.Run.
        string? testDll = null;
        string? testName = null;
        string? runDir = null;
        var gsArgs = new List<string>();
        for (var i = 0; i < osArgs.Length; i++)
        {
            if (osArgs[i] == "--test-dll" && i + 1 < osArgs.Length)
            {
                testDll = osArgs[++i];
            }
            else if (osArgs[i] == "--test-name" && i + 1 < osArgs.Length)
            {
                testName = osArgs[++i];
            }
            else if (osArgs[i] == "--run-dir" && i + 1 < osArgs.Length)
            {
                runDir = Path.GetFullPath(osArgs[++i]);
            }
            else
            {
                gsArgs.Add(osArgs[i]);
            }
        }
        if (testDll is null || runDir is null)
        {
            Console.Error.WriteLine("usage: Stride.GameStudio.AutoTesting --test-dll <path> --run-dir <dir> [--test-name <class>] [project.sln] [GS args...]");
            return 2;
        }
        if (!File.Exists(testDll))
        {
            Console.Error.WriteLine($"Test DLL not found: {testDll}");
            return 2;
        }

        // Each run starts from no settings, as on CI, and creates its projects and logs in an empty folder: the user's
        // settings stay as they are, and a new project gets the name of its template, without a number.
        if (Directory.Exists(runDir))
            Directory.Delete(runDir, recursive: true);
        EditorPath.UserDataPath = Directory.CreateDirectory(Path.Combine(runDir, "settings")).FullName;
        InternalSettings.TemplatesWindowDialogLastNewSessionTemplateDirectory.SetValue(Directory.CreateDirectory(Path.Combine(runDir, "projects")).FullName);

        // GS's crash handler only exits with a code; capture every exception (including the swallowed ones) to a diag log.
        var diagPath = Path.Combine(runDir, "autotest-diag.log");
        GameStudioDiagLogPath = Path.Combine(runDir, "gs-diag.log");
        // Serialized and share-tolerant so concurrent writes don't throw inside the first-chance handler
        var diagLock = new object();
        void Diag(string msg)
        {
            try
            {
                lock (diagLock)
                {
                    using var stream = new FileStream(diagPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                    using var writer = new StreamWriter(stream);
                    writer.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} {msg}");
                }
            }
            catch { }
        }
        Diag($"AutoTesting.Main entered. testDll={testDll} testName={testName} gsArgs=[{string.Join(", ", gsArgs)}]");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Diag($"UnhandledException terminating={e.IsTerminating}: {e.ExceptionObject}");
        // Re-entrancy guard: an exception during Diag would re-enter this handler and overflow the stack
        AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
        {
            if (inFirstChanceDiag)
                return;
            inFirstChanceDiag = true;
            try { Diag($"FirstChance: {e.Exception.GetType().Name}: {e.Exception.Message}"); }
            finally { inFirstChanceDiag = false; }
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Diag("ProcessExit");
        // Game Studio only routes its log to the debugger; keep the warnings and errors (graphics validation
        // among them) in the diag log.
        Stride.Core.Diagnostics.GlobalLogger.GlobalMessageLogged += message =>
        {
            if (message.Type < Stride.Core.Diagnostics.LogMessageType.Warning)
                return;
            var line = $"LOG [{message.Module}] {message.Type}: {message.Text}";
            if (message.ExceptionInfo is { } exception)
                line += Environment.NewLine + exception;
            Diag(line);
            // Also to stderr, which the test shows: the debug layer's live-object report at exit is too long for that
            if (!message.Text.Contains("Live "))
                Console.Error.WriteLine(line);
        };

        UITestHost? host = null;
        try
        {
            Stride.GameStudio.Program.Run(gsArgs, (app, dispatcher) =>
            {
                Diag("appHosted callback fired; constructing UITestHost");
                host = new UITestHost(dispatcher, testDll, testName);
                host.Start();
                Diag("UITestHost.Start returned");
            }, GameStudioDiagLogPath);
            Diag("Stride.GameStudio.Program.Run returned");
        }
        catch (Exception ex)
        {
            Diag($"EXCEPTION escaped Program.Run: {ex}");
            throw;
        }

        return host?.ExitCode ?? 0;
    }
}
