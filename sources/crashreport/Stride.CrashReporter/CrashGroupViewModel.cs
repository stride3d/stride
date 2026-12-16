// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.CrashReport;

namespace Stride.CrashReporter;

/// <summary>One deduped crash in the run: what it was, how often it happened, and the two choices the user
/// makes about it (send it, and whether to be asked again).</summary>
internal sealed class CrashGroupViewModel : ObservableObject
{
    private bool send = true;
    private bool dontShowAgain;
    private bool includeDump = true;
    private bool includeAssetDefinition; // default off: the definition is the user's project content
    private bool isSent;

    /// <param name="sendable">False when the build has no crash report destination: no send options, only local files.</param>
    public CrashGroupViewModel(StoredCrash crash, string? dumpPath, long dumpSize, bool sendable)
    {
        Crash = crash;
        Sendable = sendable;
        Title = crash.Title();
        Detail = ComputeDetail(crash);
        HasDump = dumpSize > 0;
        // A full-memory dump is large and unscrubbed: never offered for sending — shown as a local-only note.
        // Any other dump (scrubbed) gets the opt-in send checkbox: a triage one (stacks + modules) or the compiler's
        // createdump one, which also carries the managed memory needed to walk the stacks.
        IsFullMemoryDump = crash.DumpIsFullMemory;
        includeDump = !crash.DumpIsFullMemory;
        HasSendableDump = sendable && HasDump && !IsFullMemoryDump;
        DumpLabel = HasSendableDump ? $"Include crash dump — call stacks and loaded modules, with only the memory needed to read them ({FormatSize(dumpSize)})" : null;
        FullDumpNote = HasDump && IsFullMemoryDump ? $"Full memory dump kept locally, not sent ({FormatSize(dumpSize)})"
            : HasDump && !sendable ? $"Crash dump kept locally ({FormatSize(dumpSize)})"
            : null;

        var definition = crash.AssetDefinitionPath;
        if (sendable && !string.IsNullOrEmpty(definition) && File.Exists(definition)
            && new FileInfo(definition).Length is var size && size <= CrashSession.MaxAssetAttachmentBytes)
        {
            HasAssetDefinition = true;
            AssetDefinitionLabel = $"Attach the asset definition — {Path.GetFileName(definition)} ({FormatSize(size)})";
        }

        // What "View Report" shows must be everything that leaves: the report, the stacks, and the files and
        // feedback this window can add, each worded by the checkbox that governs it.
        var alsoSent = new List<string>();
        if (HasSendableDump)
            alsoSent.Add($"AttachedFile: {dumpPath} (minidump: call stacks and loaded modules, with only the memory needed to read them; user name and home-folder path stripped; sent if left checked)");
        if (HasAssetDefinition)
            alsoSent.Add($"AttachedFile: {definition} (asset definition, scrubbed; sent if checked)");
        alsoSent.Add("Feedback: your name, email and note, only if you type them");
        ReportText = CrashReportText.Format(crash, alsoSent);
    }

    public StoredCrash Crash { get; }

    /// <summary>Whether this crash can be sent at all; false when the build has no crash report destination.</summary>
    public bool Sendable { get; }

    /// <summary>The exception's first line, else the signature.</summary>
    public string Title { get; }

    /// <summary>Occurrence count and affected assets, e.g. "3 times · Hero (Model), Tree (Model)".</summary>
    public string Detail { get; }

    /// <summary>The full reviewable text of what would be sent, shown when the user expands the report.</summary>
    public string ReportText { get; }

    /// <summary>Send this group. Defaults on; unchecking dismisses it instead.</summary>
    public bool Send
    {
        get => send;
        set => SetProperty(ref send, value);
    }

    /// <summary>Persistently silence this signature (until the next version), across sessions and separate runs,
    /// whether or not it is sent. Sending alone only quietens it for the current GameStudio session.</summary>
    public bool DontShowAgain
    {
        get => dontShowAgain;
        set => SetProperty(ref dontShowAgain, value);
    }

    /// <summary>Whether this crash has a memory dump on disk (native crashes do; managed ones don't).</summary>
    public bool HasDump { get; }

    /// <summary>True when the dump is a full-memory one (unscrubbed, local-only): never sent, so no send checkbox.</summary>
    public bool IsFullMemoryDump { get; }

    /// <summary>Whether there is a dump that may be sent (a triage dump); false for a full-memory dump. Gates the checkbox.</summary>
    public bool HasSendableDump { get; }

    /// <summary>Checkbox label describing the sendable (triage) dump and its size; null when there is none.</summary>
    public string? DumpLabel { get; }

    /// <summary>Note shown for a dump that is not offered for sending ("kept locally"); null otherwise.</summary>
    public string? FullDumpNote { get; }

    /// <summary>Attach the dump when sending. Default on: a dump is only present for a native crash, where it is
    /// the main diagnostic.</summary>
    public bool IncludeDump
    {
        get => includeDump;
        set => SetProperty(ref includeDump, value);
    }

    /// <summary>Whether the failing asset's definition file exists and is small enough to attach.</summary>
    public bool HasAssetDefinition { get; }

    /// <summary>Checkbox label naming the definition file and its size; null when there is none.</summary>
    public string? AssetDefinitionLabel { get; }

    /// <summary>Attach the asset definition when sending. Default off: it is the user's project content.</summary>
    public bool IncludeAssetDefinition
    {
        get => includeAssetDefinition;
        set => SetProperty(ref includeAssetDefinition, value);
    }

    /// <summary>Set once sent: the files are gone, so the send options lock (only "Don't show again" stays live).</summary>
    public bool IsSent
    {
        get => isSent;
        set => SetProperty(ref isSent, value);
    }

    private static string ComputeDetail(StoredCrash crash)
    {
        var count = crash.Count == 1 ? "1 time" : $"{crash.Count} times";
        return crash.AffectedAssets.Count > 0
            ? $"{count} · {string.Join(", ", crash.AffectedAssets)}"
            : count;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1024 * 1024)
            return $"{bytes / (1024.0 * 1024.0):0.#} MB";
        if (bytes >= 1024)
            return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes} B";
    }
}
