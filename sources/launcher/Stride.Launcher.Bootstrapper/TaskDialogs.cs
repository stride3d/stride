// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Stride.Launcher.Bootstrapper;

/// <summary>What the work behind a progress dialog is doing: it sets the text, the dialog shows it.</summary>
internal sealed class ProgressText(string initial)
{
    volatile string text = initial;
    int step;

    public string Text { get => text; set => text = value; }

    /// <summary>The number of steps of the work, as far as it is known.</summary>
    public int Total { get; set; } = 1;

    /// <summary>Shows the next step, with its number when there are more than one.</summary>
    public void Next(string description) => Text = StartRules.StepText(++step, Total, description);

    /// <summary>Shows a new description of the current step.</summary>
    public void Change(string description) => Text = StartRules.StepText(step, Total, description);
}

/// <summary>A failure to show: what failed, what to do, and the details that "Copy details" copies.</summary>
/// <param name="OfferRepair">Whether reinstalling the tool may help.</param>
internal sealed record Failure(string Instruction, string Content, string? Details = null, bool OfferRepair = true);

internal enum FailureChoice { Close, Repair }

/// <summary>The bootstrapper's windows, task dialogs of the common controls: no UI framework.</summary>
internal static unsafe partial class TaskDialogs
{
    public const string Title = "Stride Launcher";

    /// <summary>A progress dialog appears only for work that takes longer: a start is usually over before.</summary>
    static readonly TimeSpan ShowDelay = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Runs <paramref name="work"/> on the thread pool and shows its progress once it takes more than <see cref="ShowDelay"/>.
    /// Cancel cancels the token, and the dialog stays until the work has ended.
    /// </summary>
    public static T RunWithProgress<T>(Func<ProgressText, CancellationToken, Task<T>> work, string initialText)
    {
        var progress = new ProgressText(initialText);
        using var cancellation = new CancellationTokenSource();
        var task = Task.Run(() => work(progress, cancellation.Token));
        if (!((IAsyncResult)task).AsyncWaitHandle.WaitOne(ShowDelay))
        {
            var state = new ProgressState(progress, task, cancellation);
            var handle = GCHandle.Alloc(state);
            try
            {
                using var strings = new NativeStrings();
                var config = new TASKDIALOGCONFIG
                {
                    cbSize = (uint)sizeof(TASKDIALOGCONFIG),
                    dwFlags = TDF_SHOW_MARQUEE_PROGRESS_BAR | TDF_CALLBACK_TIMER | TDF_SIZE_TO_CONTENT,
                    dwCommonButtons = TDCBF_CANCEL_BUTTON,
                    pszWindowTitle = strings.Add(Title),
                    pszMainInstruction = strings.Add(progress.Text),
                    pfCallback = &ProgressCallback,
                    lpCallbackData = GCHandle.ToIntPtr(handle),
                    cxWidth = 260,
                };
                state.Shown = progress.Text;
                Show(&config);
            }
            finally
            {
                handle.Free();
            }
        }
        return task.GetAwaiter().GetResult();
    }

