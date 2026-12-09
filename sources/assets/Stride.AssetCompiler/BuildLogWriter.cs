// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Stride.Core.Assets.Diagnostics;
using Stride.Core.Diagnostics;

namespace Stride.AssetCompiler
{
    /// <summary>
    /// Writes the messages of the asset compiler as the readers of its output expect them, and the progress of a build.
    /// </summary>
    /// <remarks>
    /// Warnings and errors use the canonical MSBuild format, <c>origin(line,col): warning code: text</c>, so that MSBuild, Visual
    /// Studio and Game Studio recognize them. Info lines are written as they are. With level prefixes (the MSBuild task that runs the
    /// compiler, and the log file), verbose and debug lines start with <c>verbose: </c> and <c>debug: </c>: the task logs them at the
    /// importance of their level, and the progress for Game Studio goes on <c>progress: </c> lines, about every second. The stack trace
    /// of an exception goes on verbose lines after its message.
    /// </remarks>
    internal sealed class BuildLogWriter : LogListener, IAssetBuildProgressDisplay
    {
        // A progress line, for the readers of the log, only in a build that takes longer
        private static readonly TimeSpan ProgressLineInterval = TimeSpan.FromSeconds(5);

        private readonly TextWriter output;
        private readonly bool levelPrefixes;
        private readonly bool colors;
        private readonly Stopwatch clock;
        private readonly object sync = new();
        private TimeSpan nextProgressLine = ProgressLineInterval;

        private BuildLogWriter(TextWriter output, bool levelPrefixes, bool colors, Stopwatch clock)
        {
            this.output = output;
            this.levelPrefixes = levelPrefixes;
            this.colors = colors;
            this.clock = clock;
        }

        /// <summary>
        /// Creates the writer of the console: with level prefixes for the MSBuild task, else with colors in a terminal.
        /// </summary>
        public static BuildLogWriter ForConsole(bool levelPrefixes, Stopwatch clock)
            => new(Console.Out, levelPrefixes, colors: !levelPrefixes && !Console.IsOutputRedirected, clock);

        /// <summary>
        /// Creates the writer of a log file, which keeps the level of each line.
        /// </summary>
        public static BuildLogWriter ForFile(TextWriter writer, Stopwatch clock) => new(writer, levelPrefixes: true, colors: false, clock);

        // The progress for Game Studio, and the time the build checks for a progress line
        public TimeSpan ProgressInterval => TimeSpan.FromSeconds(1);

        /// <inheritdoc/>
        public void ShowPhase(AssetBuildPhase phase)
        {
            if (!levelPrefixes)
                return;
            lock (sync)
                WriteLines(LogMessageType.Debug, ["progress: " + phase.ToString().ToLowerInvariant()]);
        }

        /// <inheritdoc/>
        public void ShowProgress(AssetBuildProgress progress)
        {
            lock (sync)
            {
                if (levelPrefixes)
                    WriteLines(LogMessageType.Debug, [$"progress: assets {progress.Done} {progress.Total}{(progress.LongestRunning != null ? " " + progress.LongestRunning : null)}"]);
                if (progress.Elapsed >= nextProgressLine)
                {
                    WriteLines(LogMessageType.Info, [progress.ToString()]);
                    nextProgressLine = progress.Elapsed + ProgressLineInterval;
                }
            }
        }

        protected override void OnLog(ILogMessage logMessage)
        {
            var lines = new List<(LogMessageType Type, string Text)>();
            Format(logMessage, lines);
            lock (sync)
            {
                // The lines of a message have levels of their own: the stack trace of an error is a verbose detail
                foreach (var (type, text) in lines)
                {
                    if (type >= MinimumLevel)
                        WriteLines(type, [text]);
                }
            }
        }

        protected override void Flush() => output.Flush();

        public override void Dispose() => output.Flush();

        // Writes lines of one level, under the lock
        private void WriteLines(LogMessageType type, IEnumerable<string> lines)
        {
            var initialColor = colors ? Console.ForegroundColor : default;
            if (colors)
                Console.ForegroundColor = GetColor(type);
            try
            {
                foreach (var line in lines)
                    output.WriteLine(line);
            }
            finally
            {
                if (colors)
                    Console.ForegroundColor = initialColor;
            }
        }

