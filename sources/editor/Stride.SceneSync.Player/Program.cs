using System.IO.Pipes;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Stride.Engine;
using Stride.Games;

namespace Stride.GameStudio.Preview;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 3) return 2;
        string gamePath = Path.GetFullPath(args[0]);
        using var pipe = new NamedPipeClientStream(".", args[1], PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        pipe.Connect(15000);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        var session = new PlayerConnection(reader, writer, args[2]);
        Game.GameStarted += session.GameStarted;
        try
        {
            var entry = AssemblyLoadContext.Default.LoadFromAssemblyPath(gamePath).EntryPoint
                ?? throw new InvalidOperationException("The selected project has no managed entry point.");
            var result = entry.Invoke(null, entry.GetParameters().Length == 0 ? null : [Array.Empty<string>()]);
            if (result is Task<int> taskWithCode) return taskWithCode.GetAwaiter().GetResult();
            if (result is Task task) task.GetAwaiter().GetResult();
            return result is int code ? code : 0;
        }
        catch (Exception ex)
        {
            var error = ex.GetBaseException().Message;
            Console.Error.WriteLine(error);
            try { writer.WriteLine(JsonSerializer.Serialize(error)); }
            catch (IOException) { }
            return 1;
        }
        finally { Game.GameStarted -= session.GameStarted; }
    }
}

internal sealed class PlayerConnection(StreamReader reader, StreamWriter writer, string sceneUrl)
{
    public void GameStarted(object? sender, EventArgs args)
    {
        if (sender is not Game game) return;
        if (!game.Content.Exists(sceneUrl))
            throw new InvalidOperationException($"The selected scene '{sceneUrl}' is absent from the game build.");
        game.SceneSystem.InitialSceneUrl = sceneUrl;
        game.SceneSystem.SplashScreenUrl = null;
        game.GameSystems.Add(new SyncSystem(game, reader, writer) { Enabled = true, UpdateOrder = -1000 });
    }
}

internal sealed class SyncSystem(Game game, StreamReader reader, StreamWriter writer) : GameSystemBase(game.Services)
{
    private Task<string?>? next;
    private Task write = Task.CompletedTask;
    private readonly Dictionary<string, float[]> reported = new();

    public override void Update(GameTime gameTime)
    {
        if (game.SceneSystem.SceneInstance?.RootScene is not { } scene) return;
        if (!write.IsCompleted) return;
        if (!write.IsCompletedSuccessfully) { game.Exit(); return; }
        next ??= reader.ReadLineAsync();
        if (!next.IsCompleted) return;
        if (!next.IsCompletedSuccessfully || next.Result == null) { game.Exit(); return; }
        var edits = JsonSerializer.Deserialize<Dictionary<string, float[]>>(next.Result);
        next = null;
        if (edits == null) { game.Exit(); return; }
        var changes = new Dictionary<string, float[]>();
        var seen = new HashSet<string>();
        foreach (var root in scene.Entities)
            Visit(root);
        foreach (var key in reported.Keys.Where(key => !seen.Contains(key)).ToArray())
        {
            changes[key] = [];
            reported.Remove(key);
        }
        write = writer.WriteLineAsync(JsonSerializer.Serialize(changes));

        void Visit(Entity entity)
        {
            foreach (var (key, component) in PlaySyncValues.AuthoredMembers(entity))
            {
                seen.Add(key);
                if (edits.TryGetValue(key, out var edit) && PlaySyncValues.Valid(key, edit))
                    PlaySyncValues.Apply(key, component, edit);
                var value = PlaySyncValues.Read(key, component);
                if (!reported.TryGetValue(key, out var last) || !last.SequenceEqual(value) || edits.ContainsKey(key))
                    reported[key] = changes[key] = value;
            }
            foreach (var child in entity.Transform.Children) Visit(child.Entity);
        }
    }
}
