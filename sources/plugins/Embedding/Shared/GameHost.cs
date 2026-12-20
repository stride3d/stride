// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

#nullable enable

using System;
using System.Threading;
using Stride.Engine;
using Stride.Games;

namespace Stride.Embedding;

/// <summary>
/// Runs the game of a view that embeds Stride on a thread of its own, and starts, stops and disposes it.
/// </summary>
/// <remarks>
/// The members are called on the UI thread of the view. The host owns the game it is given, and disposes it when it stops.
/// </remarks>
internal sealed class GameHost
{
    private readonly IGameHostView view;
    private readonly IGameHostInput input;
    private Game? game;
    private Thread? gameThread;
    private bool startPending;
    private volatile bool stopRequested;
    private bool disposed;
    private Action? releaseView;

    public GameHost(IGameHostView view, IGameHostInput input)
    {
        this.view = view;
        this.input = input;
    }

    /// <summary>
    /// Occurs when the game thread starts.
    /// </summary>
    public event EventHandler? GameStarted;

    /// <summary>
    /// Occurs when the game has stopped, unless the host is disposed.
    /// </summary>
    public event EventHandler? GameStopped;

    /// <summary>
    /// Occurs when the game ended with an exception, unless the host is disposed.
    /// </summary>
    public event EventHandler<Exception>? GameFaulted;

    public bool IsRunning => Volatile.Read(ref gameThread) is { IsAlive: true };

    public Game? CurrentGame => Volatile.Read(ref game);

    public Exception? LastError { get; private set; }

    public bool InitializeDatabase { get; set; } = true;

    public bool IsDisposed => disposed;

    /// <summary>
    /// Starts the game as soon as the view can show it.
    /// </summary>
    public void Start(Game newGame)
    {
        ArgumentNullException.ThrowIfNull(newGame);
        ObjectDisposedException.ThrowIf(disposed, view);
        if (game != null)
            throw new InvalidOperationException("A game is already running in this view.");

        Volatile.Write(ref game, newGame);
        LastError = null;
        stopRequested = false;
        startPending = true;
        TryStartPending();
    }

    /// <summary>
    /// Stops the game. A running game stops at its next update, on its own thread.
    /// </summary>
    public void Stop()
    {
        startPending = false;
        var current = game;
        if (current == null)
            return;

        if (gameThread == null)
        {
            Volatile.Write(ref game, null);
            try
            {
                current.Dispose();
            }
            finally
            {
                if (!disposed)
                    GameStopped?.Invoke(this, EventArgs.Empty);
            }
            return;
        }

        // The game thread calls Exit itself: GameBase.Exit needs the game window, which only the game thread creates
        stopRequested = true;
    }

    /// <summary>
    /// Starts the game given to <see cref="Start"/> if the view can show it now. The view calls it when that may have changed.
    /// </summary>
    public void TryStartPending()
    {
        if (!startPending || disposed || game == null || !view.CanStartGame)
            return;

        startPending = false;
        StartGameThread(game);
    }

    /// <summary>
    /// Stops the game, then disposes the input and calls <paramref name="release"/> once no game thread uses the view.
    /// </summary>
    /// <param name="release">Releases the view. Called on the UI thread, at once when no game runs.</param>
    public void Dispose(Action release)
    {
        if (disposed)
            return;

        disposed = true;
        releaseView = release;
        Stop();
        if (gameThread == null)
            Release();
    }

    private void StartGameThread(Game runningGame)
    {
        var width = view.PixelWidth;
        var height = view.PixelHeight;

        // The game keeps its frame rate while another control of the page has the focus
        runningGame.TreatNotFocusedLikeMinimized = false;
        runningGame.GraphicsDeviceManager.PreferredBackBufferWidth = width;
        runningGame.GraphicsDeviceManager.PreferredBackBufferHeight = height;
        runningGame.GameSystems.Add(new HostUpdateSystem(this, runningGame));

        var context = view.CreateGameContext(width, height);
        context.InitializeDatabase = InitializeDatabase;

        var thread = new Thread(() => RunGame(runningGame, context))
        {
            IsBackground = true,
            Name = view.GameThreadName,
        };
        Volatile.Write(ref gameThread, thread);
        thread.Start();
        GameStarted?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateOnGameThread(Game runningGame)
    {
        if (stopRequested)
        {
            runningGame.Exit();
            return;
        }

        input.Update(runningGame.Input);
    }

    private void RunGame(Game runningGame, GameContext context)
    {
        Exception? error = null;
        try
        {
            runningGame.Run(context);
        }
        catch (Exception e)
        {
            error = e;
        }

        try
        {
            runningGame.Dispose();
        }
        catch (Exception e)
        {
            error ??= e;
        }

        view.PostToUIThread(() => OnGameEnded(error));
    }

    private void OnGameEnded(Exception? error)
    {
        Volatile.Write(ref game, null);
        Volatile.Write(ref gameThread, null);
        stopRequested = false;
        LastError = error;
        input.Detach();

        if (disposed)
        {
            Release();
            return;
        }

        if (error != null)
            GameFaulted?.Invoke(this, error);
        GameStopped?.Invoke(this, EventArgs.Empty);
    }

    private void Release()
    {
        input.Dispose();
        releaseView?.Invoke();
        releaseView = null;
    }

    /// <summary>
    /// Runs the work of the host on the game thread, before the input system reads its sources. Its first update runs before the first frame.
    /// </summary>
    private sealed class HostUpdateSystem : GameSystemBase
    {
        private readonly GameHost host;
        private readonly Game game;

        public HostUpdateSystem(GameHost host, Game game)
            : base(game.Services)
        {
            this.host = host;
            this.game = game;
            Enabled = true;
            UpdateOrder = InputSystem.DefaultUpdateOrder - 1;
        }

        public override void Update(GameTime gameTime) => host.UpdateOnGameThread(game);
    }
}