        // The lines of a message, each with the level it is written at
        private void Format(ILogMessage message, List<(LogMessageType Type, string Text)> lines)
        {
            var exception = message.ExceptionInfo;
            var text = message.Text ?? string.Empty;
            var textLines = text.Split('\n');

            if (message.Type >= LogMessageType.Warning)
            {
                var builder = new StringBuilder();
                var assetLogMessage = message as AssetLogMessage;
                if (!string.IsNullOrEmpty(assetLogMessage?.File))
                {
                    builder.Append(assetLogMessage.File);
                    if (assetLogMessage.Line > 0 || assetLogMessage.Character > 0)
                        builder.Append($"({assetLogMessage.Line + 1},{assetLogMessage.Character + 1})");
                    builder.Append(": ");
                    textLines = assetLogMessage.TextWithoutLocation.Split('\n');
                }
                else if (levelPrefixes)
                {
                    // MSBuild names the task as the origin of a warning without one: name the compiler
                    builder.Append("Stride.AssetCompiler: ");
                }

                builder.Append(message.Type == LogMessageType.Warning ? "warning" : "error");
                if (assetLogMessage != null)
                    builder.Append(' ').Append(assetLogMessage.Code);
                builder.Append(": ").Append(textLines[0].TrimEnd('\r'));
                AppendExceptionSummary(builder, exception);
                lines.Add((message.Type, builder.ToString()));

                // The rest of the text at the level of the message; the reader recognizes the warning or the error from its first line
                for (var i = 1; i < textLines.Length; i++)
                    lines.Add((LogMessageType.Info, textLines[i].TrimEnd('\r')));
            }
            else
            {
                for (var i = 0; i < textLines.Length; i++)
                {
                    var line = textLines[i].TrimEnd('\r');
                    if (i == 0 && exception != null)
                    {
                        var builder = new StringBuilder(line);
                        AppendExceptionSummary(builder, exception);
                        line = builder.ToString();
                    }
                    lines.Add((message.Type, Prefix(message.Type, message.Module, line)));
                }
            }

            if (exception != null)
            {
                // The stack trace once, after the message: what a reader needs is on the line of the message
                var detailType = message.Type == LogMessageType.Debug ? LogMessageType.Debug : LogMessageType.Verbose;
                foreach (var line in exception.ToString().Split('\n'))
                    lines.Add((detailType, Prefix(detailType, message.Module, line.TrimEnd('\r'))));
            }
        }

        private string Prefix(LogMessageType type, string module, string line)
        {
            switch (type)
            {
                case LogMessageType.Verbose:
                    return levelPrefixes ? "verbose: " + line : line;
                case LogMessageType.Debug:
                    var details = string.Create(CultureInfo.InvariantCulture, $"{clock.Elapsed.TotalSeconds:0.000}s ") + (module != null ? $"[{module}] " : null);
                    return (levelPrefixes ? "debug: " : null) + details + line;
                default:
                    return line;
            }
        }

        // The exception on one line: its type and message, and those of its inner exceptions
        private static void AppendExceptionSummary(StringBuilder builder, ExceptionInfo exception)
        {
            if (exception == null)
                return;
            builder.Append(builder.Length > 0 && builder[^1] == '.' ? " Exception: " : ". Exception: ");
            for (var depth = 0; exception != null && depth < 4; depth++)
            {
                if (depth > 0)
                    builder.Append(" ---> ");
                builder.Append(exception.TypeName).Append(": ").Append(exception.Message.Replace("\r", "").Replace('\n', ' '));
                exception = exception.InnerExceptions.Length > 0 ? exception.InnerExceptions[0] : null;
            }
        }

        private static ConsoleColor GetColor(LogMessageType type) => type switch
        {
            LogMessageType.Debug => ConsoleColor.DarkGray,
            LogMessageType.Verbose => ConsoleColor.Gray,
            LogMessageType.Info => ConsoleColor.Green,
            LogMessageType.Warning => ConsoleColor.Yellow,
            _ => ConsoleColor.Red,
        };
    }
}
