// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Xaml.Interactivity;
using Stride.Core.Extensions;

namespace Stride.Core.Assets.Editor.Avalonia.Behaviors;

/// <summary>
/// Keeps the selection of a list of individual flags and a flags enum value in sync.
/// </summary>
public sealed class FlagEnumSelectionBehavior : Behavior<ListBox>
{
    private bool updatingSelection;

    static FlagEnumSelectionBehavior()
    {
        ValueProperty.Changed.AddClassHandler<FlagEnumSelectionBehavior>((sender, _) => sender.UpdateSelection());
    }

    public static readonly StyledProperty<object?> ValueProperty =
        AvaloniaProperty.Register<FlagEnumSelectionBehavior, object?>(nameof(Value), defaultBindingMode: BindingMode.TwoWay);

    /// <summary>
    /// The value whose flags are selected; <see langword="null"/> when there is no single value.
    /// </summary>
    public object? Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    /// <inheritdoc/>
    protected override void OnAttachedToVisualTree()
    {
        base.OnAttachedToVisualTree();
        if (AssociatedObject is { } listBox)
        {
            // Another member may have changed the value without a notification (a member computed from the same data)
            BindingOperations.GetBindingExpressionBase(this, ValueProperty)?.UpdateTarget();
            UpdateSelection();
            listBox.SelectionChanged += OnSelectionChanged;
        }
    }

    /// <inheritdoc/>
    protected override void OnDetachedFromVisualTree()
    {
        if (AssociatedObject is { } listBox)
        {
            listBox.SelectionChanged -= OnSelectionChanged;
        }
        base.OnDetachedFromVisualTree();
    }

    private void UpdateSelection()
    {
        if (AssociatedObject is not { } listBox || updatingSelection)
            return;

        updatingSelection = true;
        try
        {
            var flags = (Value as Enum)?.GetIndividualFlags().ToHashSet() ?? [];
            for (var i = 0; i < listBox.ItemCount; i++)
            {
                if (listBox.Items[i] is Enum flag && flags.Contains(flag))
                    listBox.Selection.Select(i);
                else
                    listBox.Selection.Deselect(i);
            }
        }
        finally
        {
            updatingSelection = false;
        }
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (updatingSelection || !ReferenceEquals(e.Source, AssociatedObject))
            return;

        var added = e.AddedItems.OfType<Enum>().ToList();
        var removed = e.RemovedItems.OfType<Enum>().ToList();
        if (added.Concat(removed).FirstOrDefault()?.GetType() is not { } enumType)
            return;

        // From the current value, so that bits without a flag of their own in the list are kept
        var bits = ToBits(EnumExtensions.GetEnum(enumType, Value is Enum value ? [value, .. added] : added));
        bits &= ~ToBits(EnumExtensions.GetEnum(enumType, removed));
        SetCurrentValue(ValueProperty, Enum.ToObject(enumType, bits));
    }

    private static ulong ToBits(Enum value)
        => Enum.GetUnderlyingType(value.GetType()) == typeof(ulong) ? Convert.ToUInt64(value) : unchecked((ulong)Convert.ToInt64(value));
}
