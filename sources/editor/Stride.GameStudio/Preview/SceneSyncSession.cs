using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Stride.Assets.Entities;
using Stride.Assets.Presentation.ViewModel;
using Stride.Core.Assets.Editor.ViewModel;
using Stride.Core.Assets.Quantum;
using Stride.Core.Mathematics;
using Stride.Core.Quantum;
using Stride.Engine;
using Stride.Core.Diagnostics;
using Stride.GameStudio.ViewModels;

namespace Stride.GameStudio.Preview;

internal sealed class SceneSyncSession : IDisposable
{
    private sealed record Field(EntityComponent Component, IMemberNode Node, object Draft, bool Overridden)
    {
        public float[] Displayed = [];
        public bool RestoreRegistered;
    }

    private readonly SessionViewModel session;
    private readonly PlayEditHistory history;
    private readonly PlayCommandGuard commands = new();
    private readonly Dictionary<string, Field> fields = new();
    private readonly CancellationTokenSource stopped = new();
    private readonly NamedPipeServerStream pipe;
    private readonly string runner;
    private Process? player;
    private bool disposed;

    public SceneSyncSession(GameStudioViewModel studio, SceneViewModel scene, string executable)
    {
        session = studio.Session;
        DirectoryInfo directory = new(Path.GetDirectoryName(executable)!);
        runner = Path.Combine(directory.FullName, $"Stride.SceneSync.{Guid.NewGuid():N}.dll");
        string pipeName = $"Stride.SceneSync.{Guid.NewGuid():N}";
        pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            var asset = (SceneAsset)scene.AssetItem.Asset;
            foreach (var design in asset.Hierarchy.Parts.Values)
            foreach (var (key, component) in PlaySyncValues.AuthoredMembers(design.Entity))
            {
                string name = key.EndsWith("/Tint") ? nameof(SpriteComponent.Color) : key[(key.IndexOf('/') + 1)..];
                var node = session.AssetNodeContainer.GetOrCreateNode(component)[name];
                fields.Add(key, new(component, node, node.Retrieve(), node is IAssetMemberNode member && member.IsContentOverridden())
                    { Displayed = PlaySyncValues.Read(key, component) });
            }
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Stride.SceneSync.Player.dll"), runner);
            string gameDll = Path.ChangeExtension(executable, ".dll");
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                WorkingDirectory = directory.FullName, UseShellExecute = false, CreateNoWindow = true
            };
            string url = scene.AssetItem.Location.ToString();
            if (url.StartsWith('/')) url = url[(url.IndexOf('/', 1) + 1)..];
            foreach (var arg in new[] { "exec", "--depsfile", Path.ChangeExtension(executable, ".deps.json"),
                "--runtimeconfig", Path.ChangeExtension(executable, ".runtimeconfig.json"), runner, gameDll, pipeName, url })
                start.ArgumentList.Add(arg);
            player = Process.Start(start) ?? throw new InvalidOperationException("Could not start the Scene Sync player.");
            history = new PlayEditHistory(session.UndoRedoService, session.ActionHistory);
            commands.Disable(session.SaveSessionCommand);
            commands.Disable(studio.NewSessionCommand);
            commands.Disable(studio.OpenSessionCommand);
            commands.Disable(studio.ReloadSessionCommand);
            session.IsSceneSyncPlaying = true;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal Process Player => player!;
    internal async Task RunAsync()
    {
        var token = stopped.Token;
        var exit = Player.WaitForExitAsync(token);
        var connection = pipe.WaitForConnectionAsync(token);
        if (await Task.WhenAny(exit, connection) == exit)
            throw new InvalidOperationException($"The game exited before Scene Sync connected (exit code {Player.ExitCode}).");
        await connection;
        using var reader = new StreamReader(pipe, leaveOpen: true);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        var pending = new Dictionary<string, float[]>();
        bool first = true;
        while (!token.IsCancellationRequested)
        {
            var edits = new Dictionary<string, float[]>();
            foreach (var (key, field) in fields)
            {
                var value = PlaySyncValues.Read(key, field.Component);
                if (first || !value.SequenceEqual(field.Displayed))
                {
                    edits[key] = field.Displayed = value;
                    pending.Remove(key);
                }
            }
            first = false;
            await writer.WriteLineAsync(JsonSerializer.Serialize(edits).AsMemory(), token);
            var line = await reader.ReadLineAsync(token);
            if (line == null) break;
            if (line.StartsWith('"')) throw new InvalidOperationException(JsonSerializer.Deserialize<string>(line));
            var updates = JsonSerializer.Deserialize<Dictionary<string, float[]>>(line);
            if (updates == null) break;
            foreach (var (key, value) in updates)
                pending[key] = value;
            if (Keyboard.FocusedElement is not TextBox)
            {
                foreach (var (key, value) in pending)
                {
                    if (!fields.TryGetValue(key, out var field) || !PlaySyncValues.Valid(key, value)) continue;
                    var current = PlaySyncValues.Read(key, field.Component);
                    if (!current.SequenceEqual(field.Displayed) || value.SequenceEqual(current)) continue;
                    object native = key.EndsWith("/Enabled") ? (object)(value[0] == 1) :
                        key.EndsWith("/Tint") ? new Color4(value[0], value[1], value[2], value[3]) :
                        key.EndsWith("/Rotation") ? new Quaternion(value[0], value[1], value[2], value[3]) :
                        new Vector3(value[0], value[1], value[2]);
                    history.UpdateFromRuntime(() => field.Node.Update(native), field.RestoreRegistered ? null : () =>
                    {
                        if (!Equals(field.Node.Retrieve(), field.Draft)) field.Node.Update(field.Draft);
                        if (field.Node is IAssetMemberNode { BaseNode: not null } member && member.IsContentOverridden() != field.Overridden)
                            member.OverrideContent(field.Overridden);
                    });
                    field.RestoreRegistered = true;
                    field.Displayed = value;
                }
                pending.Clear();
            }
            await Task.Delay(50, token);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        stopped.Cancel();
        pipe.Dispose();
        try { history?.Dispose(); }
        finally
        {
            session.IsSceneSyncPlaying = false;
            commands.Dispose();
            stopped.Dispose();
            _ = RetirePlayerAsync();
        }
    }

    private async Task RetirePlayerAsync()
    {
        try
        {
            if (player != null && !player.HasExited)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await player.WaitForExitAsync(timeout.Token); }
                catch (OperationCanceledException)
                {
                    if (!player.HasExited) player.Kill();
                    await player.WaitForExitAsync();
                }
            }
            File.Delete(runner);
        }
        catch (Exception ex)
        {
            Stride.Core.Diagnostics.GlobalLogger.GetLogger("Scene Sync").Warning($"Could not clean up the preview player: {ex.Message}");
        }
        finally { player?.Dispose(); }
    }
}
