// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.ComponentModel;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics;
using BepuUtilities.Collections;
using BepuUtilities.Memory;
using BepuUtilities;
using Stride.BepuPhysics.Components;
using Stride.BepuPhysics.Definitions.Contacts;
using Stride.BepuPhysics.Definitions.Raycast;
using Stride.BepuPhysics.Definitions.SimTests;
using Stride.Heightfield;
using Stride.BepuPhysics.Definitions;
using Stride.BepuPhysics.Definitions.Colliders.Voxels;
using Stride.Core.Mathematics;
using Stride.Core.Threading;
using Stride.Core;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Stride.Core.MicroThreading;
using Stride.Core.Serialization;
using Stride.Engine;
using BRigidPose = BepuPhysics.RigidPose;
using SRigidPose = Stride.BepuPhysics.Definitions.RigidPose;
using SBodyVelocity = Stride.BepuPhysics.Definitions.BodyVelocity;
using Stride.BepuPhysics.Systems.Characters;
using System.Numerics;

namespace Stride.BepuPhysics;

/// <summary> Handles <see cref="BepuSimulation.BodiesWoke"/> and <see cref="BepuSimulation.BodiesFellAsleep"/>. </summary>
public delegate void BodiesSleepHandler(BepuSimulation simulation, IReadOnlyList<BodyComponent> bodies);

[DataContract]
public sealed class BepuSimulation : IDisposable
{
    private const string CategoryTime = "Time";
    private const string CategoryConstraints = "Constraints";
    private const string CategoryForces = "Forces";
    private const string MaskCategory = "Collision Matrix";

