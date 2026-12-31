using System.Collections.Concurrent;

namespace Callum.Voice.Tests;

/// <summary>Stands in for Unity's main thread: runs posted callbacks one at a time, in order.</summary>
sealed class MainThread : SynchronizationContext, IDisposable
{
    readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

    public MainThread() => new Thread(Run) { IsBackground = true }.Start();

    void Run()
    {
        SetSynchronizationContext(this);
        foreach (var (callback, state) in _queue.GetConsumingEnumerable()) callback(state);
    }

    public override void Post(SendOrPostCallback d, object? state)
    {
        try { _queue.Add((d, state)); }
        catch (InvalidOperationException) { } // the test is over
    }

    /// <summary>Runs an async test body here, as a MonoBehaviour would run it.</summary>
    public Task Run(Func<Task> body)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(async _ =>
        {
            try { await body(); done.SetResult(); }
            catch (Exception ex) { done.SetException(ex); }
        }, null);
        return done.Task;
    }

    public void Run(Action body) => Run(() => { body(); return Task.CompletedTask; }).GetAwaiter().GetResult();

    public void Dispose() => _queue.CompleteAdding();
}
