using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Stride.Core.BuildEngine;
using Stride.Core.Diagnostics;
using Stride.Core.IO;
using Stride.Core.Serialization.Contents;
using Stride.Core.Storage;

internal static class BuildStepCompletionChecks
{
    public class Context : DispatchProxy
    {
        private readonly LoggerResult log = new();
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
        {
            nameof(IExecuteContext.GetOutputObjectsGroups) => Array.Empty<IReadOnlyDictionary<ObjectUrl, OutputObject>>(),
            "get_Logger" => log,
            _ => throw new NotSupportedException(method?.Name)
        };
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RegisterResult")]
    private static extern void RegisterResult(BuildStep step, IExecuteContext context, ResultStatus status);

    internal static void Run()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "stride-build-completion", Guid.NewGuid().ToString("N")));
        var provider = (FileSystemProvider)VirtualFileSystem.ApplicationData;
        var previousBase = provider.GetAbsolutePath(string.Empty);
        var ownDatabase = Builder.ObjectDatabase == null;
        if (ownDatabase) Builder.OpenObjectDatabase(directory.FullName, "index");
        try
        {
            var context = DispatchProxy.Create<IExecuteContext, Context>();
            var steps = Enumerable.Range(0, 8192).Select(_ => new ListBuildStep()).ToArray();
            var waiters = new Task<BuildStep>[steps.Length];
            using var start = new Barrier(2);
            void MeetPublisher()
            {
                if (!start.SignalAndWait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("The build-completion check lost its publishing thread.");
            }
            var publisher = Task.Run(() =>
            {
                foreach (var step in steps)
                {
                    MeetPublisher();
                    RegisterResult(step, context, ResultStatus.NotTriggeredWasSuccessful);
                }
            });
            for (int i = 0; i < steps.Length; i++)
            {
                MeetPublisher();
                waiters[i] = steps[i].ExecutedAsync();
            }
            publisher.GetAwaiter().GetResult();
            for (int i = 0; i < steps.Length; i++)
                if (!waiters[i].IsCompletedSuccessfully || waiters[i].Result != steps[i])
                    throw new InvalidOperationException($"Published build step {i} left an outstanding waiter.");

            var parent = new ListBuildStep();
            int notifications = 0;
            EventHandler<BuildStepEventArgs> observer = (_, _) => notifications++;
            parent.StepProcessed += observer;
            var children = Task.WhenAll(parent.ExecutedAsync(), parent.ExecutedAsync());
            RegisterResult(parent, context, ResultStatus.Successful);
            var subscribers = (Delegate?)typeof(BuildStep).GetField(nameof(BuildStep.StepProcessed), BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(parent);
            if (!children.IsCompletedSuccessfully || !parent.ExecutedAsync().IsCompletedSuccessfully ||
                notifications != 1 || !Equals(subscribers, observer))
                throw new InvalidOperationException("Completion did not release only its own callbacks.");
            Console.WriteLine("PASS 8192 concurrent build completions, multiple waiters, early/late registration and subscriber cleanup.");
        }
        finally
        {
            if (ownDatabase)
            {
                Builder.CloseObjectDatabase();
                provider.ChangeBasePath(string.IsNullOrEmpty(previousBase) ? null : previousBase);
            }
            directory.Delete(recursive: true);
        }
    }
}
