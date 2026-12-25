// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable enable

using System.Collections.Generic;
using System.Globalization;
using Stride.Assets.Editor.Preview;
using Stride.Core.Presentation.Commands;
using Stride.Editor.Annotations;
using Stride.Core.Assets.Presentation.ViewModels;

namespace Stride.Assets.Editor.ViewModels.Preview;

[AssetPreviewViewModel<ModelPreview>]
public sealed class ModelPreviewViewModel : AssetPreviewViewModel<ModelPreview>
{
    private ModelPreview? modelPreview;
    private IReadOnlyList<string> levelOptions = ["Auto"];
    private int selectedLevelOption;
    private bool hasLod;
    private bool hasLevelChoice;
    private string? screenSizeText;
    private string? drawnLevelText;
    private string? hint;
    private volatile bool updatingFromGame;

    public ModelPreviewViewModel(ISessionViewModel session)
        : base(session)
    {
        ResetModelCommand = new AnonymousCommand(ServiceProvider, ResetModel);
    }

    public ICommandBase ResetModelCommand { get; }

    /// <summary>
    /// "Auto", then one entry per LOD level of the model.
    /// </summary>
    public IReadOnlyList<string> LevelOptions { get { return levelOptions; } private set { SetValue(ref levelOptions, value); } }

    /// <summary>
    /// The index in <see cref="LevelOptions"/> of the level which the preview draws; 0 picks by Screen size.
    /// </summary>
    public int SelectedLevelOption
    {
        get { return selectedLevelOption; }
        set
        {
            // A list control reports -1 while its items are replaced
            if (value >= 0)
                SetValue(ref selectedLevelOption, value, () => modelPreview?.SetForcedLodLevel(ForcedLodLevel));
        }
    }

    /// <summary>
    /// Whether the model has more than one LOD level, or a Cull size.
    /// </summary>
    public bool HasLod { get { return hasLod; } private set { SetValue(ref hasLod, value); } }

    /// <summary>
    /// Whether the model has more than one LOD level to choose from.
    /// </summary>
    public bool HasLevelChoice { get { return hasLevelChoice; } private set { SetValue(ref hasLevelChoice, value); } }

    /// <summary>
    /// The Screen size of the model in the preview, or <c>null</c> until the preview reports it.
    /// </summary>
    public string? ScreenSizeText { get { return screenSizeText; } private set { SetValue(ref screenSizeText, value); } }

    /// <summary>
    /// The LOD level which the preview draws, or that the model is culled.
    /// </summary>
    public string? DrawnLevelText { get { return drawnLevelText; } private set { SetValue(ref drawnLevelText, value); } }

    /// <summary>
    /// Tells which levels are never drawn, or how the entries do not match the levels, or <c>null</c>.
    /// </summary>
    public string? Hint { get { return hint; } private set { SetValue(ref hint, value); } }

    private int? ForcedLodLevel => selectedLevelOption > 0 ? selectedLevelOption - 1 : null;

    protected override void OnAttachPreview(ModelPreview preview)
    {
        modelPreview = preview;
        modelPreview.SetForcedLodLevel(ForcedLodLevel);
        modelPreview.UpdateViewModelLod = UpdateViewModelLod;
    }

    private void ApplyLodState(ModelPreviewLodState state)
    {
        if (state.LevelCount + 1 != levelOptions.Count)
        {
            var selected = selectedLevelOption <= state.LevelCount ? selectedLevelOption : 0;
            var options = new List<string> { "Auto" };
            for (int level = 0; level < state.LevelCount; level++)
                options.Add($"Level {level}");

            LevelOptions = options;
            // Raise the change even when the index stays, as the list control lost its selection
            selectedLevelOption = -1;
            SelectedLevelOption = selected;
        }

        HasLod = state.LevelCount > 1 || state.HasCullSize;
        HasLevelChoice = state.LevelCount > 1;
        ScreenSizeText = FormatScreenSize(state.ScreenSize);
        DrawnLevelText = state.DrawnLevel < 0 ? "Culled" : $"Level {state.DrawnLevel}";
        Hint = GetHint(state);
    }

    private static string? GetHint(ModelPreviewLodState state)
    {
        var lastLevel = state.LevelCount - 1;
        var hints = new List<string>();

        if (state.LastDrawnLevel < lastLevel)
        {
            var firstUnused = state.LastDrawnLevel + 1;
            var unused = firstUnused == lastLevel ? $"Level {firstUnused} is" : $"Levels {firstUnused} to {lastLevel} are";
            hints.Add($"{unused} never drawn, as level {state.LastDrawnLevel} has no Screen size");
        }
        else if (lastLevel > 0 && state.EntryCount == lastLevel)
        {
            hints.Add($"Level {lastLevel} has no entry, so there is no Cull size");
        }

        var extraEntries = state.EntryCount - state.LevelCount;
        if (extraEntries > 0)
        {
            var levels = state.LevelCount == 1 ? "1 level" : $"{state.LevelCount} levels";
            var ignored = extraEntries == 1 ? "the extra entry is ignored" : "the extra entries are ignored";
            hints.Add($"{state.EntryCount} entries for {levels}: {ignored}");
        }

        return hints.Count > 0 ? string.Join(". ", hints) : null;
    }

    private static string FormatScreenSize(float screenSize)
    {
        if (float.IsPositiveInfinity(screenSize))
            return "camera inside the bounds";

        return screenSize.ToString("0.000", CultureInfo.InvariantCulture);
    }

    private void UpdateViewModelLod(ModelPreviewLodState state)
    {
        if (updatingFromGame)
            return;

        updatingFromGame = true;
        Dispatcher.LowPriorityInvokeAsync(() =>
        {
            ApplyLodState(state);
            updatingFromGame = false;
        });
    }

    private void ResetModel()
    {
        modelPreview?.ResetCamera();
    }
}
