// Copyright 2020 Envoyproxy Authors. Licensed under Apache-2.0.
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Envoy.ControlPlane.Cache;
using Envoy.Service.Discovery.V3;

namespace Envoy.ControlPlane.Streams;

internal sealed partial class SotwSession(IConfigWatcher cache, ISotwCallbacks? callbacks, SotwOptions options,
    long streamId, CancellationToken shutdown)
{
    private readonly Dictionary<string, TypeWatch> watches = new(StringComparer.Ordinal);
    private AdsRequestBudget requestBudget = new(options.MaxAdsRequestBytes);
    private Envoy.Config.Core.V3.Node node = new();
    private IAsyncEnumerator<DiscoveryRequest>? input;
    private Task<bool>? receive;
    private long nonce;
    private int nextSelection;

    internal async Task RunAsync(IAsyncEnumerable<DiscoveryRequest> requests,
        Func<DiscoveryResponse, CancellationToken, ValueTask> send, string typeUrl, ResponseContext context)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, shutdown);
        var failures = new List<Exception>();
        try
        {
            InitializeOrderedResponses(typeUrl);
            input = requests.GetAsyncEnumerator(cancellation.Token);
            receive = ReceiveAsync(input);
            if (callbacks is not null)
            {
                await callbacks.OnStreamOpenAsync(context, streamId, typeUrl, cancellation.Token);
            }
            await ProcessAsync(send, typeUrl, cancellation.Token);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            failures.Add(error);
        }
        await CleanupAsync(cancellation, failures);
        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }
        if (failures.Count > 1)
        {
            throw new AggregateException(failures);
        }
    }

    private async Task ProcessAsync(Func<DiscoveryResponse, CancellationToken, ValueTask> send,
        string typeUrl, CancellationToken cancellationToken)
    {
        var candidates = new List<Task> { receive! };
        var pendingWatches = new List<TypeWatch>();
        while (!cancellationToken.IsCancellationRequested)
        {
            candidates[0] = receive!;
            if (candidates.Count > 1)
            {
                candidates.RemoveRange(1, candidates.Count - 1);
            }
            pendingWatches.Clear();
            if (orderedResponses is not null)
            {
                responseReady ??= orderedResponses.Reader.WaitToReadAsync(cancellationToken).AsTask();
                candidates.Add(responseReady);
            }
            else
            {
                foreach (var watch in watches.Values)
                {
                    if (watch.Pending is not null)
                    {
                        candidates.Add(watch.Pending);
                        pendingWatches.Add(watch);
                    }
                }
            }
            int selected = SelectReady(candidates);
            if (selected < 0)
            {
                // Each pending read observes session cancellation. Most streams wait on one watch.
                switch (candidates.Count)
                {
                    case 1:
                        await receive!;
                        break;
                    case 2:
                        await Task.WhenAny(candidates[0], candidates[1]);
                        break;
                    default:
                        await Task.WhenAny(candidates);
                        break;
                }
                selected = SelectReady(candidates);
            }
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            if (selected == 0)
            {
                if (!await receive!)
                {
                    return;
                }
                DiscoveryRequest request = input!.Current;
                // Hold at most one next request while a callback or send is awaited.
                receive = ReceiveAsync(input);
                await ProcessRequestAsync(request, typeUrl, send, cancellationToken);
            }
            else if (orderedResponses is not null)
            {
                var available = responseReady!;
                responseReady = null;
                if (!await available)
                {
                    throw new SotwProtocolException(SotwProtocolError.Unavailable, "resource channel closed");
                }
                if (orderedResponses.Reader.TryRead(out var response))
                {
                    if (response is null)
                    {
                        throw new SotwProtocolException(SotwProtocolError.Unavailable, "empty resource response");
                    }
                    await SendAsync(response, send, cancellationToken);
                }
            }
            else
            {
                var watch = pendingWatches[selected - 1];
                Task<bool> pending = watch.Pending!;
                if (pending.IsCanceled)
                {
                    throw new SotwProtocolException(SotwProtocolError.Unavailable, "resource watch failed");
                }
                if (!await pending || !watch.Responses!.Reader.TryRead(out var response))
                {
                    throw new SotwProtocolException(SotwProtocolError.Unavailable, "resource watch closed");
                }
                if (response is null)
                {
                    throw new SotwProtocolException(SotwProtocolError.Unavailable, "empty resource response");
                }
                await SendAsync(response, send, cancellationToken);
                watch.Pending = watch.Responses.Reader.WaitToReadAsync(cancellationToken).AsTask();
            }
        }
    }

    private int SelectReady(IReadOnlyList<Task> candidates)
    {
        // Resume after the previous selection so buffered input cannot starve ready watches.
        for (int offset = 0; offset < candidates.Count; offset++)
        {
            int index = (nextSelection + offset) % candidates.Count;
            if (candidates[index].IsCompleted)
            {
                nextSelection = (index + 1) % candidates.Count;
                return index;
            }
        }
        return -1;
    }

    private async ValueTask ProcessRequestAsync(DiscoveryRequest request, string typeUrl,
        Func<DiscoveryResponse, CancellationToken, ValueTask> send, CancellationToken cancellationToken)
    {
        if (request is null)
        {
            throw new SotwProtocolException(SotwProtocolError.Unavailable, "empty request");
        }
        if (request.Node is not null)
        {
            node = request.Node;
        }
        else
        {
            request.Node = node;
        }
        if (typeUrl.Length > 0)
        {
            request.TypeUrl = ResolveDedicatedType(request.TypeUrl, typeUrl);
        }
        else if (request.TypeUrl.Length == 0)
        {
            throw new SotwProtocolException(SotwProtocolError.InvalidArgument, "type URL is required for ADS");
        }
        string requestType = request.TypeUrl;
        if (callbacks is not null)
        {
            await callbacks.OnStreamRequestAsync(streamId, request, cancellationToken);
        }
        if (typeUrl.Length > 0)
        {
            // The callback can edit the request passed to the cache.
            request.TypeUrl = ResolveDedicatedType(request.TypeUrl, typeUrl);
        }
        else if (orderedResponses is null)
        {
            requestType = request.TypeUrl;
        }
        watches.TryGetValue(requestType, out var previous);
        if (previous is { Nonce.Length: > 0 } && request.ResponseNonce != previous.Nonce)
        {
            return;
        }
        long requestBytes = 0;
        // Ordered ADS retains the original dispatch key even if a hook rewrites the URL.
        if (typeUrl.Length == 0 && !requestBudget.TryReplace(previous?.RequestBytes ?? 0, request,
            out requestBytes, requestType == request.TypeUrl ? null : requestType))
        {
            throw new SotwProtocolException(SotwProtocolError.ResourceExhausted, "ADS request byte limit exceeded");
        }
        SotwSubscription subscription;
        TypeWatch? reusable = null;
        if (previous is not null)
        {
            if (cache is SnapshotCache or LinearCache && previous.Responses is not null)
            {
                reusable = previous;
            }
            await previous.CloseAsync(preserveChannel: reusable is not null);
            await DrainOtherResponsesAsync(requestType, send, cancellationToken);
            subscription = previous.Subscription;
            subscription.SetResourceSubscription(request.ResourceNames);
        }
        else
        {
            if (watches.Count >= options.MaxAdsResourceTypes)
            {
                throw new SotwProtocolException(SotwProtocolError.ResourceExhausted, "ADS resource type limit exceeded");
            }
            subscription = new SotwSubscription(request.ResourceNames, options.IsLegacyWildcardActive(requestType));
        }
        var individual = orderedResponses is null ? reusable?.Responses ?? CreateResponseChannel(1) : null;
        if (reusable is not null && individual!.Reader.TryRead(out _))
        {
            // Closing a superseded watch discards its response, including its ready signal.
            reusable.Pending = null;
        }
        var writer = (orderedResponses ?? individual!).Writer;
        var registration = cache switch
        {
            SnapshotCache snapshot => snapshot.CreateWatch(request, subscription, writer, streamWriter: true),
            LinearCache linear => linear.CreateWatch(request, subscription, writer, streamWriter: true),
            _ => cache.CreateWatch(request, subscription, writer),
        } ?? throw new SotwProtocolException(SotwProtocolError.Unavailable, "missing resource watch");
        var current = reusable ?? new TypeWatch(registration, subscription, individual);
        current.Registration = registration;
        current.RequestBytes = requestBytes;
        current.Nonce = "";
        watches[requestType] = current;
        if (individual is not null)
        {
            current.Pending ??= individual.Reader.WaitToReadAsync(cancellationToken).AsTask();
        }
    }

    private static string ResolveDedicatedType(string requestType, string streamType)
    {
        if (requestType.Length > 0 && requestType != streamType)
        {
            throw new SotwProtocolException(SotwProtocolError.InvalidArgument, "type URL does not match the discovery service");
        }
        return streamType;
    }

    private async ValueTask SendAsync(ISotwResponse response, Func<DiscoveryResponse, CancellationToken, ValueTask> send,
        CancellationToken cancellationToken)
    {
        var request = response.Request ?? throw new InvalidOperationException("Missing request in response");
        if (!watches.TryGetValue(request.TypeUrl, out var current))
        {
            throw new InvalidOperationException("No current watch for " + request.TypeUrl);
        }
        if (!current.Subscription.MatchesResponse(response))
        {
            return;
        }
        // Custom caches may share their envelopes across streams.
        var outgoing = response switch
        {
            RawSotwResponse raw when cache is SnapshotCache => raw.BuildFreshResponse(),
            LinearSotwResponse linear when cache is LinearCache => linear.GetDiscoveryResponse(),
            _ => response.GetDiscoveryResponse()?.Clone() ?? throw new InvalidOperationException("Missing discovery response"),
        };
        outgoing.Nonce = (++nonce).ToString(CultureInfo.InvariantCulture);
        current.Subscription.SetReturnedResourcesFromResponse(response, cache is SnapshotCache && response is RawSotwResponse);
        current.Nonce = outgoing.Nonce;
        if (callbacks is not null)
        {
            await callbacks.OnStreamResponseAsync(response.Context, streamId, request, outgoing, cancellationToken);
        }
        await send(outgoing, cancellationToken);
    }

    private async Task CleanupAsync(CancellationTokenSource cancellation, List<Exception> failures)
    {
        try
        {
            await cancellation.CancelAsync();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            failures.Add(error);
        }
        foreach (var watch in watches.Values)
        {
            try
            {
                await watch.CloseAsync();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                failures.Add(error);
            }
        }
        orderedResponses?.Writer.TryComplete();
        _ = responseReady?.Exception;
        if (receive is not null)
        {
            await receive;
        }
        if (input is not null)
        {
            try
            {
                await input.DisposeAsync();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                failures.Add(error);
            }
        }
        if (callbacks is not null)
        {
            try
            {
                await callbacks.OnStreamClosedAsync(streamId, node);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                failures.Add(error);
            }
        }
    }

    private static async Task<bool> ReceiveAsync(IAsyncEnumerator<DiscoveryRequest> input)
    {
        try
        {
            return await input.MoveNextAsync();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The Go reader closes its input channel on every receive error.
            return false;
        }
    }

    private sealed class TypeWatch(IDisposable watch, SotwSubscription subscription, Channel<ISotwResponse>? responses)
    {
        internal IDisposable? Registration { get; set; } = watch;
        internal SotwSubscription Subscription { get; } = subscription;
        internal Channel<ISotwResponse>? Responses { get; } = responses;
        internal Task<bool>? Pending { get; set; }
        internal string Nonce { get; set; } = "";
        internal long RequestBytes { get; set; }

        internal async ValueTask CloseAsync(bool preserveChannel = false)
        {
            var owned = Registration;
            Registration = null;
            try
            {
                if (owned is IAsyncDisposable asynchronous)
                {
                    await asynchronous.DisposeAsync();
                }
                else
                {
                    owned?.Dispose();
                }
            }
            finally
            {
                if (!preserveChannel)
                {
                    Responses?.Writer.TryComplete();
                    _ = Pending?.Exception;
                }
            }
        }
    }
}
