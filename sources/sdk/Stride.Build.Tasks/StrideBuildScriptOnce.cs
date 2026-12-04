// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Stride.Build.Tasks;

/// <summary>
/// Compiles a file-based app (a script started with <c>dotnet run --file</c>) once, so that the builds running in
/// parallel can start it with <c>--no-build</c>.
/// </summary>
/// <remarks>
/// Parallel <c>dotnet run --file</c> of a script that isn't compiled yet all compile it into the same cache folder,
/// and fail (https://github.com/dotnet/sdk/issues/52773; once it's fixed, this task can go). A stamp in the temp
/// folder records the script's size and time, and the compiled DLL, when it was last compiled: the check is these two
/// file reads, and only a mismatch compiles, under a mutex shared by every build.
/// </remarks>
public class StrideBuildScriptOnce : Task
{
    [Required]
    public string Script { get; set; }

    /// <summary>The folder <c>dotnet</c> is started in, which picks the SDK through its global.json.</summary>
    [Required]
    public string WorkingDirectory { get; set; }

    public override bool Execute()
    {
        var script = Path.GetFullPath(Script);
        var id = PathHash(script);
        var stamp = Path.Combine(Path.GetTempPath(), "stride", "BuildScripts", id + ".stamp");
        var key = ScriptKey(script);
        if (IsFresh(stamp, key))
            return true;

        using (var mutex = new Mutex(false, @"Global\StrideBuildScript-" + id))
        {
            try { mutex.WaitOne(); } catch (AbandonedMutexException) { /* the holder died: the check below sees what it left */ }
            try
            {
                if (IsFresh(stamp, key))
                    return true;
                Log.LogMessage(MessageImportance.Normal, $"Compiling {script}");
                if (!RunDotnet($"build \"{script}\"", out _))
                    return false;
                // Evaluation only: the path of the DLL that dotnet run --no-build starts
                if (!RunDotnet($"build \"{script}\" -getProperty:TargetPath", out var output))
                    return false;
                var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0)
                {
                    Log.LogError($"dotnet build \"{script}\" -getProperty:TargetPath gave no path");
                    return false;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(stamp));
                File.WriteAllText(stamp, key + "\n" + lines[lines.Length - 1].Trim() + "\n");
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        }
        return true;
    }

    // Fresh: the script is the one compiled (dotnet run compiles again on a change of its time, too) and the DLL is still
    // in the cache, which the SDK and temp folder cleanups delete
    private static bool IsFresh(string stamp, string key)
    {
        if (!File.Exists(stamp))
            return false;
        var lines = File.ReadAllLines(stamp);
        return lines.Length >= 2 && lines[0] == key && File.Exists(lines[1]);
    }

    private static string ScriptKey(string script)
    {
        var info = new FileInfo(script);
        return info.Length + " " + info.LastWriteTimeUtc.Ticks;
    }

    private static string PathHash(string path)
    {
        using (var sha = SHA256.Create())
        {
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(path.ToLowerInvariant()));
            var hex = new StringBuilder();
            for (var i = 0; i < 8; i++)
                hex.Append(hash[i].ToString("x2"));
            return hex.ToString();
        }
    }

    private bool RunDotnet(string arguments, out string output)
    {
        var startInfo = new ProcessStartInfo("dotnet", arguments)
        {
            WorkingDirectory = WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var text = new StringBuilder();
        using (var process = new Process { StartInfo = startInfo })
        {
            DataReceivedEventHandler append = (_, e) => { if (e.Data != null) lock (text) text.AppendLine(e.Data); };
            process.OutputDataReceived += append;
            process.ErrorDataReceived += append;
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            process.WaitForExit();
            output = text.ToString();
            if (process.ExitCode == 0)
            {
                Log.LogMessage(MessageImportance.Low, output);
                return true;
            }
            Log.LogError($"dotnet {arguments} exited with code {process.ExitCode}:\n{output}");
            return false;
        }
    }
}
