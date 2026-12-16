// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Microsoft.Maui.Controls;
using Stride.Engine;

namespace Stride.Maui;

/// <summary>
/// A .NET MAUI control that hosts a Stride <see cref="Game"/>.
/// </summary>
public class StrideView : View
{
    /// <summary>
    /// Identifies the <see cref="Game"/> bindable property.
    /// </summary>
    public static readonly BindableProperty GameProperty = BindableProperty.Create(
        nameof(Game),
        typeof(Game),
        typeof(StrideView),
        null);

    /// <summary>
    /// Identifies the <see cref="InitializeDatabase"/> bindable property.
    /// </summary>
    public static readonly BindableProperty InitializeDatabaseProperty = BindableProperty.Create(
        nameof(InitializeDatabase),
        typeof(bool),
        typeof(StrideView),
        true);

    /// <summary>
    /// Occurs when the hosted game has started.
    /// </summary>
    public event EventHandler? GameStarted;

    /// <summary>
    /// Occurs when the hosted game has stopped.
    /// </summary>
    public event EventHandler? GameStopped;

    /// <summary>
    /// Occurs when the hosted game ended with an exception.
    /// </summary>
    public event EventHandler<Exception>? GameFaulted;

    /// <summary>
    /// Gets or sets the game hosted by the control.
    /// </summary>
    public Game? Game
    {
        get => (Game?)GetValue(GameProperty);
        set => SetValue(GameProperty, value);
    }

    /// <summary>
    /// Gets or sets whether the game initializes the asset database.
    /// </summary>
    public bool InitializeDatabase
    {
        get => (bool)GetValue(InitializeDatabaseProperty);
        set => SetValue(InitializeDatabaseProperty, value);
    }

    /// <summary>
    /// Gets a value indicating whether a game is currently running.
    /// </summary>
    public bool IsRunning => Handler is StrideViewHandler handler && handler.IsRunning;

    /// <summary>
    /// Gets the game currently hosted by the view, or <see langword="null"/>.
    /// </summary>
    public Game? CurrentGame => Handler is StrideViewHandler handler ? handler.CurrentGame : Game;

    /// <summary>
    /// Gets the last exception that stopped the game, or <see langword="null"/>.
    /// </summary>
    public Exception? LastError => Handler is StrideViewHandler handler ? handler.LastError : null;

    /// <summary>
    /// Starts the given game in the control.
    /// </summary>
    /// <param name="game">The game to run. The view owns and disposes it when it stops.</param>
    public void Start(Game game)
    {
        ArgumentNullException.ThrowIfNull(game);
        Game = game;
    }

    /// <summary>
    /// Stops the running game.
    /// </summary>
    public void Stop()
    {
        if (Handler is StrideViewHandler handler)
            handler.StopGame();
        else
            Game = null;
    }

    internal void RaiseGameStarted() => GameStarted?.Invoke(this, EventArgs.Empty);

    internal void RaiseGameStopped() => GameStopped?.Invoke(this, EventArgs.Empty);

    internal void RaiseGameFaulted(Exception error) => GameFaulted?.Invoke(this, error);
}