    sealed class ProgressState(ProgressText progress, Task task, CancellationTokenSource cancellation)
    {
        public ProgressText Progress { get; } = progress;
        public Task Task { get; } = task;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public string? Shown { get; set; }
        public bool Closing { get; set; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int ProgressCallback(nint window, uint notification, nint wParam, nint lParam, nint data)
    {
        try
        {
            var state = (ProgressState)GCHandle.FromIntPtr(data).Target!;
            switch (notification)
            {
                case TDN_CREATED:
                    SendMessage(window, TDM_SET_PROGRESS_BAR_MARQUEE, 1, 30);
                    break;
                case TDN_TIMER:
                    if (state.Task.IsCompleted)
                    {
                        state.Closing = true;
                        SendMessage(window, TDM_CLICK_BUTTON, IDCANCEL, 0);
                        break;
                    }
                    var text = state.Progress.Text;
                    if (text != state.Shown)
                    {
                        state.Shown = text;
                        fixed (char* pointer = text)
                            SendMessage(window, TDM_SET_ELEMENT_TEXT, TDE_MAIN_INSTRUCTION, (nint)pointer);
                    }
                    break;
                case TDN_BUTTON_CLICKED:
                    if (state.Closing)
                        return S_OK;
                    // The work stops at its next step; the dialog closes when it has.
                    state.Cancellation.Cancel();
                    state.Progress.Text = "Cancelling…";
                    SendMessage(window, TDM_ENABLE_BUTTON, IDCANCEL, 0);
                    return S_FALSE;
            }
        }
        catch (Exception e)
        {
            // An exception must not cross into native code.
            Debug.WriteLine(e);
        }
        return S_OK;
    }

    /// <summary>
    /// Shows <paramref name="failure"/> with a link to <paramref name="logPath"/>, <b>Copy details</b>, <b>Close</b>, and
    /// <b>Repair</b> when it is offered (the default button when <paramref name="repairFirst"/>).
    /// </summary>
    public static FailureChoice ShowFailure(Failure failure, string logPath, bool repairFirst)
    {
        var state = new FailureState(Describe(failure, logPath), logPath);
        var handle = GCHandle.Alloc(state);
        try
        {
            using var strings = new NativeStrings();
            var buttons = new List<TASKDIALOG_BUTTON>();
            if (failure.OfferRepair)
                buttons.Add(new TASKDIALOG_BUTTON { nButtonID = RepairButton, pszButtonText = strings.Add("&Repair") });
            buttons.Add(new TASKDIALOG_BUTTON { nButtonID = CopyButton, pszButtonText = strings.Add("&Copy details") });
            var buttonArray = buttons.ToArray();
            fixed (TASKDIALOG_BUTTON* buttonPointer = buttonArray)
            {
                var config = new TASKDIALOGCONFIG
                {
                    cbSize = (uint)sizeof(TASKDIALOGCONFIG),
                    dwFlags = TDF_ENABLE_HYPERLINKS | TDF_ALLOW_DIALOG_CANCELLATION | TDF_SIZE_TO_CONTENT,
                    dwCommonButtons = TDCBF_CLOSE_BUTTON,
                    pszWindowTitle = strings.Add(Title),
                    pszMainIcon = TD_ERROR_ICON,
                    pszMainInstruction = strings.Add(failure.Instruction),
                    pszContent = strings.Add($"{failure.Content}\n\nThe log is <a href=\"log\">{logPath}</a>."),
                    pszExpandedInformation = failure.Details != null ? strings.Add(failure.Details) : null,
                    cButtons = (uint)buttonArray.Length,
                    pButtons = buttonPointer,
                    nDefaultButton = failure.OfferRepair && repairFirst ? RepairButton : IDCLOSE,
                    pfCallback = &FailureCallback,
                    lpCallbackData = GCHandle.ToIntPtr(handle),
                };
                return Show(&config) == RepairButton ? FailureChoice.Repair : FailureChoice.Close;
            }
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>Shows <paramref name="instruction"/> with an information icon and <b>Close</b>.</summary>
    public static void ShowInformation(string instruction)
    {
        using var strings = new NativeStrings();
        var config = new TASKDIALOGCONFIG
        {
            cbSize = (uint)sizeof(TASKDIALOGCONFIG),
            dwFlags = TDF_ALLOW_DIALOG_CANCELLATION | TDF_SIZE_TO_CONTENT,
            dwCommonButtons = TDCBF_CLOSE_BUTTON,
            pszWindowTitle = strings.Add(Title),
            pszMainIcon = TD_INFORMATION_ICON,
            pszMainInstruction = strings.Add(instruction),
        };
        Show(&config);
    }

    /// <summary>The text that <b>Copy details</b> copies: everything the dialog shows, without its link markup.</summary>
    internal static string Describe(Failure failure, string logPath)
        => $"{failure.Instruction}\r\n\r\n{failure.Content}\r\n\r\nLog: {logPath}" + (failure.Details != null ? $"\r\n\r\n{failure.Details}" : "");

    const int RepairButton = 100;
    const int CopyButton = 101;

    sealed record FailureState(string Details, string LogPath);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int FailureCallback(nint window, uint notification, nint wParam, nint lParam, nint data)
    {
        try
        {
            var state = (FailureState)GCHandle.FromIntPtr(data).Target!;
            switch (notification)
            {
                case TDN_HYPERLINK_CLICKED:
                    Process.Start(new ProcessStartInfo(state.LogPath) { UseShellExecute = true })?.Dispose();
                    break;
                case TDN_BUTTON_CLICKED when wParam == CopyButton:
                    CopyToClipboard(window, state.Details);
                    // Stays open.
                    return S_FALSE;
            }
        }
        catch (Exception e)
        {
            // No program opens .log files, or the clipboard is busy: nothing more to do. An exception must not cross into native code.
            Debug.WriteLine(e);
        }
        return S_OK;
    }

    static int Show(TASKDIALOGCONFIG* config)
    {
        int button;
        var result = TaskDialogIndirect(config, &button, null, null);
        if (result < 0)
            throw new Win32Exception(result, $"TaskDialogIndirect failed with 0x{result:X8}.");
        return button;
    }

    static void CopyToClipboard(nint window, string text)
    {
        if (!OpenClipboard(window))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            EmptyClipboard();
            var size = (nuint)((text.Length + 1) * sizeof(char));
            var memory = GlobalAlloc(GMEM_MOVEABLE, size);
            if (memory == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            var target = (char*)GlobalLock(memory);
            text.AsSpan().CopyTo(new Span<char>(target, text.Length));
            target[text.Length] = '\0';
            GlobalUnlock(memory);
            // The clipboard owns the memory once this succeeds.
            if (SetClipboardData(CF_UNICODETEXT, memory) == 0)
            {
                GlobalFree(memory);
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>Strings for a dialog's configuration, freed with it.</summary>
    sealed class NativeStrings : IDisposable
    {
        readonly List<nint> allocated = [];

        public char* Add(string text)
        {
            var pointer = Marshal.StringToHGlobalUni(text);
            allocated.Add(pointer);
            return (char*)pointer;
        }

        public void Dispose()
        {
            foreach (var pointer in allocated)
                Marshal.FreeHGlobal(pointer);
        }
    }

    const int S_OK = 0;
    const int S_FALSE = 1;
    const int IDCANCEL = 2;
    const int IDCLOSE = 8;

    const int TDF_ENABLE_HYPERLINKS = 0x0001;
    const int TDF_ALLOW_DIALOG_CANCELLATION = 0x0008;
    const int TDF_SHOW_MARQUEE_PROGRESS_BAR = 0x0400;
    const int TDF_CALLBACK_TIMER = 0x0800;
    const int TDF_SIZE_TO_CONTENT = 0x01000000;

    const int TDCBF_CANCEL_BUTTON = 0x0008;
    const int TDCBF_CLOSE_BUTTON = 0x0020;

    // MAKEINTRESOURCE(-2)
    static char* TD_ERROR_ICON => (char*)0xFFFE;
    static char* TD_INFORMATION_ICON => (char*)0xFFFD;

    const uint TDN_CREATED = 0;
    const uint TDN_BUTTON_CLICKED = 2;
    const uint TDN_HYPERLINK_CLICKED = 3;
    const uint TDN_TIMER = 4;

    const uint WM_USER = 0x0400;
    const uint TDM_CLICK_BUTTON = WM_USER + 102;
    const uint TDM_SET_PROGRESS_BAR_MARQUEE = WM_USER + 107;
    const uint TDM_SET_ELEMENT_TEXT = WM_USER + 108;
    const uint TDM_ENABLE_BUTTON = WM_USER + 111;
    const nint TDE_MAIN_INSTRUCTION = 3;

    const uint GMEM_MOVEABLE = 0x0002;
    const uint CF_UNICODETEXT = 13;

    // commctrl.h declares the task dialog structures with 1-byte packing.
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct TASKDIALOG_BUTTON
    {
        public int nButtonID;
        public char* pszButtonText;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    struct TASKDIALOGCONFIG
    {
        public uint cbSize;
        public nint hwndParent;
        public nint hInstance;
        public int dwFlags;
        public int dwCommonButtons;
        public char* pszWindowTitle;
        public char* pszMainIcon;
        public char* pszMainInstruction;
        public char* pszContent;
        public uint cButtons;
        public TASKDIALOG_BUTTON* pButtons;
        public int nDefaultButton;
        public uint cRadioButtons;
        public TASKDIALOG_BUTTON* pRadioButtons;
        public int nDefaultRadioButton;
        public char* pszVerificationText;
        public char* pszExpandedInformation;
        public char* pszExpandedControlText;
        public char* pszCollapsedControlText;
        public char* pszFooterIcon;
        public char* pszFooter;
        public delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint, int> pfCallback;
        public nint lpCallbackData;
        public uint cxWidth;
    }

    [LibraryImport("comctl32.dll")]
    private static partial int TaskDialogIndirect(TASKDIALOGCONFIG* config, int* button, int* radioButton, int* verificationChecked);

    [LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
    private static partial nint SendMessage(nint window, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(nint owner);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyClipboard();

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint SetClipboardData(uint format, nint memory);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GlobalAlloc(uint flags, nuint bytes);

    [LibraryImport("kernel32.dll")]
    private static partial void* GlobalLock(nint memory);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(nint memory);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalFree(nint memory);
}
