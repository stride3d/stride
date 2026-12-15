using Stride.Engine;
using Stride.GameStudio.Preview;

internal static class SceneSyncFieldChecks
{
    internal static void Run()
    {
        var entity = new Entity();
        var sprite = new SpriteComponent();
        entity.Add(sprite);
        var fields = PlaySyncValues.AuthoredMembers(entity).ToDictionary(x => x.Key, x => x.Component);
        var values = new (EntityComponent Component, string Name, float[] Value)[]
        {
            (entity.Transform, "Position", [2, 3, 4]),
            (entity.Transform, "Scale", [1, 1.5f, 2]),
            (entity.Transform, "Rotation", [0, 1, 0, 0]),
            (sprite, "Tint", [0.1f, 0.25f, 1, 0.5f]),
            (sprite, "Enabled", [0]),
        };
        foreach (var (component, name, value) in values)
        {
            var key = $"{component.Id:N}/{name}";
            if (fields[key] != component || !PlaySyncValues.Valid(key, value))
                throw new Exception($"Missing or invalid field {name}.");
            PlaySyncValues.Apply(key, component, value);
            if (!PlaySyncValues.Read(key, component).SequenceEqual(value) ||
                PlaySyncValues.Valid(key, [float.NaN]) || PlaySyncValues.Valid(key, []))
                throw new Exception($"Sync round trip failed for {name}.");
        }
    }
}
