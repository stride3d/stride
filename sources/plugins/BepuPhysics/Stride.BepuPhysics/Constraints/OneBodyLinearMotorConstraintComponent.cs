// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using BepuPhysics.Constraints;
using Stride.BepuPhysics.Systems;
using Stride.Core;
using Stride.Core.Mathematics;
using Stride.Engine;
using Stride.Engine.Design;
using System.Numerics;

namespace Stride.BepuPhysics.Constraints;

[DataContract]
[DefaultEntityComponentProcessor(typeof(ConstraintProcessor), ExecutionMode = ExecutionMode.Runtime)]
[ComponentCategory("Physics - Bepu Constraint")]
public sealed class OneBodyLinearMotorConstraintComponent : OneBodyConstraintComponent<OneBodyLinearMotor>, IMotor, IOneBody
{
    public OneBodyLinearMotorConstraintComponent() => BepuConstraint = new() { Settings = new MotorSettings(1000, 10) };

    internal override void CenterOfMassShifted(BodyComponent body, Vector3 shift)
    {
        if (ReferenceEquals(body, A))
            LocalOffset -= shift;
    }

    public Vector3 LocalOffset
    {
        get
        {
            return BepuConstraint.LocalOffset;
        }
        set
        {
            BepuConstraint.LocalOffset = value;
            TryUpdateDescription();
        }
    }

    public Vector3 TargetVelocity
    {
        get
        {
            return BepuConstraint.TargetVelocity;
        }
        set
        {
            BepuConstraint.TargetVelocity = value;
            TryUpdateDescription();
        }
    }

    /// <inheritdoc/>
    public float MotorDamping
    {
        get
        {
            return BepuConstraint.Settings.Damping;
        }
        set
        {
            BepuConstraint.Settings.Damping = value;
            TryUpdateDescription();
        }
    }

    /// <inheritdoc/>
    public float MotorMaximumForce
    {
        get
        {
            return BepuConstraint.Settings.MaximumForce;
        }
        set
        {
            BepuConstraint.Settings.MaximumForce = value;
            TryUpdateDescription();
        }
    }
}
