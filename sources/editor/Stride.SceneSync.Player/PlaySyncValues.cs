using System;
using System.Collections.Generic;
using System.Linq;
using Stride.Core.Mathematics;
using Stride.Engine;

namespace Stride.GameStudio.Preview;

// Transform components and sprite components retain these IDs in the compiled native scene.
internal static class PlaySyncValues
{
    internal static IEnumerable<(string Key, EntityComponent Component)> AuthoredMembers(Entity entity)
    {
        foreach (var member in Members(entity)) yield return member;
        foreach (var component in entity.Components.OfType<ActivableEntityComponent>())
            yield return ($"{component.Id:N}/Enabled", component);
    }

    internal static IEnumerable<(string Key, EntityComponent Component)> Members(Entity entity)
    {
        var transform = entity.Transform;
        if (transform.UseTRS)
            foreach (var member in new[] { "Position", "Rotation", "Scale" })
                yield return ($"{transform.Id:N}/{member}", transform);
        foreach (var sprite in entity.Components.OfType<SpriteComponent>())
            yield return ($"{sprite.Id:N}/Tint", sprite);
    }

    internal static float[] Read(string key, EntityComponent component)
    {
        if (key.EndsWith("/Enabled")) return [((ActivableEntityComponent)component).Enabled ? 1 : 0];
        if (component is SpriteComponent sprite)
        {
            var c = sprite.Color;
            return [c.R, c.G, c.B, c.A];
        }
        var t = (TransformComponent)component;
        if (key.EndsWith("/Rotation", StringComparison.Ordinal))
        {
            var q = t.Rotation;
            return [q.X, q.Y, q.Z, q.W];
        }
        var v = key.EndsWith("/Scale", StringComparison.Ordinal) ? t.Scale : t.Position;
        return [v.X, v.Y, v.Z];
    }

    internal static bool Valid(string key, float[] v) =>
        v != null && ((key.EndsWith("/Enabled")) ? v is [0f or 1f] :
        v.Length == (key.EndsWith("/Tint") || key.EndsWith("/Rotation") ? 4 : 3)) &&
        v.All(float.IsFinite) && (!key.EndsWith("/Rotation") || Math.Abs(v.Sum(x => (double)x*x) - 1) < 0.002);

    internal static void Apply(string key, EntityComponent component, float[] v)
    {
        if (key.EndsWith("/Enabled")) ((ActivableEntityComponent)component).Enabled = v[0] == 1;
        else if (component is SpriteComponent sprite) sprite.Color = new(v[0], v[1], v[2], v[3]);
        else if (component is TransformComponent t)
        {
            if (key.EndsWith("/Position")) t.Position = new(v[0], v[1], v[2]);
            else if (key.EndsWith("/Scale")) t.Scale = new(v[0], v[1], v[2]);
            else t.Rotation = new(v[0], v[1], v[2], v[3]);
        }
    }
}
