// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Data;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.Settings;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Extensions;
using Stride.Core.Presentation.Behaviors;
using Stride.Core.Presentation.Extensions;
using AvalonDock;
using AvalonDock.Layout;
using AvalonDock.Layout.Serialization;
using Microsoft.Xaml.Behaviors;
using Stride.GameStudio.ViewModels;
using Stride.GameStudio.Helpers;
using Stride.GameStudio.View;

namespace Stride.GameStudio.Layout
{
    /// <summary>
    /// A class that manages the docking layout of a <see cref="GameStudioWindow"/>, including switching between Editor and Normal mode, saving/loading
    /// layout information into the settings file, and resetting layout to default.
    /// </summary>
    internal class DockingLayoutManager
    {
        private readonly MRUAdditionalDataCollection mruDataCollection = new MRUAdditionalDataCollection(InternalSettings.LoadProfileCopy, GameStudioInternalSettings.MostRecentlyUsedSessionsData, InternalSettings.WriteFile);
        private readonly GameStudioWindow gameStudioWindow;
        private readonly SessionViewModel session;
        private bool isInEditorLayout;
        private bool ignoreLayoutSwitches;

        private struct BindingInfo
        {
            public readonly Binding Binding;
            public readonly DependencyProperty Property;

            private BindingInfo(Binding binding, DependencyProperty property)
            {
                Binding = binding;
                Property = property;
            }

            public static BindingInfo FromBindingExpression(BindingExpression bindingExpression)
            {
                return new BindingInfo(bindingExpression.ParentBinding.CloneBinding(), bindingExpression.TargetProperty);
            }
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="DockingLayoutManager"/> class.
        /// </summary>
        /// <param name="gameStudioWindow">The Game Studio window that contains the docking layout.</param>
        /// <param name="session">The session opened in the Game Studio.</param>
        public DockingLayoutManager(GameStudioWindow gameStudioWindow, SessionViewModel session)
        {
            this.gameStudioWindow = gameStudioWindow ?? throw new ArgumentNullException(nameof(gameStudioWindow));
            this.session = session ?? throw new ArgumentNullException(nameof(session));
        }

        /// <summary>
        /// Gets the <see cref="DockingManager"/> handled by this instance.
        /// </summary>
        public DockingManager DockingManager => gameStudioWindow.Docking;

        /// <summary>
        /// Saves the currently active layout (Editor or Normal) into the settings file.
        /// </summary>
        public void SaveCurrentLayout()
        {
            var layout = GetDockingLayout();
            if (isInEditorLayout)
                mruDataCollection.UpdateEditorsLayout(session.SessionFilePath, layout);
            else
                mruDataCollection.UpdateLayout(session.SessionFilePath, layout);
        }

        /// <summary>
        /// Saves the given list of assets as currently open in the settings file.
        /// </summary>
        /// <param name="openAssets">The list of asset to save as open.</param>
        /// <remarks>Assets that are currently deleted or that are not editable will be filtered out.</remarks>
        public void SaveOpenAssets(IEnumerable<AssetViewModel> openAssets)
        {
            // Filter assets
            var assetIds = openAssets?.Where(a => !a.IsDeleted && a.IsEditable).Select(a => a.AssetItem.Id) ?? Enumerable.Empty<AssetId>();
            mruDataCollection.UpdateOpenedAssets(session.SessionFilePath, assetIds);
        }

        /// <summary>
        /// Loads the list of open assets that are currently saved in the settings file.
        /// </summary>
        /// <returns>A collection of <see cref="AssetId"/> representing asset that were saved as open.</returns>
        public IEnumerable<AssetId> LoadOpenAssets()
        {
            var mruData = mruDataCollection.GetData(session.SessionFilePath);
            return mruData != null ? mruData.OpenedAssets : Enumerable.Empty<AssetId>();
        }

        /// <summary>
        /// Switches to the Editor layout, if it's not already the currently active layout.
        /// </summary>
        /// <remarks>This will save the previous layout. If the new layout cannot be loaded from settings, it will be reset to default before being applied</remarks>
        public void SwitchToEditorLayout() => SwitchToLayout(true);

