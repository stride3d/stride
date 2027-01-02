// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

namespace Stride.Core.Presentation.Quantum.Presenters;

/// <summary>
/// A build of node presenters on another thread than the one that changes their nodes.
/// </summary>
/// <remarks>
/// The presenters follow their nodes as soon as they are created. Until <see cref="TryTakeOver"/>, a change made by another
/// thread does not touch them: it makes the build out of date, to dispose and to start again.
/// </remarks>
public sealed class BackgroundPresenterBuild : IDisposable
{
    private const int Building = 0;
    private const int OutOfDate = 1;
    private const int TakenOver = 2;

    [ThreadStatic]
    private static BackgroundPresenterBuild? current;

    private List<INodePresenter> presenters = [];
    private int state;

    /// <summary>
    /// Gets whether a node changed before the presenters were taken over.
    /// </summary>
    public bool IsOutOfDate => Volatile.Read(ref state) == OutOfDate;

    /// <summary>
    /// Runs the given function on the calling thread: the presenters it creates belong to this build.
    /// </summary>
    public TResult Run<TResult>(Func<TResult> build)
    {
        ArgumentNullException.ThrowIfNull(build);
        var previous = current;
        current = this;
        try
        {
            return build();
        }
        finally
        {
            current = previous;
        }
    }

    /// <summary>
    /// Makes the presenters react to the changes of their nodes from now on, unless the build is out of date.
    /// </summary>
    /// <returns><c>true</c> if the presenters can be used, <c>false</c> if the build is out of date.</returns>
    /// <remarks>Call it once <see cref="Run"/> ended, on the thread that changes the nodes.</remarks>
    public bool TryTakeOver()
    {
        if (Interlocked.CompareExchange(ref state, TakenOver, Building) != Building)
            return false;

        presenters = [];
        return true;
    }

    /// <summary>
    /// Disposes the presenters, also those of a tree that an exception left incomplete, unless they were taken over.
    /// </summary>
    public void Dispose()
    {
        foreach (var presenter in presenters)
        {
            presenter.Dispose();
        }
        presenters = [];
    }

    /// <summary>
    /// Adds a presenter to the build that runs on the calling thread, if any.
    /// </summary>
    internal static BackgroundPresenterBuild? Register(INodePresenter presenter)
    {
        current?.presenters.Add(presenter);
        return current;
    }

    /// <summary>
    /// Marks the build as out of date, unless the presenters were taken over or the build itself makes the change.
    /// </summary>
    /// <returns><c>true</c> if the presenters must not react to the change.</returns>
    internal bool DeferChange()
    {
        return current != this && Interlocked.CompareExchange(ref state, OutOfDate, Building) != TakenOver;
    }
}
