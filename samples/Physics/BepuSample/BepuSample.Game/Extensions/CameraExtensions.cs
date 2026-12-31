using Stride.Core.Mathematics;
using Stride.Engine;
using System.Numerics;

namespace BepuSample.Game.Extensions;
public static class CameraExtensions
{
    public static Vector3 LogicDirectionToWorldDirection(this CameraComponent camera, Vector2 logicDirection, Vector3 upVector)
    {
        Matrix4x4.InvertSafe(camera.ViewMatrix, out var inverseView);

        var forward = Vector3.Cross(upVector, inverseView.Right);
        forward = Vector3.NormalizeSafe(forward);

        var right = Vector3.Cross(forward, upVector);
        var worldDirection = forward * logicDirection.Y + right * logicDirection.X;
        worldDirection = Vector3.NormalizeSafe(worldDirection);
        return worldDirection;
    }
}