        /// <summary>
        /// Switches to the Normal layout, if it's not already the currently active layout.
        /// </summary>
        /// <remarks>This will save the previous layout. If the new layout cannot be loaded from settings, it will be reset to default before being applied</remarks>
        public void SwitchToNormalLayout() => SwitchToLayout(false);

        /// <summary>
        /// Applies the Editor or the Normal layout from the settings file (or the default one if it cannot be loaded), without saving the current one.
        /// </summary>
        /// <param name="editorLayout"><c>true</c> for the Editor layout, when editors open next; <c>false</c> for the Normal layout.</param>
        public void LoadLayout(bool editorLayout)
        {
            isInEditorLayout = editorLayout;
            LoadLayoutFromSettings(mruDataCollection.GetData(session.SessionFilePath));
        }

        /// <summary>
        /// Closes the editors, then resets all layouts to factory settings and applies the default Editor or Normal layout.
        /// </summary>
        /// <param name="closeEditors">Closes all the editors, and returns <c>false</c> when some stay open.</param>
        /// <param name="editorLayout"><c>true</c> for the Editor layout, when editors open next; <c>false</c> for the Normal layout.</param>
        /// <returns><c>false</c> when some editors stayed open: the layouts are then unchanged.</returns>
        public bool ResetAllLayouts(Func<bool> closeEditors, bool editorLayout)
        {
            // Closing the last editor must not apply the Normal layout: the default layout replaces it right after.
            ignoreLayoutSwitches = true;
            try
            {
                if (!closeEditors())
                    return false;
            }
            finally
            {
                ignoreLayoutSwitches = false;
            }

            mruDataCollection.ResetAllLayouts(session.SessionFilePath);
            GameStudioViewModel.GameStudio.Panels.SetAllPanelVisible();
            LoadLayout(editorLayout);
            return true;
        }

        private void SwitchToLayout(bool toEditorLayout)
        {
            if (isInEditorLayout == toEditorLayout || ignoreLayoutSwitches)
                return;

            SaveCurrentLayout();
            LoadLayout(toEditorLayout);
        }

        private void LoadLayoutFromSettings(MRUAdditionalData data, bool resetLayoutIfFailed = true)
        {
            // A project opened for the first time has no data
            var isUpToDate = data?.DockingLayoutVersion == GameStudioInternalSettings.CurrentLayoutVersion;
            BindableSelectedItemsControl.DisableBindings = true;
            try
            {
                // This exception is normal and will trigger a reset of the layout, since no layout can be loaded from the settings file.
                if (!isUpToDate)
                    throw new InvalidOperationException("Layout is missing or out of date, need reset.");

                var layout = isInEditorLayout ? data.DockingLayoutEditors : data.DockingLayout;

                // This exception is normal and will trigger a reset of the layout, since no layout can be loaded from the settings file.
                if (string.IsNullOrWhiteSpace(layout))
                    throw new InvalidOperationException("No layout available in the settings file.");

                ApplyDockingLayout(layout);
            }
            catch (Exception)
            {
                if (!resetLayoutIfFailed)
                    return;

                // Erase saved layout if we're unable to load it.
                if (!isUpToDate)
                {
                    mruDataCollection.ResetAllLayouts(session.SessionFilePath);
                }
                else if (isInEditorLayout)
                {
                    mruDataCollection.ResetEditorsLayout(session.SessionFilePath);
                }
                else
                {
                    mruDataCollection.ResetLayout(session.SessionFilePath);
                }
                // And attempt to load the reset layout.
                LoadLayoutFromSettings(mruDataCollection.GetData(session.SessionFilePath), false);
            }
            finally
            {
                BindableSelectedItemsControl.DisableBindings = false;
            }
        }

