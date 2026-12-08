using System.Threading.Channels;

namespace Envoy.ControlPlane.Cache;

internal class ResponseWatchRegistration<TResponse>(Lock gate, ChannelWriter<TResponse> responses, Action? release, bool streamWriter = false)
    : IDisposable, IAsyncDisposable where TResponse : IWatchResponse
{
    private CancellationTokenSource? cancellation;
    private Task<bool>? delivery;
    private Task? disposal;

    protected virtual void Release() => release?.Invoke();

    internal Task<bool> DeliverAsync(TResponse response, CancellationToken publication)
    {
        TaskCompletionSource<bool> completion;
        CancellationToken watchToken;
        lock (gate)
        {
            if (disposal is not null)
            {
                return Task.FromResult(false);
            }
            if (delivery is { IsCompleted: false })
            {
                return delivery;
            }
            // Only the built-in streams supply these channels, with synchronous continuations disabled.
            if (streamWriter)
            {
                if (publication.IsCancellationRequested)
                {
                    return Task.FromCanceled<bool>(publication);
                }
                if (responses.TryWrite(response))
                {
                    Release();
                    return Task.FromResult(true);
                }
            }
            watchToken = (cancellation ??= new CancellationTokenSource()).Token;
            completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            delivery = completion.Task;
        }
        // Register the in-flight write before calling the writer, which can synchronously reenter the cache.
        _ = WriteAsync(response, publication, watchToken, completion);
        return completion.Task;
    }

    private async Task WriteAsync(TResponse response, CancellationToken publication, CancellationToken watchToken,
        TaskCompletionSource<bool> completion)
    {
        try
        {
            if (!streamWriter || publication.CanBeCanceled)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(watchToken, publication);
                await responses.WriteAsync(response, linked.Token);
            }
            else
            {
                await responses.WriteAsync(response, watchToken);
            }
            lock (gate)
            {
                Release();
            }
            completion.SetResult(true);
        }
        catch (OperationCanceledException error)
        {
            lock (gate)
            {
                if (cancellation?.IsCancellationRequested == true || (streamWriter && disposal is not null))
                {
                    completion.SetResult(false);
                }
                else
                {
                    completion.SetCanceled(error.CancellationToken);
                }
            }
        }
        catch (Exception error)
        {
            completion.SetException(error);
            // Immediate deliveries have no awaiting publisher. Publication still receives its original failure.
            _ = completion.Task.Exception;
        }
    }

    public void Dispose()
    {
        TaskCompletionSource completion;
        Task? pending;
        CancellationTokenSource? source;
        lock (gate)
        {
            if (disposal is not null)
            {
                return;
            }
            pending = delivery;
            source = cancellation;
            if (source is null && pending is not { IsCompleted: false })
            {
                disposal = Task.CompletedTask;
                Release();
                return;
            }
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            disposal = completion.Task;
            Release();
        }
        _ = DisposeCoreAsync(source, pending, completion);
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return new ValueTask(Volatile.Read(ref disposal)!);
    }

    private static async Task DisposeCoreAsync(CancellationTokenSource? source, Task? pending, TaskCompletionSource completion)
    {
        Exception? failure = null;
        if (source is not null)
        {
            try
            {
                await source.CancelAsync();
            }
            catch (Exception error)
            {
                failure = error;
            }
        }
        if (pending is not null)
        {
            // The publisher owns the write result. Continue cleanup after a canceled or faulted delivery.
            await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        source?.Dispose();
        if (failure is not null)
        {
            completion.SetException(failure);
            _ = completion.Task.Exception;
        }
        else
        {
            completion.SetResult();
        }
    }
}
