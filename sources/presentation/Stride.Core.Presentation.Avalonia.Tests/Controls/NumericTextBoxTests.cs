// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Stride.Core.Presentation.Avalonia.Controls;

namespace Stride.Core.Presentation.Avalonia.Tests.Controls;

public sealed class NumericTextBoxTests
{
    private static (Window Window, NumericTextBox Box) Show(NumericTextBox box)
    {
        var window = new Window { Content = box };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, box);
    }

    [AvaloniaFact]
    public void TemplateHasTheTextBoxPart()
    {
        var (_, box) = Show(new NumericTextBox());
        var textBox = box.GetVisualDescendants().OfType<TextBox>().SingleOrDefault();
        Assert.NotNull(textBox);
        Assert.Equal("PART_TextBox", textBox.Name);
    }

    [AvaloniaFact]
    public void ValueIsShownAsText()
    {
        var (_, box) = Show(new NumericTextBox { Value = 1.5 });
        Assert.Equal("1.5", box.Text);

        box.Value = 3.25;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("3.25", box.Text);
    }

    [AvaloniaFact]
    public void DecimalPlacesRoundTheText()
    {
        var (_, box) = Show(new NumericTextBox { DecimalPlaces = 2, Value = 1.23456 });
        Assert.Equal("1.23", box.Text);
    }

    [AvaloniaTheory]
    [InlineData(16)]
    [InlineData(100)]
    [InlineData(int.MaxValue)]
    public void ExcessiveDecimalPlacesRoundToFifteenPlaces(int decimalPlaces)
    {
        const double value = 0.1234567890123456;
        var (window, box) = Show(new NumericTextBox { DecimalPlaces = decimalPlaces, Value = value });
        try
        {
            Assert.Equal("0.123456789012346", box.Text);
            Assert.Equal(value, box.Value);
            Assert.Equal(decimalPlaces, box.DecimalPlaces);

            box.Value = null;
            Assert.Equal(string.Empty, box.Text);
            box.Value = value;
            Assert.Equal("0.123456789012346", box.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData(16)]
    [InlineData(100)]
    [InlineData(int.MaxValue)]
    public void ChangingToExcessiveDecimalPlacesRoundsToFifteenPlaces(int decimalPlaces)
    {
        const double value = 0.1234567890123456;
        var (window, box) = Show(new NumericTextBox { DecimalPlaces = 2, Value = value });
        try
        {
            Assert.Equal("0.12", box.Text);
            box.DecimalPlaces = decimalPlaces;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("0.123456789012346", box.Text);
            Assert.Equal(value, box.Value);
            Assert.Equal(decimalPlaces, box.DecimalPlaces);

            box.DecimalPlaces = 2;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("0.12", box.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void SupportedDecimalPlacesKeepTheirRoundingBehavior()
    {
        const double value = 0.1234567890123456;
        foreach (var decimalPlaces in new[] { int.MinValue, -2, -1 }.Concat(Enumerable.Range(0, 16)))
        {
            var expected = (decimalPlaces < 0 ? value : Math.Round(value, decimalPlaces)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var (window, box) = Show(new NumericTextBox { DecimalPlaces = decimalPlaces, Value = value });
            try
            {
                Assert.Equal(expected, box.Text);
                Assert.Equal(value, box.Value);
                Assert.Equal(decimalPlaces, box.DecimalPlaces);

                box.DecimalPlaces = 2;
                box.DecimalPlaces = decimalPlaces;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(expected, box.Text);
                Assert.Equal(value, box.Value);
            }
            finally
            {
                window.Close();
            }
        }
    }

    [AvaloniaTheory]
    [InlineData("es-ES")]
    [InlineData("fr-FR")]
    [InlineData("en-US")]
    public void ADotAndACommaAreBothDecimalSeparators(string culture)
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(culture);
        var (window, box) = Show(new NumericTextBox { Value = 1.25 });
        try
        {
            box.Text = "1.1";
            Assert.Equal(1.1, box.Value);
            box.Text = "1,2";
            Assert.Equal(1.2, box.Value);
            box.Text = "-1.255";
            Assert.Equal(-1.255, box.Value);
        }
        finally
        {
            window.Close();
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [AvaloniaFact]
    public void TextUpdatesTheValueWithinBounds()
    {
        var (_, box) = Show(new NumericTextBox { Minimum = 0, Maximum = 10 });

        box.Text = "4";
        Assert.Equal(4.0, box.Value);

        box.Text = "42";
        Assert.Equal(10.0, box.Value);
    }

    [AvaloniaFact]
    public void InvalidTextKeepsTheValue()
    {
        var (_, box) = Show(new NumericTextBox { Value = 2 });
        box.Text = "not a number";
        Assert.Equal(2.0, box.Value);
    }

    [AvaloniaFact]
    public void BoundsCoerceTheValue()
    {
        var (_, box) = Show(new NumericTextBox { Value = 5 });

        box.Maximum = 3;
        Assert.Equal(3.0, box.Value);
        Assert.Equal("3", box.Text);

        box.Minimum = 4;
        Assert.Equal(4.0, box.Maximum);
        Assert.Equal(4.0, box.Value);
    }

    [AvaloniaFact]
    public void ValueChangedIsRaised()
    {
        var (_, box) = Show(new NumericTextBox { Value = 1 });
        NumericTextBoxValueChangedEventArgs? args = null;
        box.ValueChanged += (_, e) => args = e;

        box.Value = 2;

        Assert.NotNull(args);
        Assert.Equal(1.0, args.OldValue);
        Assert.Equal(2.0, args.NewValue);
    }

    [AvaloniaFact]
    public void TypingInTheTextBoxCommitsOnEnter()
    {
        var (window, box) = Show(new NumericTextBox { Value = 1 });
        var textBox = box.GetVisualDescendants().OfType<TextBox>().Single();

        textBox.Focus();
        textBox.SelectAll();
        window.KeyTextInput("7");
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(7.0, box.Value);
    }

    [AvaloniaFact]
    public void ClearingTheTextWithAllowNullCommitsANullValue()
    {
        var (window, box) = Show(new NumericTextBox { Value = 1.5, AllowNull = true });
        var textBox = box.GetVisualDescendants().OfType<TextBox>().Single();

        textBox.Focus();
        textBox.SelectAll();
        // The user deletes the selected text
        window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Null(box.Value);

        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Null(box.Value);
        Assert.Equal(string.Empty, box.Text);
        Assert.Equal(string.Empty, textBox.Text);
    }

    [AvaloniaFact]
    public void ClearingTheTextWithoutAllowNullKeepsTheValue()
    {
        var (window, box) = Show(new NumericTextBox { Value = 1.5 });
        var textBox = box.GetVisualDescendants().OfType<TextBox>().Single();

        textBox.Focus();
        textBox.SelectAll();
        // The user deletes the selected text
        window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1.5, box.Value);

        // On commit, the text reverts to the value
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1.5, box.Value);
        Assert.Equal("1.5", box.Text);
        Assert.Equal("1.5", textBox.Text);
    }

    [AvaloniaFact]
    public void ChangingTheDecimalPlacesRoundsTheShownValue()
    {
        // A float shown as a double: what the property grid gets for 0.65f
        var (_, box) = Show(new NumericTextBox { Value = (double)0.65f });
        Assert.Equal("0.6499999761581421", box.Text);

        box.DecimalPlaces = 6;
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("0.65", box.Text);
        // Only the text is rounded
        Assert.Equal((double)0.65f, box.Value);
    }

    [AvaloniaTheory]
    [InlineData(PhysicalKey.ArrowUp, RawInputModifiers.None, 1.5)]
    [InlineData(PhysicalKey.ArrowDown, RawInputModifiers.None, 0.5)]
    [InlineData(PhysicalKey.ArrowUp, RawInputModifiers.Shift, 11)]
    [InlineData(PhysicalKey.ArrowDown, RawInputModifiers.Shift, -9)]
    [InlineData(PhysicalKey.PageUp, RawInputModifiers.None, 11)]
    [InlineData(PhysicalKey.PageDown, RawInputModifiers.None, -9)]
    public void TheArrowsAndPagesChangeTheValueByASmallOrLargeStep(PhysicalKey key, RawInputModifiers modifiers, double expected)
    {
        var (window, box) = Show(new NumericTextBox { Value = 1, SmallChange = 0.5, LargeChange = 10 });
        box.GetVisualDescendants().OfType<TextBox>().Single().Focus();

        window.KeyPressQwerty(key, modifiers);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(expected, box.Value);
        Assert.Equal(expected.ToString(System.Globalization.CultureInfo.InvariantCulture), box.Text);
    }

    [AvaloniaFact]
    public void TheStepsStayWithinTheBounds()
    {
        var (window, box) = Show(new NumericTextBox { Minimum = 0, Maximum = 2, Value = 1.5, SmallChange = 1 });
        box.GetVisualDescendants().OfType<TextBox>().Single().Focus();

        window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.None);
        Assert.Equal(2.0, box.Value);

        window.KeyPressQwerty(PhysicalKey.PageDown, RawInputModifiers.None);
        Assert.Equal(0.0, box.Value);
    }

    [AvaloniaFact]
    public void LeavingTheBoxWithoutTypingWritesNothing()
    {
        var (window, box, source) = ShowBound(0.123456);
        var textBox = box.GetVisualDescendants().OfType<TextBox>().Single();

        textBox.Focus();
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        ((StackPanel)window.Content!).Children.OfType<TextBox>().Single().Focus();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(0, source.Writes);
        window.Close();
    }

    [AvaloniaFact]
    public void TypingThenLeavingTheBoxWritesOnce()
    {
        var (window, box, source) = ShowBound(0.123456);
        var textBox = box.GetVisualDescendants().OfType<TextBox>().Single();

        textBox.Focus();
        textBox.SelectAll();
        window.KeyTextInput("2.5");
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        ((StackPanel)window.Content!).Children.OfType<TextBox>().Single().Focus();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(2.5, source.Value);
        Assert.Equal(1, source.Writes);
        window.Close();
    }

    [AvaloniaFact]
    public void AValueFromTheSourceIsNotAnEdit()
    {
        var (window, box, source) = ShowBound(1);
        var textBox = box.GetVisualDescendants().OfType<TextBox>().Single();

        textBox.Focus();
        textBox.SelectAll();
        window.KeyTextInput("2.5");
        // An undo while the box has the focus: the source gets an older value, which replaces what was typed
        source.SetFromCode(3);
        Dispatcher.UIThread.RunJobs();
        ((StackPanel)window.Content!).Children.OfType<TextBox>().Single().Focus();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(3.0, source.Value);
        Assert.Equal("3", box.Text);
        Assert.Equal(0, source.Writes);
        window.Close();
    }

    [AvaloniaFact]
    public void AClosedBoxCanBeCollected()
    {
        var box = ShowAndClose();
        // Other text boxes keep changing: the closed box must not be kept alive to hear about them
        var (window, other) = ShowTextBox();
        other.Text = "changed";
        window.Close();
        Dispatcher.UIThread.RunJobs();

        for (var i = 0; i < 3 && box.IsAlive; ++i)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.False(box.IsAlive);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference ShowAndClose()
    {
        var (window, box) = Show(new NumericTextBox { Value = 1 });
        window.Content = null;
        window.Close();
        Dispatcher.UIThread.RunJobs();
        return new WeakReference(box);
    }

    private static (Window Window, TextBox TextBox) ShowTextBox()
    {
        var textBox = new TextBox();
        var window = new Window { Content = textBox };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, textBox);
    }

    private static (Window Window, NumericTextBox Box, Source Source) ShowBound(double value)
    {
        var source = new Source(value);
        var box = new NumericTextBox { DecimalPlaces = 3 };
        // The binding of the property grid: written only when the box commits
        box.Bind(NumericTextBox.ValueProperty, new Binding(nameof(Source.Value)) { Source = source, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.Explicit });
        var window = new Window { Content = new StackPanel { Children = { box, new TextBox() } } };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, box, source);
    }

    private sealed class Source(double value) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>
        /// The number of times the binding wrote the value back, with a different value or not.
        /// </summary>
        public int Writes { get; private set; }

        public double? Value
        {
            get;
            set
            {
                Writes++;
                field = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
            }
        } = value;

        /// <summary>
        /// Changes the value the way a view model does, which the binding then displays.
        /// </summary>
        public void SetFromCode(double value)
        {
            Value = value;
            Writes--;
        }
    }
}