        // Apply at most one layout per dispatcher operation: AvalonDock shows the floating windows of a layout in a later
        // operation, and throws when the next layout already closed them.
        private void ApplyDockingLayout(string text)
        {
            // Save the binding expressions of all the current anchorables
            var bindings = new Dictionary<string, List<BindingInfo>>();
            var contentIdToBehaviors = new Dictionary<string, Behavior[]>();
            foreach (var anchorable in AvalonDockHelper.GetAllAnchorables(DockingManager).Where(x => !string.IsNullOrEmpty(x.ContentId)))
            {
                var titleBindingInfo = BindingInfo.FromBindingExpression(BindingOperations.GetBindingExpression(anchorable, LayoutContent.TitleProperty));
                var isVisibleBindingInfo = BindingInfo.FromBindingExpression(BindingOperations.GetBindingExpression(anchorable, AvalonDockHelper.IsVisibleProperty));
                bindings.Add(anchorable.ContentId, new List<BindingInfo> { titleBindingInfo, isVisibleBindingInfo });

                // Save behaviors, although complex bindings (eg. nested bindings) will not be restored properly...
                var behaviorCollection = Interaction.GetBehaviors(anchorable);
                if (behaviorCollection.Count > 0)
                {
                    var pendingBehaviours = behaviorCollection.ToArray();
                    behaviorCollection.Clear();
                    contentIdToBehaviors.Add(anchorable.ContentId, pendingBehaviours);
                }
            }
            // Unregister docking manager
            AvalonDockHelper.UnregisterDockingManager(DockingManager);
            // This is a bit of a hack, but we need to do this with AssetPreview due to how bad the LayoutAnchorable is on determining
            // if it's actually visible or not.
            var assetPreviewAnchorable = AvalonDockHelper.GetAllAnchorables(DockingManager).FirstOrDefault(x => string.Equals(x.ContentId, "AssetPreview"));
            if (assetPreviewAnchorable != null)
            {
                gameStudioWindow.UnregisterAssetPreview(assetPreviewAnchorable);
            }
            // Deserialize the string
            using (var stream = new MemoryStream())
            {
                var writer = new StreamWriter(stream);
                writer.Write(text);
                writer.Flush();
                stream.Seek(0, SeekOrigin.Begin);
                var serializer = new XmlLayoutSerializer(DockingManager);
                serializer.Deserialize(stream);
            }
            // Apply saved the binding expressions to the newly deserialized anchorables
            foreach (var anchorable in AvalonDockHelper.GetAllAnchorables(DockingManager).Where(x => !string.IsNullOrEmpty(x.ContentId)))
            {
                if (bindings.TryGetValue(anchorable.ContentId, out var bindingInfos))
                {
                    foreach (var bindingInfo in bindingInfos)
                    {
                        BindingOperations.SetBinding(anchorable, bindingInfo.Property, bindingInfo.Binding);
                    }
                }

                if (contentIdToBehaviors.TryGetValue(anchorable.ContentId, out var pendingBehaviours))
                {
                    // Restore behaviors
                    var behaviorCollection = Interaction.GetBehaviors(anchorable);
                    foreach (var b in pendingBehaviours)
                    {
                        b.Attach(anchorable);
                        behaviorCollection.Add(b);
                    }
                }
            }
            // Re-register docking manager with new layout
            AvalonDockHelper.RegisterDockingManager(session.ServiceProvider, DockingManager);
            // Hack: need to get AssetPreview and register handlers again
            assetPreviewAnchorable = AvalonDockHelper.GetAllAnchorables(DockingManager).FirstOrDefault(x => string.Equals(x.ContentId, "AssetPreview"));
            if (assetPreviewAnchorable != null)
            {
                gameStudioWindow.RegisterAssetPreview(assetPreviewAnchorable);
            }
        }

        private string GetDockingLayout()
        {
            try
            {
                using var stream = new MemoryStream();
                var serializer = new XmlLayoutSerializer(DockingManager);
                serializer.Serialize(stream);

                stream.Seek(0, SeekOrigin.Begin);
                var reader = new StreamReader(stream);
                var text = reader.ReadToEnd();
                return text;
            }
            catch (Exception)
            {
                // If an error occurs, we do not want to save a half-written XML file, so let's reset the layout instead.
                return string.Empty;
            }
        }
    }
}
