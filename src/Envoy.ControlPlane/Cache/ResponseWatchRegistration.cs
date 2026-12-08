using System.Threading.Channels;

namespace Envoy.ControlPlane.Cache;

internal sealed class ResponseWatchRegistration<TResponse>(Lock gate, ChannelWriter<TResponse> responses, Action? release, bool streamWriter = false)
    : IDisposable, IAsyncDisposable where TResponse : IWatchResponse
{
    private CancellationTokenSource? cancellation = streamWriter ? null : new CancellationTokenSource();
    private Task<bool>? delivery;
    private Task? disposal;

    internal Task<bool> DeliverAsync(TResponse response, CancellationToken publication)
    {
        TaskCompletionSource<bool> completion;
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
            completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            delivery = completion.Task;
        }
        // Register the in-flight write before calling the writer, which can synchronously reenter the cache.
        _ = WriteAsync(response, publication, completion);
        return completion.Task;
    }

    private async Task WriteAsync(TResponse response, CancellationToken publication, TaskCompletionSource<bool> completion)
    {
        try
        {
            if (streamWriter)
            {
                if (Volatile.Read(ref disposal) is not null)
                {
                    completion.SetResult(false);
                    return;
                }
                publication.ThrowIfCancellationRequested();
            }
            if (!streamWriter || !responses.TryWrite(response))
            {
                CancellationToken watchToken;
                lock (gate)
                {
                    if (streamWriter && disposal is not null)
                    {
                        completion.SetResult(false);
                        return;
                    }
                    watchToken = (cancellation ??= new CancellationTokenSource()).Token;
                }

                if (!streamWriter || publication.CanBeCanceled)
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(watchToken, publication);
                    await responses.WriteAsync(response, linked.Token);
                }
                else
                {
                    await responses.WriteAsync(response, watchToken);
                }
            }
            lock (gate)
            {
                release?.Invoke();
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
                release?.Invoke();
                return;
            }
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            disposal = completion.Task;
            release?.Invoke();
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
