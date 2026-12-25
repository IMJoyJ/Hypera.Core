namespace Hypera.Plugins;

internal sealed class StorageQueue
{
    private Task _last = Task.CompletedTask;

    public Func<CancellationToken, Task> Enqueue(Func<CancellationToken, Task> work)
    {
        Task before = _last;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _last = before.IsCompleted ? done.Task : Task.WhenAll(before, done.Task);
        return async token =>
        {
            try
            {
                await before.WaitAsync(token).ConfigureAwait(false);
                await work(token).ConfigureAwait(false);
            }
            finally
            {
                done.SetResult();
            }
        };
    }
}