    private TimeSpan _fixedTimeStep = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 60);
    private readonly Dictionary<Type, Elider> _simulationUpdateComponents = new();
    private readonly List<BodyComponent> _interpolatedBodies = new();
    private readonly List<BodyComponent> _awakeBodies = new(); // Awake at the end of the last tick, or attached since
    private readonly List<BodyComponent> _woke = new();
    private readonly List<BodyComponent> _fellAsleep = new();
    private DispatcherWrapper _threadDispatcher;
    private TimeSpan _remainingUpdateTime;
    private int _solverSubStep;
    private TimeSpan _softStartRemainingDuration;
    private bool _softStartScheduled = false;
    private bool _softStartActive = false;
    private UrlReference<Scene>? _associatedScene = null;
    private Scheduler? _scheduler;
    private AwaitRunner _preTickRunner = new();
    private AwaitRunner _postTickRunner = new();

    internal CharacterControllers Characters { get; }

    internal BufferPool BufferPool { get; }

    internal CollidableProperty<MaterialProperties> CollidableMaterials { get; } = new();
    internal ContactEventsManager ContactEvents { get; }

    internal List<BodyComponent?> Bodies { get; } = new();
    internal List<StaticComponent?> Statics { get; } = new();

    /// <inheritdoc cref="Stride.BepuPhysics.Definitions.CollisionMatrix"/>
    [DataMemberIgnore]
    public CollisionMatrix CollisionMatrix = CollisionMatrix.All; // Keep this as a field, user need ref access for writes

    /// <summary>
    /// Accessing and altering this object is inherently unsupported and unsafe, this is the internal bepu simulation.
    /// </summary>
    [DataMemberIgnore]
    public Simulation Simulation { get; }

    /// <summary>
    /// The scene associated with this simulation.
    /// </summary>
    /// <remarks>
    /// When this is set, entities spawning inside this scene will be automatically associated with
    /// this simulation as long as their <see cref="CollidableComponent.SimulationSelector"/> is set to <see cref="SceneBasedSimulationSelector"/>.
    /// See <see cref="SceneBasedSimulationSelector"/> for more info.
    /// </remarks>
    public UrlReference<Scene>? AssociatedScene
    {
        get
        {
            return _associatedScene;
        }
        set
        {
            if (value?.IsEmpty == true)
                throw new ArgumentException("Url must be valid, assign null instead");

            _associatedScene = value;
        }
    }

    /// <summary>
    /// The number of threads the simulation may use.
    /// </summary>
    /// <remarks>
    /// <see cref="Dispatcher.MaxDegreeOfParallelism"/> is the upper bound, -1 will default to that value.
    /// A value greater than <see cref="Dispatcher.MaxDegreeOfParallelism"/> will further split the work, potentially improving throughput depending on the context and simulation.
    /// </remarks>
    [Display(-1, "Thread Count")]
    public int ThreadCount
    {
        get;
        set
        {
            field = value;
            RefreshWorkerCount();
        }
    } = -1;

    /// <summary>
    /// Whether to update the simulation.
    /// </summary>
    /// <remarks>
    /// False also disables contact processing but won't prevent re-synchronization of static physics bodies to their engine counterpart
    /// </remarks>
    [Display(0, "Enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Allow entity synchronization to occur across multiple threads instead of just the main thread
    /// </summary>
    [Display(1, "Parallel Update")]
    public bool ParallelUpdate { get; set; } = true;

    /// <summary>
    /// Whether to use a deterministic time step when using multithreading. When set to true, additional time is spent sorting constraint additions and transfers.
    /// </summary>
    /// <remarks>
    /// This can only affect determinism locally- different processor architectures may implement instructions differently.
    /// There is also some performance cost
    /// </remarks>
    [Display(2, "Deterministic")]
    public bool Deterministic
    {
        get => Simulation.Deterministic;
        set => Simulation.Deterministic = value;
    }

    /// <summary>
    /// The number of seconds per step to simulate. Lossy, prefer <see cref="FixedTimeStep"/>.
    /// </summary>
    /// <inheritdoc cref="FixedTimeStep"/>
    [Display(3, "Fixed Time Step (s)", CategoryTime)]
    public double FixedTimeStepSeconds
    {
        get => FixedTimeStep.TotalSeconds;
        set => FixedTimeStep = TimeSpan.FromSeconds(value);
    }

    /// <summary>
    /// The speed of the simulation compared to real-time.
    /// </summary>
    /// <remarks>
    /// This stacks with <see cref="Stride.Games.GameTime"/>.<see cref="Stride.Games.GameTime.Factor"/>,
    /// changing that one already affects the simulation speed.
    /// </remarks>
    [Display(4, "Time Scale", CategoryTime)]
    public float TimeScale { get; set; } = 1f;

    /// <summary>
    /// The span of time physics can catch up to when the game runs slow.
    /// Once exceeded, the rest is either postponed to next frame or dropped based on <see cref="DropPostponedTicks"/>.
    /// </summary>
    /// <remarks>
    /// This is not the same as the wall-clock time physics processing could take;
    /// if this value is set to a second and last frame was two seconds ago,
    /// physics will catch up to that first second regardless of the time it takes to do so.
    /// <para/>
    /// It should be set fairly high to avoid physics slowing down along with the framerate of the game,
    /// but not so much that physics tanks the framerate unnecessarily when it is the one affecting the framerate.
    /// <para/>
    /// Negative values are ignored, while values between zero and <see cref="FixedTimeStep"/> cause all physics ticks to be postponed or dropped.
    /// <para/>
    /// Internally, this time is rounded down to the closest multiple of <see cref="FixedTimeStep"/>
    /// to ensure that dropped ticks retain the same time interval.
    /// <para/>
    /// In a default game setup, this property's upper limit would be constrained by <see cref="Stride.Games.GameBase.MaximumElapsedTime"/>;
    /// frames won't report a longer delta time than that span.
    /// When <see cref="MaximumTimeSpanToProcess"/> equals or exceeds that value, physics and game-time are guaranteed to be synchronized,
    /// behaving essentially like an unlimited cap on the amount of ticks that can be processed per frame.
    /// </remarks>
    [Display(6, "Maximum time span to process", CategoryTime)]
    public TimeSpan MaximumTimeSpanToProcess
    {
        get;
        set => field = value >= TimeSpan.Zero ? value : field;
    } = TimeSpan.FromSeconds(0.25f);

    /// <summary>
    /// When physics has to catch up to game time, should any time past
    /// the <see cref="MaximumTimeSpanToProcess"/> window be dropped instead of postponed.
    /// </summary>
    /// <remarks>
    /// Dropping will cause physics time and game time to diverge,
    /// potentially introducing issues in your components implementing <see cref="ISimulationUpdate"/>
    /// </remarks>
    [Display(7, "Drop Postponed Ticks", CategoryTime)]
    public bool DropPostponedTicks { get; set; }

    /// <summary>
    /// Raised at the end of each tick in which bodies woke, with those bodies.
    /// </summary>
    /// <remarks>
    /// A body is compared at the end of a tick with what it was at the end of the tick before, whatever changed it in between: a contact, a constraint, <see cref="BodyComponent.Awake"/> or the solver's own sleep.
    /// A body that is attached is awake and raises nothing, and a body that is detached raises nothing either.
    /// Changes that attach a body again, like a change to its collider, wake it without raising <see cref="BodiesWoke"/>.
    /// The list is valid only during the call, and a handler called earlier may have detached some of its bodies.
    /// Raised after <see cref="ISimulationUpdate.AfterSimulationUpdate"/> and the <see cref="AfterUpdate"/> continuations of the same tick.
    /// </remarks>
    public event BodiesSleepHandler? BodiesWoke;

    /// <summary>
    /// Raised at the end of each tick in which bodies fell asleep, with those bodies, after <see cref="BodiesWoke"/>.
    /// </summary>
    /// <inheritdoc cref="BodiesWoke"/>
    public event BodiesSleepHandler? BodiesFellAsleep;

    /// <summary>
    /// Allows for per-body features like <see cref="BodyComponent.Gravity"/> at a cost to the simulation's performance
    /// </summary>
    /// <remarks>
    /// <see cref="BodyComponent.Gravity"/> will be ignored if this is false.
    /// </remarks>
    [Display(6, "Per Body Attributes", CategoryForces)]
    public bool UsePerBodyAttributes
    {
        get => ((PoseIntegrator<StridePoseIntegratorCallbacks>)Simulation.PoseIntegrator).Callbacks.UsePerBodyAttributes;
        set => ((PoseIntegrator<StridePoseIntegratorCallbacks>)Simulation.PoseIntegrator).Callbacks.UsePerBodyAttributes = value;
    }

    /// <summary>
    /// Global gravity settings. This gravity will be applied to all bodies in the simulations that are not kinematic.
    /// </summary>
    [Display(7, "Gravity", CategoryForces)]
    public Vector3 PoseGravity
    {
        get => ((PoseIntegrator<StridePoseIntegratorCallbacks>)Simulation.PoseIntegrator).Callbacks.Gravity;
        set => ((PoseIntegrator<StridePoseIntegratorCallbacks>)Simulation.PoseIntegrator).Callbacks.Gravity = value;
    }

    /// <summary>
    /// Controls linear damping, how fast object loose their linear velocity
    /// </summary>
    [Display(8, "Linear Damping", CategoryForces)]
    public float PoseLinearDamping
    {
        get => ((PoseIntegrator<StridePoseIntegratorCallbacks>)Simulation.PoseIntegrator).Callbacks.LinearDamping;
        set => ((PoseIntegrator<StridePoseIntegratorCallbacks>)Simulation.PoseIntegrator).Callbacks.LinearDamping = value;
    }

    /// <summary>
    /// Controls angular damping, how fast object loose their angular velocity
    /// </summary>
    [Display(9, "Angular Damping", CategoryForces)]
    public float PoseAngularDamping
    {
        get => ((PoseIntegrator<StridePoseIntegratorCallbacks>)Simulation.PoseIntegrator).Callbacks.AngularDamping;
        set => ((PoseIntegrator<StridePoseIntegratorCallbacks>)Simulation.PoseIntegrator).Callbacks.AngularDamping = value;
    }

    /// <summary>
    /// The number of iterations for the solver
    /// </summary>
    /// <remarks>
    /// Smaller values improve performance at the cost of stability and precision.
    /// </remarks>
    [Display(10, "Solver Iteration", CategoryConstraints)]
    public int SolverIteration { get => Simulation.Solver.VelocityIterationCount; init => Simulation.Solver.VelocityIterationCount = value; }

    /// <summary>
    /// The number of sub-steps used when solving constraints
    /// </summary>
    /// <remarks>
    /// Smaller values improve performance at the cost of stability and precision.
    /// </remarks>
    [Display(11, "Solver SubStep", CategoryConstraints)]
    public int SolverSubStep
    {
        get => _solverSubStep;
        init
        {
            _solverSubStep = value;
            Simulation.Solver.SubstepCount = value;
        }
    }

    /// <summary>
    /// The duration for the SoftStart; when the simulation starts up, more <see cref="SolverSubStep"/>
    /// run to improve constraints stability and let them come to rest sooner.
    /// </summary>
    /// <remarks>
    /// Negative or 0 disables this feature.
    /// </remarks>
    [Display(12, "SoftStart Duration", CategoryConstraints)]
    public TimeSpan SoftStartDuration { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Multiplier over <see cref="SolverSubStep"/> during Soft Start
    /// </summary>
    /// <remarks>
    /// Values below one are ignored.
    /// </remarks>
    [Display(13, "SoftStart Substep factor", CategoryConstraints)]
    public int SoftStartSubstepFactor
    {
        get;
        set => field = value >= 1 ? value : field;
    } = 4;

    /// <summary>
    /// The amount of time between individual simulation steps/ticks, by default ~16.67 milliseconds which would run 60 ticks per second
    /// </summary>
    /// <remarks>
    /// Larger values improve performance at the cost of stability and precision.
    /// <para/>
    /// A value larger than <see cref="MaximumTimeSpanToProcess"/> causes all physics ticks to be postponed or dropped,
    /// see remarks for that property.
    /// </remarks>
    [DataMemberIgnore]
    public TimeSpan FixedTimeStep
    {
        get => _fixedTimeStep;
        set
        {
            if (value.Ticks <= 0)
                throw new ArgumentException("Duration provided must be greater than zero");
            _fixedTimeStep = value;
        }
    }

    #region UglyEditorWorkaroundForMasks
    // This nonsense is temporary, we need a specific editor UI for this
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer0 { get => CollisionMatrix.Get(CollisionLayer.Layer0); set => CollisionMatrix.Set(CollisionLayer.Layer0, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer1 { get => CollisionMatrix.Get(CollisionLayer.Layer1); set => CollisionMatrix.Set(CollisionLayer.Layer1, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer2 { get => CollisionMatrix.Get(CollisionLayer.Layer2); set => CollisionMatrix.Set(CollisionLayer.Layer2, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer3 { get => CollisionMatrix.Get(CollisionLayer.Layer3); set => CollisionMatrix.Set(CollisionLayer.Layer3, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer4 { get => CollisionMatrix.Get(CollisionLayer.Layer4); set => CollisionMatrix.Set(CollisionLayer.Layer4, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer5 { get => CollisionMatrix.Get(CollisionLayer.Layer5); set => CollisionMatrix.Set(CollisionLayer.Layer5, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer6 { get => CollisionMatrix.Get(CollisionLayer.Layer6); set => CollisionMatrix.Set(CollisionLayer.Layer6, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer7 { get => CollisionMatrix.Get(CollisionLayer.Layer7); set => CollisionMatrix.Set(CollisionLayer.Layer7, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer8 { get => CollisionMatrix.Get(CollisionLayer.Layer8); set => CollisionMatrix.Set(CollisionLayer.Layer8, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer9 { get => CollisionMatrix.Get(CollisionLayer.Layer9); set => CollisionMatrix.Set(CollisionLayer.Layer9, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer10 { get => CollisionMatrix.Get(CollisionLayer.Layer10); set => CollisionMatrix.Set(CollisionLayer.Layer10, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer11 { get => CollisionMatrix.Get(CollisionLayer.Layer11); set => CollisionMatrix.Set(CollisionLayer.Layer11, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer12 { get => CollisionMatrix.Get(CollisionLayer.Layer12); set => CollisionMatrix.Set(CollisionLayer.Layer12, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer13 { get => CollisionMatrix.Get(CollisionLayer.Layer13); set => CollisionMatrix.Set(CollisionLayer.Layer13, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer14 { get => CollisionMatrix.Get(CollisionLayer.Layer14); set => CollisionMatrix.Set(CollisionLayer.Layer14, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer15 { get => CollisionMatrix.Get(CollisionLayer.Layer15); set => CollisionMatrix.Set(CollisionLayer.Layer15, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer16 { get => CollisionMatrix.Get(CollisionLayer.Layer16); set => CollisionMatrix.Set(CollisionLayer.Layer16, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer17 { get => CollisionMatrix.Get(CollisionLayer.Layer17); set => CollisionMatrix.Set(CollisionLayer.Layer17, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer18 { get => CollisionMatrix.Get(CollisionLayer.Layer18); set => CollisionMatrix.Set(CollisionLayer.Layer18, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer19 { get => CollisionMatrix.Get(CollisionLayer.Layer19); set => CollisionMatrix.Set(CollisionLayer.Layer19, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer20 { get => CollisionMatrix.Get(CollisionLayer.Layer20); set => CollisionMatrix.Set(CollisionLayer.Layer20, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer21 { get => CollisionMatrix.Get(CollisionLayer.Layer21); set => CollisionMatrix.Set(CollisionLayer.Layer21, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer22 { get => CollisionMatrix.Get(CollisionLayer.Layer22); set => CollisionMatrix.Set(CollisionLayer.Layer22, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer23 { get => CollisionMatrix.Get(CollisionLayer.Layer23); set => CollisionMatrix.Set(CollisionLayer.Layer23, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer24 { get => CollisionMatrix.Get(CollisionLayer.Layer24); set => CollisionMatrix.Set(CollisionLayer.Layer24, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer25 { get => CollisionMatrix.Get(CollisionLayer.Layer25); set => CollisionMatrix.Set(CollisionLayer.Layer25, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer26 { get => CollisionMatrix.Get(CollisionLayer.Layer26); set => CollisionMatrix.Set(CollisionLayer.Layer26, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer27 { get => CollisionMatrix.Get(CollisionLayer.Layer27); set => CollisionMatrix.Set(CollisionLayer.Layer27, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer28 { get => CollisionMatrix.Get(CollisionLayer.Layer28); set => CollisionMatrix.Set(CollisionLayer.Layer28, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer29 { get => CollisionMatrix.Get(CollisionLayer.Layer29); set => CollisionMatrix.Set(CollisionLayer.Layer29, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer30 { get => CollisionMatrix.Get(CollisionLayer.Layer30); set => CollisionMatrix.Set(CollisionLayer.Layer30, value); }
    [DefaultValue(CollisionMask.Everything), Display(category:MaskCategory)] public CollisionMask Layer31 { get => CollisionMatrix.Get(CollisionLayer.Layer31); set => CollisionMatrix.Set(CollisionLayer.Layer31, value); }
    #endregion

    public BepuSimulation()
    {
        var targetThreadCount = ThreadCount > -1 ? ThreadCount : Dispatcher.MaxDegreeOfParallelism;

        #warning Consider wrapping stride's threadpool/dispatcher into an IThreadDispatcher and passing that over to bepu instead of using their dispatcher
        _threadDispatcher = new DispatcherWrapper(targetThreadCount);
        BufferPool = new BufferPool();
        ContactEvents = new ContactEventsManager(BufferPool, this, targetThreadCount);

        var strideNarrowPhaseCallbacks = new StrideNarrowPhaseCallbacks(this, ContactEvents, CollidableMaterials);
        var stridePoseIntegratorCallbacks = new StridePoseIntegratorCallbacks(CollidableMaterials);
        var solveDescription = new SolveDescription(8, 1);

        Simulation = Simulation.Create(BufferPool, strideNarrowPhaseCallbacks, stridePoseIntegratorCallbacks, solveDescription);
        _solverSubStep = Simulation.Solver.SubstepCount;

        Definitions.Colliders.HeightfieldCollisionTasks.Register(Simulation.NarrowPhase.CollisionTaskRegistry, Simulation.NarrowPhase.SweepTaskRegistry);
        VoxelCollisionTasks.Track(Simulation);

        CollidableMaterials.Initialize(Simulation);
        ContactEvents.Initialize();

        Characters = new CharacterControllers(BufferPool);
        Characters.Initialize(Simulation);

        Dispatcher.OnMaxDegreeOfParallelismChanged += RefreshWorkerCount;
    }

    public void Dispose()
    {
        Dispatcher.OnMaxDegreeOfParallelismChanged -= RefreshWorkerCount;
        _threadDispatcher.Dispose();
        Characters.Dispose();
        BufferPool.Clear();
    }

    private void RefreshWorkerCount()
    {
        var targetThreadCount = ThreadCount > -1 ? ThreadCount : Dispatcher.MaxDegreeOfParallelism;
        ContactEvents.ResizeWorkerCount(targetThreadCount);
        _threadDispatcher.Dispose();
        _threadDispatcher = new DispatcherWrapper(targetThreadCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public CollidableComponent GetComponent(CollidableReference collidable)
    {
        return collidable.Mobility == CollidableMobility.Static ? GetComponent(collidable.StaticHandle) : GetComponent(collidable.BodyHandle);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public BodyComponent GetComponent(BodyHandle handle)
    {
        var body = Bodies[handle.Value];
        Debug.Assert(body is not null, "Handle is invalid, Bepu's array indexing strategy might have changed under us");
        return body;
    }

    public StaticComponent GetComponent(StaticHandle handle)
    {
        var statics = Statics[handle.Value];
        Debug.Assert(statics is not null, "Handle is invalid, Bepu's array indexing strategy might have changed under us");
        return statics;
    }

    /// <summary>
    /// Yields execution until right before the next physics tick
    /// </summary>
    /// <returns>Task that will resume next tick.</returns>
    public TickAwaiter NextUpdate()
    {
        if (Scheduler.CurrentMicroThread is null || SynchronizationContext.Current is null)
            throw new Exception($"{nameof(NextUpdate)} cannot be called out of the micro-thread context.");
        return new TickAwaiter(_preTickRunner, Scheduler.CurrentMicroThread, SynchronizationContext.Current);
    }

    /// <summary>
    /// Yields execution until right after the next physics tick
    /// </summary>
    /// <returns>Task that will resume next tick.</returns>
    public TickAwaiter AfterUpdate()
    {
        if (Scheduler.CurrentMicroThread is null || SynchronizationContext.Current is null)
            throw new Exception($"{nameof(AfterUpdate)} cannot be called out of the micro-thread context.");
        return new TickAwaiter(_postTickRunner, Scheduler.CurrentMicroThread, SynchronizationContext.Current);
    }

    /// <summary>
    /// Whether a physics test with <paramref name="mask"/> against <paramref name="collidable"/> should be performed or entirely ignored
    /// </summary>
    /// <returns>True when it should be performed, false when it should be ignored</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ShouldPerformPhysicsTest(CollisionMask mask, CollidableReference collidable)
    {
        var component = GetComponent(collidable);
        return mask.IsSet(component.CollisionLayer);
    }

    /// <summary>
    /// Finds the closest intersection between this ray and shapes in the simulation.
    /// </summary>
    /// <param name="origin">The start position for this ray</param>
    /// <param name="dir">The normalized direction the ray is facing</param>
    /// <param name="maxDistance">The maximum distance from the origin that hits will be collected</param>
    /// <param name="result">An intersection in the world when this method returns true, an undefined value when this method returns false</param>
    /// <param name="collisionMask">Which layer should be hit</param>
    /// <returns>True when the given ray intersects with a shape, false otherwise</returns>
    public bool RayCast(in Vector3 origin, in Vector3 dir, float maxDistance, out HitInfo result, CollisionMask collisionMask = CollisionMask.Everything)
    {
        var handler = new RayClosestHitHandler(this, collisionMask);
        Simulation.RayCast(origin, dir, maxDistance, BufferPool, ref handler);
        if (handler.HitInformation.HasValue)
        {
            result = handler.HitInformation.Value;
            return true;
        }

        result = default;
        return false;
    }

    /// <summary>
    /// Collect intersections between the given ray and shapes in this simulation.
    /// </summary>
    /// <remarks>
    /// When there are more hits than <paramref name="buffer"/> can accomodate, returns only the closest hits.<br/>
    /// There are no guarantees as to the order hits are returned in.
    /// </remarks>
    /// <param name="origin">The start position for this ray</param>
    /// <param name="dir">The normalized direction the ray is facing</param>
    /// <param name="maxDistance">The maximum distance from the origin that hits will be collected</param>
    /// <param name="buffer">
    /// A temporary buffer which is used as a backing array to write to, its length defines the maximum amount of info you want to read.
    /// It is used by the returned enumerator as its backing array from which you read
    /// </param>
    /// <param name="collisionMask">Which layer should be hit</param>
    public unsafe ConversionEnum<ManagedConverter, HitInfoStack, HitInfo> RayCastPenetrating(in Vector3 origin, in Vector3 dir, float maxDistance, Span<HitInfoStack> buffer, CollisionMask collisionMask = CollisionMask.Everything)
    {
        fixed (HitInfoStack* ptr = &buffer[0])
        {
            var handler = new RayHitsStackHandler(ptr, buffer.Length, this, collisionMask);
            Simulation.RayCast(origin, dir, maxDistance, BufferPool, ref handler);
            return new (buffer[..handler.Head], new ManagedConverter(this));
        }
    }

    /// <summary>
    /// Collect intersections between the given ray and shapes in this simulation. Hits are NOT sorted.
    /// </summary>
    /// <remarks> There are no guarantees as to the order hits are returned in. </remarks>
    /// <param name="origin">The start position for this ray</param>
    /// <param name="dir">The normalized direction the ray is facing</param>
    /// <param name="maxDistance">The maximum distance from the origin that hits will be collected</param>
    /// <param name="collection">The collection used to store hits into, the collection is not cleared before usage, hits are appended to it</param>
    /// <param name="collisionMask">Which layer should be hit</param>
    public void RayCastPenetrating(in Vector3 origin, in Vector3 dir, float maxDistance, ICollection<HitInfo> collection, CollisionMask collisionMask = CollisionMask.Everything)
    {
        var handler = new RayHitsCollectionHandler(this, collection, collisionMask);
        Simulation.RayCast(origin, dir, maxDistance, BufferPool, ref handler);
    }

    /// <summary>
    /// Finds the closest contact between <paramref name="shape"/> and other shapes in the simulation when thrown in <paramref name="velocity"/> direction.
    /// </summary>
    /// <param name="shape">The shape thrown at the scene</param>
    /// <param name="pose">Initial position for the shape</param>
    /// <param name="velocity">Velocity used to throw the shape</param>
    /// <param name="maxDistance">The maximum distance, or amount of time along the path of the <paramref name="velocity"/></param>
    /// <param name="result">The resulting contact when this method returns true, an undefined value when this method returns false</param>
    /// <param name="collisionMask">Which layer should be hit</param>
    /// <typeparam name="TShape"></typeparam>
    /// <returns>True when the given ray intersects with a shape, false otherwise</returns>
    public bool SweepCast<TShape>(in TShape shape, in SRigidPose pose, in SBodyVelocity velocity, float maxDistance, out HitInfo result, CollisionMask collisionMask = CollisionMask.Everything) where TShape : unmanaged, IConvexShape //== collider "RayCast"
    {
        var handler = new RayClosestHitHandler(this, collisionMask);
        Simulation.Sweep(shape, pose.ToBepu(), velocity.ToBepu(), maxDistance, BufferPool, ref handler);
        if (handler.HitInformation.HasValue)
        {
            result = handler.HitInformation.Value;
            return true;
        }

        result = default;
        return false;
    }

    /// <summary>
    /// Finds contacts between <paramref name="shape"/> and other shapes in the simulation when thrown in <paramref name="velocity"/> direction.
    /// </summary>
    /// <remarks>
    /// When there are more hits than <paramref name="buffer"/> can accomodate, returns only the closest hits <br/>
    /// There are no guarantees as to the order hits are returned in.
    /// </remarks>
    /// <param name="shape">The shape thrown at the scene</param>
    /// <param name="pose">Initial position for the shape</param>
    /// <param name="velocity">Velocity used to throw the shape</param>
    /// <param name="maxDistance">The maximum distance, or amount of time along the path of the <paramref name="velocity"/></param>
    /// <param name="buffer">
    /// A temporary buffer which is used as a backing array to write to, its length defines the maximum amount of info you want to read.
    /// It is used by the returned enumerator as its backing array from which you read
    /// </param>
    /// <param name="collisionMask">Which layer should be hit</param>
    /// <typeparam name="TShape"></typeparam>
    public unsafe ConversionEnum<ManagedConverter, HitInfoStack, HitInfo> SweepCastPenetrating<TShape>(in TShape shape, in SRigidPose pose, in SBodyVelocity velocity, float maxDistance, Span<HitInfoStack> buffer, CollisionMask collisionMask = CollisionMask.Everything) where TShape : unmanaged, IConvexShape //== collider "RayCast"
    {
        fixed (HitInfoStack* ptr = &buffer[0])
        {
            var handler = new RayHitsStackHandler(ptr, buffer.Length, this, collisionMask);
            Simulation.Sweep(shape, pose.ToBepu(), velocity.ToBepu(), maxDistance, BufferPool, ref handler);
            return new (buffer[..handler.Head], new(this));
        }
    }

    /// <summary>
    /// Finds contacts between <paramref name="shape"/> and other shapes in the simulation when thrown in <paramref name="velocity"/> direction.
    /// </summary>
    /// <remarks> There are no guarantees as to the order hits are returned in. </remarks>
    /// <param name="shape">The shape thrown at the scene</param>
    /// <param name="pose">Initial position for the shape</param>
    /// <param name="velocity">Velocity used to throw the shape</param>
    /// <param name="maxDistance">The maximum distance, or amount of time along the path of the <paramref name="velocity"/></param>
    /// <param name="collection">The collection used to store hits into, the collection is not cleared before usage, hits are appended to it</param>
    /// <param name="collisionMask">Which layer should be hit</param>
    /// <typeparam name="TShape"></typeparam>
    /// <returns>True when the given ray intersects with a shape, false otherwise</returns>
    public void SweepCastPenetrating<TShape>(in TShape shape, in SRigidPose pose, in SBodyVelocity velocity, float maxDistance, ICollection<HitInfo> collection, CollisionMask collisionMask = CollisionMask.Everything) where TShape : unmanaged, IConvexShape //== collider "RayCast"
    {
        var handler = new RayHitsCollectionHandler(this, collection, collisionMask);
        Simulation.Sweep(shape, pose.ToBepu(), velocity.ToBepu(), maxDistance, BufferPool, ref handler);
    }

    /// <summary>
    /// Appends any physics object into <paramref name="collection"/> if it was found to be overlapping with <paramref name="shape"/>
    /// </summary>
    /// <remarks>The collection is not cleared before appending items into it</remarks>
    /// <param name="shape">The shape used to test for overlap</param>
    /// <param name="pose">Position the shape is on for this test</param>
    /// <param name="collection">The collection used to store overlapped shapes into. Note that the collection is not cleared before items are added to it</param>
    /// <param name="collisionMask">Which layer should be hit</param>
    public void Overlap<TShape>(in TShape shape, in SRigidPose pose, ICollection<OverlapInfo> collection, CollisionMask collisionMask = CollisionMask.Everything) where TShape : unmanaged, IConvexShape
    {
        var collector = new CollectionCollector(collection);
        OverlapInner(shape, pose, collisionMask, ref collector);
    }

    /// <summary>
    /// Enumerates any physics object found to be overlapping with <paramref name="shape"/>
    /// </summary>
    /// <typeparam name="TShape">A bepu <see cref="IConvexShape"/> representing the shape that will be used when testing for overlap</typeparam>
    /// <param name="shape">The shape used to test for overlap</param>
    /// <param name="pose">Position the shape is on for this test</param>
    /// <param name="buffer">
    /// A temporary buffer which is used as a backing array to write to, its length defines the maximum amount of info you want to read.
    /// It is used by the returned enumerator as its backing array from which you read
    /// </param>
    /// <param name="collisionMask">Which layer should be hit</param>
    public ConversionEnum<ManagedConverter, CollidableStack, CollidableComponent> Overlap<TShape>(in TShape shape, in SRigidPose pose, Span<CollidableStack> buffer, CollisionMask collisionMask = CollisionMask.Everything) where TShape : unmanaged, IConvexShape
    {
        unsafe
        {
            fixed (CollidableStack* ptr = buffer)
            {
                var collector = new SpanCollidableCollector(ptr, buffer.Length, this);
                OverlapInner(shape, pose, collisionMask, ref collector);
                buffer = buffer[..collector.Head]; // Only include data that has been written to
            }

            return new(buffer, new(this));
        }
    }

    /// <summary>
    /// Enumerates all overlap info for any shape and sub-shapes found to be overlapping with <paramref name="shape"/>
    /// </summary>
    /// <remarks> Multiple info may come from the same <see cref="CollidableComponent"/> when it is a compound shape </remarks>
    /// <typeparam name="TShape">A bepu <see cref="IConvexShape"/> representing the shape that will be used when testing for overlap</typeparam>
    /// <param name="shape">The shape used to test for overlap</param>
    /// <param name="pose">Position the shape is on for this test</param>
    /// <param name="buffer">
    /// A temporary buffer which is used as a backing array to write to, its length defines the maximum amount of info you want to read.
    /// It is used by the returned enumerator as its backing array from which you read
    /// </param>
    /// <param name="collisionMask">Which layer should be hit</param>
    public ConversionEnum<ManagedConverter, OverlapInfoStack, OverlapInfo> OverlapInfo<TShape>(in TShape shape, in SRigidPose pose, Span<OverlapInfoStack> buffer, CollisionMask collisionMask = CollisionMask.Everything) where TShape : unmanaged, IConvexShape
    {
        unsafe
        {
            fixed (OverlapInfoStack* ptr = buffer)
            {
                var collector = new SpanManifoldCollector(ptr, buffer.Length, this);
                OverlapInner(shape, pose, collisionMask, ref collector);
                buffer = buffer[..collector.Head]; // Only include data that has been written to
            }

            return new(buffer, new(this));
        }
    }

    /// <summary>
    /// Called by the BroadPhase.GetOverlaps to collect all encountered collidables.
    /// </summary>
    private struct BroadPhaseOverlapEnumerator : IBreakableForEach<CollidableReference>
    {
        public QuickList<CollidableReference> References;
        //The enumerator never gets stored into unmanaged memory, so it's safe to include a reference type instance.
        public BufferPool Pool;
        public bool LoopBody(CollidableReference reference)
        {
            References.Allocate(Pool) = reference;
            //If you wanted to do any top-level filtering, this would be a good spot for it.
            //The CollidableReference tells you whether it's a body or a static object and the associated handle. You can look up metadata with that.
            return true;
        }
    }

    /// <summary>
    /// Provides callbacks for filtering and data collection to the CollisionBatcher we'll be using to test query shapes against the detected environment.
    /// </summary>
    private struct BatcherCallbacks<T> : ICollisionCallbacks where T : IOverlapCollector
    {
        public required CollisionMask CollisionMask;
        public required QuickList<CollidableReference> References;
        public required CollidableProperty<MaterialProperties> CollidableMaterials;
        public required T Collector;
        public required BepuSimulation Simulation;

        //These callbacks provide filtering and reporting for pairs being processed by the collision batcher.
        //"Pair id" refers to the identifier given to the pair when it was added to the batcher.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool AllowCollisionTesting(int pairId, int childA, int childB)
        {
            if (Collector.Full)
                return false;

            var matA = CollidableMaterials[References[pairId]];
            return CollisionMask.IsSet(matA.Layer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void OnChildPairCompleted(int pairId, int childA, int childB, ref ConvexContactManifold manifold)
        {
            //If you need to do any processing on a child manifold before it goes back to a nonconvex processing pass, this is the place to do it.
            //Convex-convex pairs won't invoke this function at all.
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void OnPairCompleted<TManifold>(int pairId, ref TManifold manifold) where TManifold : unmanaged, IContactManifold<TManifold>
        {
            Collector.OnPairCompleted(Simulation, References[pairId], ref manifold);
        }
    }

    private unsafe void OverlapInner<TShape, TCollector>(in TShape shape, in SRigidPose pose, CollisionMask collisionMask, ref TCollector collector) where TShape : unmanaged, IConvexShape where TCollector : IOverlapCollector
    {
        fixed (TShape* queryShapeData = &shape)
        {
            var queryShapeSize = Unsafe.SizeOf<TShape>();
            var bepuPose = pose.ToBepu();
            queryShapeData->ComputeBounds(bepuPose.Orientation, out var boundingBoxMin, out var boundingBoxMax);
            boundingBoxMin += bepuPose.Position;
            boundingBoxMax += bepuPose.Position;
            var broadPhaseEnumerator = new BroadPhaseOverlapEnumerator
            {
                Pool = BufferPool,
                References = new QuickList<CollidableReference>(16, BufferPool)
            };

            try
            {
                Simulation.BroadPhase.GetOverlaps(boundingBoxMin, boundingBoxMax, BufferPool, ref broadPhaseEnumerator);

                var batcherCallbacks = new BatcherCallbacks<TCollector>
                {
                    CollisionMask = collisionMask,
                    References = broadPhaseEnumerator.References,
                    CollidableMaterials = CollidableMaterials,
                    Collector = collector,
                    Simulation = this
                };
                var batcher = new CollisionBatcher<BatcherCallbacks<TCollector>>(BufferPool, Simulation.Shapes, Simulation.NarrowPhase.CollisionTaskRegistry, 0, batcherCallbacks);

                int i = 0;
                foreach (CollidableReference reference in broadPhaseEnumerator.References)
                {
                    BRigidPose poseOther;
                    TypedIndex shapeIndexOther;
                    //Collidables can be associated with either bodies or statics. We have to look in a different place depending on which it is.
                    if (reference.Mobility == CollidableMobility.Static)
                    {
                        var collidable = Simulation.Statics[reference.StaticHandle];
                        poseOther = collidable.Pose;
                        shapeIndexOther = collidable.Shape;
                    }
                    else
                    {
                        var bodyReference = Simulation.Bodies[reference.BodyHandle];
                        poseOther = bodyReference.Pose;
                        shapeIndexOther = bodyReference.Collidable.Shape;
                    }

                    Simulation.Shapes[shapeIndexOther.Type].GetShapeData(shapeIndexOther.Index, out var shapeData, out _);
                    //In this path, we assume that the incoming shape data is ephemeral. The collision batcher may last longer than the data pointer.
                    //To avoid undefined access, we cache the query data into the collision batcher and use a pointer to the cache instead.
                    batcher.CacheShapeB(shapeIndexOther.Type, TShape.TypeId, queryShapeData, queryShapeSize, out var cachedQueryShapeData);
                    batcher.AddDirectly(shapeIndexOther.Type, TShape.TypeId, shapeData, cachedQueryShapeData,
                        //Because we're using this as a boolean query, we use a speculative margin of 0. Don't care about negative depths.
                        bepuPose.Position - poseOther.Position, poseOther.Orientation, bepuPose.Orientation, 0, new PairContinuation(i));
                    i++;
                }

                //While the collision batcher may flush batches here and there when a new test is added if it fills a batch,
                //it's likely that there remain leftover pairs that didn't fill up a batch completely. Force a complete flush.
                //Note that this also returns all resources used by the batcher to the BufferPool.
                batcher.Flush();
                collector = batcher.Callbacks.Collector;
            }
            finally
            {
                broadPhaseEnumerator.References.Dispose(BufferPool);
            }
        }
    }

    /// <summary>
    /// Reset the SoftStart to SoftStartDuration.
    /// </summary>
    public void ResetSoftStart()
    {
        _softStartScheduled = true;
    }

    internal void Update(TimeSpan elapsed)
    {
        if (!Enabled)
            return;

        // TimeSpan multiplication is lossy, skipping mult when we can
        // ReSharper disable once CompareOfFloatsByEqualityOperator
        _remainingUpdateTime += TimeScale == 1f ? elapsed : elapsed * TimeScale;
        // ReSharper disable once PossibleLossOfFraction
        var closestMaximumTimespan = (MaximumTimeSpanToProcess.Ticks / FixedTimeStep.Ticks) * FixedTimeStep;
        if (_remainingUpdateTime > closestMaximumTimespan && DropPostponedTicks)
        {
            // If we have to drop, let's drop whole ticks, that way time diverging between game and physics is still predictable
            var timeUntilNextTick = TimeSpan.FromTicks(_remainingUpdateTime.Ticks % FixedTimeStep.Ticks);
            _remainingUpdateTime = closestMaximumTimespan == TimeSpan.Zero ? TimeSpan.Zero : closestMaximumTimespan + timeUntilNextTick;
        }

        for (TimeSpan processed = TimeSpan.Zero;
             _remainingUpdateTime >= FixedTimeStep && processed < closestMaximumTimespan;
             _remainingUpdateTime -= FixedTimeStep, processed += FixedTimeStep)
        {
            float simTimeStepInSec = (float)FixedTimeStep.TotalSeconds;

            _preTickRunner.Run();

            Elider.SimulationUpdate(_simulationUpdateComponents, this, simTimeStepInSec);

            Dispatcher.ForBatched(Bodies.Count, new UpdatePreviousVelocities { Bodies = Bodies });

            // Right before the step: until then the impulses are read with the count the last tick ran with
            if (_softStartScheduled)
            {
                _softStartScheduled = false;
                if (SoftStartDuration > TimeSpan.Zero)
                    _softStartRemainingDuration = SoftStartDuration;
            }

            if (_softStartRemainingDuration > TimeSpan.Zero)
            {
                _softStartActive = true;
                _softStartRemainingDuration -= FixedTimeStep;
                Simulation.Solver.SubstepCount = _solverSubStep * SoftStartSubstepFactor;
            }
            else if (_softStartActive)
            {
                _softStartActive = false;
                Simulation.Solver.SubstepCount = _solverSubStep;
            }

            Simulation.Timestep(simTimeStepInSec, _threadDispatcher); //perform physic simulation using SimulationFixedStep
            ContactEvents.Flush(); //Fire event handler stuff.

            SyncActiveTransformsWithPhysics();

            Elider.AfterSimulationUpdate(_simulationUpdateComponents, this, simTimeStepInSec);

            _postTickRunner.Run();

            foreach (var body in _interpolatedBodies)
            {
                body.PreviousPose = body.CurrentPose;

                Debug.Assert(body.BodyReference.HasValue);

                body.CurrentPose = body.BodyReference.Value.Pose;
            }

            TrackSleep();
        }

        InterpolateTransforms();
    }

    /// <summary>
    /// Finds the bodies that woke and those that fell asleep in the tick that just ended, and raises <see cref="BodiesWoke"/> and <see cref="BodiesFellAsleep"/>.
    /// </summary>
    private void TrackSleep()
    {
        _woke.Clear();
        _fellAsleep.Clear();

        ref var active = ref Simulation.Bodies.ActiveSet;
        for (int i = 0; i < active.Count; i++)
        {
            if (Bodies[active.IndexToHandle[i].Value] is not BodyComponent body)
                continue;

            if (body.AwakeIndex < 0)
            {
                TrackAwake(body);
                _woke.Add(body);
            }
        }

        for (int i = _awakeBodies.Count - 1; i >= 0; i--) // In reverse as bodies are swapped out of the list
        {
            var body = _awakeBodies[i];
            if (body.Awake)
                continue;

            UntrackAwake(body);
            _fellAsleep.Add(body);
        }

        if (_woke.Count > 0)
        {
            BodiesWoke?.Invoke(this, _woke);
            // A handler may have detached some of these bodies, or attached them again
            _fellAsleep.RemoveAll(body => body.Simulation != this || body.AwakeIndex >= 0);
        }

        if (_fellAsleep.Count > 0)
            BodiesFellAsleep?.Invoke(this, _fellAsleep);

        // Do not keep bodies that are detached later alive
        _woke.Clear();
        _fellAsleep.Clear();
    }

    internal void TrackAwake(BodyComponent body)
    {
        body.AwakeIndex = _awakeBodies.Count;
        _awakeBodies.Add(body);
    }

    internal void UntrackAwake(BodyComponent body)
    {
        if (body.AwakeIndex < 0)
            return;

        var last = _awakeBodies[^1];
        _awakeBodies[body.AwakeIndex] = last;
        last.AwakeIndex = body.AwakeIndex;
        _awakeBodies.RemoveAt(_awakeBodies.Count - 1);
        body.AwakeIndex = -1;
    }

    private void SyncActiveTransformsWithPhysics()
    {
        var job = new SyncTransformsJob(Simulation.Bodies, this);
        if (ParallelUpdate)
        {
            Dispatcher.ForBatched(Simulation.Bodies.ActiveSet.Count, job);
        }
        else
        {
            job.Process(0, Simulation.Bodies.ActiveSet.Count);
        }
    }

    private void InterpolateTransforms()
    {
        // Find the interpolation factor, a value [0,1] which represents the ratio of the current time relative to the previous and the next physics step,
        // a value of 0.5 means that we're halfway to the next physics update, just have to wait for the same amount of time.
        var interpolationFactor = (float)(_remainingUpdateTime.TotalSeconds / FixedTimeStep.TotalSeconds);
        interpolationFactor = MathF.Min(interpolationFactor, 1f);
        var job = new InterpolateTransformsJob(interpolationFactor, _interpolatedBodies);
        if (ParallelUpdate)
        {
            Dispatcher.ForBatched(_interpolatedBodies.Count, job);
        }
        else
        {
            job.Process(0, _interpolatedBodies.Count);
        }
    }

    internal void Register(ISimulationUpdate simulationUpdateComponent)
    {
        Elider.AddToHandlers(simulationUpdateComponent, _simulationUpdateComponents);
    }

    internal bool Unregister(ISimulationUpdate simulationUpdateComponent)
    {
        return Elider.RemoveFromHandlers(simulationUpdateComponent, _simulationUpdateComponents);
    }

    internal void RegisterInterpolated(BodyComponent body)
    {
        _interpolatedBodies.Add(body);

        Debug.Assert(body.BodyReference.HasValue);

        body.PreviousPose = body.CurrentPose = body.BodyReference.Value.Pose;
    }

    internal void UnregisterInterpolated(BodyComponent body)
    {
        _interpolatedBodies.Remove(body);
    }

    private readonly struct InterpolateTransformsJob(float interpolationFactor, List<BodyComponent> bodies) : Dispatcher.IBatchJob
    {
        public void Process(int start, int endExclusive)
        {
            for (int i = start; i < endExclusive; i++)
            {
                InterpolateBody(bodies[i], interpolationFactor);
            }
        }

        private static void InterpolateBody(BodyComponent body, float interpolationFactor)
        {
            // Have to go through our parents to make sure they're up-to-date since we're reading from the parent's world matrix
            // This means that we're potentially updating bodies that are not part of the active set but checking that may be more costly than just doing the thing
            for (var parent = body.Parent; parent != null; parent = parent.Parent)
            {
                if (parent.InterpolationMode != InterpolationMode.None)
                {
                    InterpolateBody(parent, interpolationFactor); // This one will take care of his parents too.
                    // This can be slower than expected when we have multiple collidables as parents recursively since we would recompute the topmost collidable n times, the second topmost n-1 etc.
                    // It's not that likely but should still be documented as suboptimal somewhere
                    parent.Entity.Transform.UpdateWorldMatrix();
                    break;
                }
            }

            if (body.InterpolationMode == InterpolationMode.Extrapolated)
                interpolationFactor += 1f;

            var interpolatedPosition = System.Numerics.Vector3.Lerp(body.PreviousPose.Position, body.CurrentPose.Position, interpolationFactor);
            // We may be able to get away with just a Lerp instead of Slerp, not sure if it needs to be normalized though at which point it may not be that much faster
            var interpolatedRotation = System.Numerics.Quaternion.Slerp(body.PreviousPose.Orientation, body.CurrentPose.Orientation, interpolationFactor);

            body.UpdateTransformationComponent(interpolatedPosition, interpolatedRotation);
        }
    }

    private readonly struct SyncTransformsJob(Bodies bodies, BepuSimulation bepuSimulation) : Dispatcher.IBatchJob
    {
        public void Process(int start, int endExclusive)
        {
            for (int i = start; i < endExclusive; i++)
            {
                var bepuBody = bodies.GetBodyReference(bodies.ActiveSet.IndexToHandle[i]);
                var strideBody = bepuSimulation.GetComponent(bepuBody);
                SyncTransformsWithPhysics(bepuBody, strideBody);
            }
        }

        private static void SyncTransformsWithPhysics(in BodyReference body, BodyComponent component)
        {
            if (component.Parent?.BodyReference is { } bRef)
            {
                // Have to go through our parents to make sure they're up to date since we're reading from the parent's world matrix
                // This means that we're potentially updating bodies that are not part of the active set but checking that may be more costly than just doing the thing
                SyncTransformsWithPhysics(bRef, component.Parent);
                // This can be slower than expected when we have multiple collidables as parents recursively since we would recompute the topmost collidable n times, the second topmost n-1 etc.
                // It's not that likely but should still be documented as suboptimal somewhere
                component.Parent.Entity.Transform.UpdateWorldMatrix();
            }

            var worldPos = body.Pose.Position;
            var worldRot = body.Pose.Orientation;

            component.UpdateTransformationComponent(worldPos, worldRot);
        }
    }

    /// <summary>
    /// Used to JIT specialized classes handling each type implementing <see cref="ISimulationUpdate"/> individually
    /// to elide and inline the virtual calls.
    /// </summary>
    internal abstract class Elider
    {
        protected abstract void Add(ISimulationUpdate obj);
        protected abstract bool Remove(ISimulationUpdate obj);
        protected abstract void SimulationUpdate(BepuSimulation sim, float deltaTime);
        protected abstract void AfterSimulationUpdate(BepuSimulation sim, float deltaTime);

        public static void AddToHandlers(ISimulationUpdate item, Dictionary<Type, Elider> handlers)
        {
            var concreteType = item.GetType();
            if (handlers.TryGetValue(concreteType, out var batcher) == false)
            {
                var gen = typeof(Handler<>).MakeGenericType(concreteType); // Create one specific Handler<> for this concrete type
                batcher = (Elider)Activator.CreateInstance(gen)!; // Create an instance of this specialized type to pass our items to it
                handlers.Add(concreteType, batcher);
            }
            batcher.Add(item);
        }

        public static bool RemoveFromHandlers(ISimulationUpdate item, Dictionary<Type, Elider> handlers)
        {
            return handlers.TryGetValue(item.GetType(), out var handler) && handler.Remove(item);
        }

        public static void SimulationUpdate(Dictionary<Type, Elider> handlers, BepuSimulation sim, float deltaTime)
        {
            foreach (var kvp in handlers)
                kvp.Value.SimulationUpdate(sim, deltaTime);
        }

        public static void AfterSimulationUpdate(Dictionary<Type, Elider> handlers, BepuSimulation sim, float deltaTime)
        {
            foreach (var kvp in handlers)
                kvp.Value.AfterSimulationUpdate(sim, deltaTime);
        }

        private sealed class Handler<T> : Elider where T : ISimulationUpdate // This class get specialized to a concrete type
        {
            private List<T> _abstraction = [];
            private int _processingIndex, _removedWhileProcessing;
            protected override void Add(ISimulationUpdate obj)
            {
                _abstraction.Add((T)obj);
            }

            protected override bool Remove(ISimulationUpdate obj)
            {
                int idx = _abstraction.IndexOf((T)obj);
                if (idx < 0)
                    return false;

                // If this occured as part of a SimulationUpdate,
                // ensure execution of said update continues from the right component
                if (idx <= _processingIndex)
                {
                    _removedWhileProcessing++;
                    _processingIndex--;
                }

                _abstraction.RemoveAt(idx);
                return true;
            }

            protected override void SimulationUpdate(BepuSimulation sim, float deltaTime)
            {
                _processingIndex = _removedWhileProcessing = 0;
                for (int i = 0; i < _abstraction.Count; i += 1 - _removedWhileProcessing, _removedWhileProcessing = 0, _processingIndex = i)
                    _abstraction[i].SimulationUpdate(sim, deltaTime);
            }

            protected override void AfterSimulationUpdate(BepuSimulation sim, float deltaTime)
            {
                _processingIndex = _removedWhileProcessing = 0;
                for (int i = 0; i < _abstraction.Count; i += 1 - _removedWhileProcessing, _removedWhileProcessing = 0, _processingIndex = i)
                    _abstraction[i].AfterSimulationUpdate(sim, deltaTime);
            }
        }
    }

    internal class AwaitRunner
    {
        private Lock _addLock = new();
        private List<(Action action, SynchronizationContext context)> _scheduled = new();
        private List<(Action action, SynchronizationContext context)> _processed = new();

        public void Add(Action action, SynchronizationContext context)
        {
            lock (_addLock)
            {
                _scheduled.Add((action, context));
            }
        }

        public void Run()
        {
            lock (_addLock)
            {
                (_processed, _scheduled) = (_scheduled, _processed);
            }

            foreach (var (action, context) in _processed)
            {
                var previousSyncContext = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(context);
                try
                {
                    action.Invoke();
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(previousSyncContext);
                }
            }

            _processed.Clear();
        }
    }

    /// <summary>
    /// Await this struct to continue during a physics tick
    /// </summary>
    public readonly struct TickAwaiter : INotifyCompletion
    {
        private readonly AwaitRunner _runner;
        private readonly MicroThread _microThread;
        private readonly SynchronizationContext _context;

        internal TickAwaiter(AwaitRunner runner, MicroThread microThread, SynchronizationContext context)
        {
            _runner = runner;
            _microThread = microThread;
            _context = context;
        }

        public bool IsCompleted
        {
            get
            {
                return _microThread.IsOver;
            }
        }

        public void OnCompleted(Action continuation) => _runner.Add(continuation, _context);

        public void GetResult() => _microThread.CancellationToken.ThrowIfCancellationRequested();

        public TickAwaiter GetAwaiter() => this;
    }

    private readonly struct UpdatePreviousVelocities : Dispatcher.IBatchJob
    {
        public required List<BodyComponent?> Bodies { get; init; }

        public void Process(int start, int endExclusive)
        {
            for (; start < endExclusive; start++)
            {
                var body = Bodies[start];
                if (body is not null)
                {
                    body.PreviousAngularVelocity = body.AngularVelocity;
                    body.PreviousLinearVelocity = body.LinearVelocity;
                }
            }
        }
    }

    /// <summary>
    /// Based on Bepu's <see cref="BepuUtilities.ThreadDispatcher"/>, does away with the orchestrator thread
    /// and relies on <see cref="Stride.Core.Threading.Dispatcher"/> for scheduling
    /// </summary>
    private unsafe class DispatcherWrapper : IThreadDispatcher, IDisposable
    {
        private readonly int _threadCount;
        /// <summary>
        /// Gets the number of threads to dispatch work on.
        /// </summary>
        public int ThreadCount => _threadCount;

        private volatile WorkerType _workerType;
        private volatile Action<int>? _managedWorker;
        private volatile delegate*<int, IThreadDispatcher, void> _unmanagedWorker;
        private volatile void* _unmanagedContext;
        private volatile object? _managedContext;

        private volatile bool _disposed;

        /// <inheritdoc/>
        public WorkerBufferPools WorkerPools { get; private set; }
        /// <inheritdoc/>
        public void* UnmanagedContext => _unmanagedContext;
        /// <inheritdoc/>
        public object? ManagedContext => _managedContext;

        /// <summary>
        /// Creates a new thread dispatcher with the given number of threads.
        /// </summary>
        /// <param name="threadCount">Number of threads to dispatch on each invocation.</param>
        /// <param name="threadPoolBlockAllocationSize">Size of memory blocks to allocate for thread pools.</param>
        public DispatcherWrapper(int threadCount, int threadPoolBlockAllocationSize = 16384)
        {
            if (threadCount <= 0)
                throw new ArgumentOutOfRangeException(nameof(threadCount), "Thread count must be positive.");
            _threadCount = threadCount;
            WorkerPools = new WorkerBufferPools(threadCount, threadPoolBlockAllocationSize);
        }

        private void DispatchThread(int workerIndex)
        {
            switch (_workerType)
            {
                case WorkerType.Managed: _managedWorker!(workerIndex); break;
                case WorkerType.Unmanaged: _unmanagedWorker(workerIndex, this); break;
            }
        }

        private void SignalThreads(int maximumWorkerCount)
        {
            int workersToSignal = maximumWorkerCount < _threadCount ? maximumWorkerCount : _threadCount;
            Dispatcher.ForBatched(workersToSignal, new Job(this));
        }

        /// <inheritdoc/>
        public void DispatchWorkers(delegate*<int, IThreadDispatcher, void> workerBody, int maximumWorkerCount = int.MaxValue, void* unmanagedContext = null, object? managedContext = null)
        {
            Debug.Assert(_managedWorker == null && _unmanagedWorker == null && _managedContext == null && _unmanagedContext == null);
            _unmanagedContext = unmanagedContext;
            _managedContext = managedContext;
            if (maximumWorkerCount > 1)
            {
                _workerType = WorkerType.Unmanaged;
                _unmanagedWorker = workerBody;
                SignalThreads(maximumWorkerCount);
                _unmanagedWorker = null;
            }
            else if (maximumWorkerCount == 1)
            {
                workerBody(0, this);
            }
            _unmanagedContext = null;
            _managedContext = null;
        }

        //While we *could* pass in the IThreadDispatcher for the managed side of things, it is typically best to just expect closures. Simplifies some stuff.
        //(The fact that we supply context at all is a bit of a shrug.)
        /// <inheritdoc/>
        public void DispatchWorkers(Action<int> workerBody, int maximumWorkerCount = int.MaxValue, void* unmanagedContext = null, object? managedContext = null)
        {
            Debug.Assert(_managedWorker == null && _unmanagedWorker == null && _managedContext == null && _unmanagedContext == null);
            _unmanagedContext = unmanagedContext;
            _managedContext = managedContext;
            if (maximumWorkerCount > 1)
            {
                _workerType = WorkerType.Managed;
                _managedWorker = workerBody;
                SignalThreads(maximumWorkerCount);
                _managedWorker = null;
            }
            else if (maximumWorkerCount == 1)
            {
                workerBody(0);
            }
            _unmanagedContext = null;
            _managedContext = null;
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                if (_managedContext is not null || _unmanagedContext is not null)
                    throw new InvalidOperationException("Cannot dispose while a job is in flight");

                _disposed = true;
                WorkerPools.Dispose();
            }
        }

        private enum WorkerType
        {
            Managed,
            Unmanaged,
        }

        private readonly struct Job(DispatcherWrapper wrapper) : Dispatcher.IBatchJob
        {
            public void Process(int start, int endExclusive)
            {
                for (int i = start; i < endExclusive; i++)
                    wrapper.DispatchThread(i);
            }
        }
    }
}
