using System.Collections.Concurrent;

namespace Equibles.UnitTests.Integrations;

// Keeps each caller's continuations pending until the test chooses to run them.
internal sealed class ManualTaskScheduler : TaskScheduler
{
    private readonly ConcurrentQueue<Task> _ready = new();

    public Task Start(Func<Task> work)
    {
        var task = new TaskFactory(this).StartNew(work).Unwrap();
        RunReady();
        return task;
    }

    public void RunReady()
    {
        // Await must capture this scheduler even when the test runner installs its own context.
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            while (_ready.TryDequeue(out var task))
                TryExecuteTask(task);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }
    }

    protected override IEnumerable<Task> GetScheduledTasks() => _ready.ToArray();

    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

    protected override void QueueTask(Task task) => _ready.Enqueue(task);
}
