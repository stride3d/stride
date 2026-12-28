// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Rendering;
using AvaloniaEdit.TextMate;
using Stride.Core.Presentation.Avalonia.Commands;
using TextMateSharp.Grammars;
using TextMateSharp.Model;

namespace Stride.Core.Presentation.Avalonia.Controls;

/// <summary>
/// A code editor: AvaloniaEdit's <see cref="TextEditor"/> with line numbers and the C# highlighting of the TextMate grammars,
/// in the colors of the theme variant of the application (Dark+ or Light+).
/// </summary>
/// <remarks>
/// The application includes AvaloniaEdit's theme (<c>avares://AvaloniaEdit/Themes/Fluent/AvaloniaEdit.xaml</c>), which
/// this control shares.
/// </remarks>
public sealed class CodeTextEditor : TextEditor, IEditCommandHandler
{
    // The code fonts of Windows, macOS and the Linux distributions. By name: in a list, Avalonia skips the generic "monospace".
    private static readonly FontFamily CodeFont = new("Consolas, Menlo, DejaVu Sans Mono, Liberation Mono, Noto Sans Mono, Courier New");

    private readonly RegistryOptions registryOptions;
    private readonly TextMate.Installation textMate;
    private bool isLoadingText;

    public CodeTextEditor()
    {
        FontFamily = CodeFont;
        ShowLineNumbers = true;
        WordWrap = false;
        registryOptions = new RegistryOptions(HighlightingTheme);
        // InstallTextMate uses the transformer that is already there
        TextArea.TextView.LineTransformers.Add(new ColoringTransformer(TextArea.TextView));
        textMate = this.InstallTextMate(registryOptions);
        textMate.SetGrammar(registryOptions.GetScopeByLanguageId(registryOptions.GetLanguageByExtension(".cs").Id));
        TextChanged += OnTextChanged;
    }

    /// <summary>
    /// Occurs when the user edits the text, with the new text; <see cref="LoadText"/> does not raise it.
    /// </summary>
    public event EventHandler<string>? TextEdited;

    /// <summary>
    /// Gets the colors of the highlighting, which follow the theme variant of the control.
    /// </summary>
    public ThemeName HighlightingTheme { get; private set; } = ThemeName.DarkPlus;

    /// <inheritdoc />
    protected override Type StyleKeyOverride => typeof(TextEditor);

    /// <summary>
    /// The editor keeps the Edit commands that act on its text: the Edit menu undoes, cuts, copies, pastes and deletes in the
    /// editor while it has the focus, as the shortcuts of the editor do.
    /// </summary>
    bool IEditCommandHandler.Handles(EditCommandKind kind) => kind != EditCommandKind.Rename;

    /// <inheritdoc />
    bool IEditCommandHandler.CanExecute(EditCommandKind kind)
    {
        return kind switch
        {
            EditCommandKind.Undo => CanUndo,
            EditCommandKind.Redo => CanRedo,
            EditCommandKind.Cut => !IsReadOnly && SelectionLength > 0,
            EditCommandKind.Copy => SelectionLength > 0,
            EditCommandKind.Paste => !IsReadOnly,
            EditCommandKind.Delete => !IsReadOnly && SelectionLength > 0,
            _ => false,
        };
    }

    /// <inheritdoc />
    void IEditCommandHandler.Execute(EditCommandKind kind)
    {
        switch (kind)
        {
            case EditCommandKind.Undo:
                Undo();
                break;
            case EditCommandKind.Redo:
                Redo();
                break;
            case EditCommandKind.Cut:
                Cut();
                break;
            case EditCommandKind.Copy:
                Copy();
                break;
            case EditCommandKind.Paste:
                Paste();
                break;
            case EditCommandKind.Delete:
                Delete();
                break;
        }
    }

    /// <summary>
    /// Shows a text, such as the content of a file: it raises no <see cref="TextEdited"/> and cannot be undone.
    /// </summary>
    /// <param name="text">The text to show; <c>null</c> empties the editor.</param>
    public void LoadText(string? text)
    {
        isLoadingText = true;
        try
        {
            Document.Text = text ?? string.Empty;
            Document.UndoStack.ClearAll();
        }
        finally
        {
            isLoadingText = false;
        }
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // The variant inherited from the tree raises no change when it is the default one
        ApplyThemeVariant(ActualThemeVariant);
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ThemeVariantScope.ActualThemeVariantProperty)
            ApplyThemeVariant(ActualThemeVariant);
    }

    private void ApplyThemeVariant(ThemeVariant variant)
    {
        var theme = variant == ThemeVariant.Dark ? ThemeName.DarkPlus : ThemeName.LightPlus;
        if (theme == HighlightingTheme)
            return;

        HighlightingTheme = theme;
        textMate.SetTheme(registryOptions.LoadTheme(theme));
    }

    private void OnTextChanged(object? sender, EventArgs e)
    {
        if (!isLoadingText)
            TextEdited?.Invoke(this, Text);
    }

    /// <summary>
    /// Redraws each line whose colors changed. The highlighting runs on its own thread, and AvaloniaEdit only redraws the lines
    /// that were visible after the last layout: a line of a new text could stay without colors.
    /// </summary>
    /// <remarks>
    /// Can go once AvaloniaEdit chooses the lines to redraw on the UI thread, as here.
    /// </remarks>
    private sealed class ColoringTransformer(TextView textView) : TextMateColoringTransformer(textView, null), IModelTokensChangedListener
    {
        void IModelTokensChangedListener.ModelTokensChanged(ModelTokensChangedEvent e)
        {
            if (e.Ranges is not { Count: > 0 } ranges)
                return;

            var firstLine = ranges.Min(x => x.FromLineNumber);
            var lastLine = ranges.Max(x => x.ToLineNumber);
            Dispatcher.UIThread.Post(() =>
            {
                // The text may have become shorter since
                if (textView.Document is not { } document || firstLine > document.LineCount)
                    return;

                var start = document.GetLineByNumber(Math.Max(firstLine, 1)).Offset;
                var end = document.GetLineByNumber(Math.Clamp(lastLine, 1, document.LineCount)).EndOffset;
                textView.Redraw(start, end - start);
            });
        }
    }
}
