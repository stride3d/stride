// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Stride.Embedding;
using Stride.Engine;
using Stride.Games;

namespace Stride.WinUI;

/// <summary>
/// A WinUI 3 control that hosts a Stride <see cref="Game"/> in a <see cref="SwapChainPanel"/>.
/// </summary>
/// <remarks>
/// The game runs on a thread of its own. Unloading the control stops the game; call <see cref="Start"/> with a new game
/// once the control is loaded again. Call the members on the UI thread.
/// </remarks>
public sealed class StrideView : UserControl, IDisposable, IGameHostView
{
    private readonly SwapChainPanelProvider provider;
    private readonly GameHost host;
    private bool isLoaded;

    /// <summary>
    /// Initializes a new instance of the <see cref="StrideView"/> class.
    /// </summary>
    public StrideView()
    {
        IsTabStop = true;
        UseSystemFocusVisuals = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;

        var panel = new SwapChainPanel
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        Content = panel;

        provider = new SwapChainPanelProvider(this, panel);
        host = new GameHost(this, new WinUIInputBridge(this, panel));
        host.GameStarted += (_, e) => GameStarted?.Invoke(this, e);
        host.GameStopped += (_, e) => GameStopped?.Invoke(this, e);
        host.GameFaulted += (_, error) => GameFaulted?.Invoke(this, error);
        provider.SizeChanged += (_, _) => host.TryStartPending();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>
    /// Occurs on the UI thread when the game thread starts.
    /// </summary>
    public event EventHandler GameStarted;

    /// <summary>
    /// Occurs on the UI thread when the game has stopped.
    /// </summary>
    public event EventHandler GameStopped;

    /// <summary>
    /// Occurs on the UI thread when the game ended with an exception, before <see cref="GameStopped"/>.
    /// </summary>
    public event EventHandler<Exception> GameFaulted;

    /// <summary>
    /// Gets a value indicating whether the game thread is running.
    /// </summary>
    public bool IsRunning => host.IsRunning;

    /// <summary>
    /// Gets the game the view hosts, or <see langword="null"/>.
    /// </summary>
    public Game CurrentGame => host.CurrentGame;

    /// <summary>
    /// Gets the exception that stopped the last game, or <see langword="null"/>.
    /// </summary>
    public Exception LastError => host.LastError;

    /// <summary>
    /// Gets or sets a value indicating whether the next game started in the view initializes the asset database.
    /// </summary>
    public bool InitializeDatabase
    {
        get => host.InitializeDatabase;
        set => host.InitializeDatabase = value;
    }

    /// <summary>
    /// Gets or sets a value indicating whether the game gets the Tab key; by default, Tab moves the focus to the next control.
    /// </summary>
    public bool AcceptsTab { get; set; }

    bool IGameHostView.CanStartGame => isLoaded && provider.Width > 0 && provider.Height > 0;

    int IGameHostView.PixelWidth => provider.Width;

    int IGameHostView.PixelHeight => provider.Height;

    string IGameHostView.GameThreadName => "Stride WinUI 3 game";

    /// <summary>
    /// Starts the game once the view is loaded and has a size.
    /// </summary>
    /// <param name="game">The game to run. The view owns it from now on, and disposes it when it stops.</param>
    public void Start(Game game) => host.Start(game);

    /// <summary>
    /// Stops the game. A running game stops at its next update, and <see cref="GameStopped"/> occurs once it has.
    /// </summary>
    public void Stop() => host.Stop();

    /// <summary>
    /// Stops the game and releases the panel once the game thread no longer uses it.
    /// </summary>
    public void Dispose() => host.Dispose(provider.Dispose);

    GameContext IGameHostView.CreateGameContext(int width, int height) => new GameContextWinUI3(provider, width, height);

    void IGameHostView.PostToUIThread(Action action) => DispatcherQueue.TryEnqueue(() => action());

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        isLoaded = true;
        host.TryStartPending();
        Focus(FocusState.Programmatic);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        isLoaded = false;
        host.Stop();
    }
}
