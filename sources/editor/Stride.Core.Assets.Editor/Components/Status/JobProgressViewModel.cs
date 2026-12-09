// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable disable

using Stride.Core.Presentation.ViewModels;

namespace Stride.Core.Assets.Editor.Components.Status;

public class JobProgressViewModel : DispatcherViewModel
{
    private string unformattedMessage;
    private int current;
    private int total;
    private bool isIndeterminate;
    private string? message;

    public JobProgressViewModel(IViewModelServiceProvider serviceProvider, string message, JobPriority priority, int total)
        : base(serviceProvider)
    {
        unformattedMessage = message;
        Current = 0;
        Message = string.Format(unformattedMessage, 0);
        Priority = priority;
        Total = total;
    }

    public string? Message
    {
        get => message;
        private set => SetValue(ref message, value);
    }

    public JobPriority Priority
    {
        get;
        private set;
    }

    public int Current
    {
        get => current;
        set => SetValue(ref current, value, () => Message = string.Format(unformattedMessage, value));
    }

    public int Total
    {
        get => total;
        set => SetValue(ref total, value, () => IsIndeterminate = value < 0);
    }

    public bool IsIndeterminate
    {
        get => isIndeterminate;
        private set => SetValue(ref isIndeterminate, value);
    }

    /// <summary>
    /// Shows another message, as it is, and another progress: a negative <paramref name="total"/> is indeterminate.
    /// </summary>
    public void Update(string newMessage, int newCurrent, int newTotal)
    {
        unformattedMessage = newMessage.Replace("{", "{{").Replace("}", "}}");
        Total = newTotal;
        Current = newCurrent;
        Message = newMessage;
    }
}
