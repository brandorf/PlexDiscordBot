namespace PlexDiscordBot;

internal sealed class AsyncPauseGate
{
    private readonly object _lock = new();
    private TaskCompletionSource? _resume;

    public void Reset()
    {
        lock (_lock)
        {
            _resume ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void Set()
    {
        lock (_lock)
        {
            _resume?.TrySetResult();
            _resume = null;
        }
    }

    public Task WaitAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _resume?.Task.WaitAsync(cancellationToken) ?? Task.CompletedTask;
        }
    }
}
