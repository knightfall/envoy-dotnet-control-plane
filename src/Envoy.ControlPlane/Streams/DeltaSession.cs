// Copyright 2020 Envoyproxy Authors. Licensed under Apache-2.0.
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Envoy.Config.Core.V3;
using Envoy.ControlPlane.Cache;
using Envoy.ControlPlane.Resources;
using Envoy.Service.Discovery.V3;

namespace Envoy.ControlPlane.Streams;

internal sealed class DeltaSession(IConfigWatcher cache, IDeltaCallbacks? callbacks, DeltaOptions options,
    long streamId, CancellationToken shutdown)
{
    private readonly Dictionary<string, TypeWatch> watches = new(StringComparer.Ordinal);
    private AdsRequestBudget requestBudget = new(options.MaxAdsRequestBytes);
    private readonly Channel<IDeltaResponse> responses = Channel.CreateBounded<IDeltaResponse>(new BoundedChannelOptions(2 * (int)ResponseType.Unknown)
    {
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
        FullMode = BoundedChannelFullMode.Wait,
    });
    private Node node = new();
    private IAsyncEnumerator<DeltaDiscoveryRequest>? input;
    private Task<bool>? receive;
    private Task<bool>? responseReady;
    private long nonce;

    internal async Task RunAsync(IAsyncEnumerable<DeltaDiscoveryRequest> requests,
        Func<DeltaDiscoveryResponse, CancellationToken, ValueTask> send, string typeUrl, ResponseContext context)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, shutdown);
        var failures = new List<Exception>();
        try
        {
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

    private async Task ProcessAsync(Func<DeltaDiscoveryResponse, CancellationToken, ValueTask> send,
        string typeUrl, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            responseReady ??= responses.Reader.WaitToReadAsync(cancellationToken).AsTask();
            if (!receive!.IsCompleted && !responseReady.IsCompleted)
            {
                await Task.WhenAny(receive, responseReady);
            }
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            if (receive!.IsCompleted)
            {
                if (!await receive)
                {
                    return;
                }
                var request = input!.Current;
                // Hold at most one next request while callbacks or sends are awaited.
                receive = ReceiveAsync(input);
                await ProcessRequestAsync(request, typeUrl, send, cancellationToken);
            }
            else
            {
                var ready = responseReady;
                responseReady = null;
                if (!await ready)
                {
                    throw new DeltaProtocolException(DeltaProtocolError.Unavailable, "resource channel closed");
                }
                await DrainResponsesAsync(send, cancellationToken);
            }
        }
    }

    private async ValueTask ProcessRequestAsync(DeltaDiscoveryRequest request, string typeUrl,
        Func<DeltaDiscoveryResponse, CancellationToken, ValueTask> send, CancellationToken cancellationToken)
    {
        if (request is null)
        {
            throw new DeltaProtocolException(DeltaProtocolError.Unavailable, "empty request");
        }
        ValidateDedicatedType(request.TypeUrl, typeUrl);
        await DrainResponsesAsync(send, cancellationToken);
        if (callbacks is not null)
        {
            await callbacks.OnStreamRequestAsync(streamId, request, cancellationToken);
            ValidateDedicatedType(request.TypeUrl, typeUrl);
        }
        if (request.Node is not null)
        {
            node = request.Node;
        }
        else
        {
            request.Node = node;
        }
        if (request.TypeUrl.Length == 0)
        {
            if (typeUrl.Length == 0)
            {
                throw new DeltaProtocolException(DeltaProtocolError.InvalidArgument, "type URL is required for ADS");
            }
            request.TypeUrl = typeUrl;
        }
        string requestType = request.TypeUrl;
        watches.TryGetValue(requestType, out var current);
        long requestBytes = 0;
        if (typeUrl.Length == 0 && !requestBudget.TryReplace(current?.RequestBytes ?? 0, request, out requestBytes))
        {
            throw new DeltaProtocolException(DeltaProtocolError.ResourceExhausted, "ADS request byte limit exceeded");
        }
        var versionBudget = MeasureVersions(request.InitialResourceVersions);
        if (current is null)
        {
            if (watches.Count >= options.MaxAdsResourceTypes)
            {
                throw new DeltaProtocolException(DeltaProtocolError.ResourceExhausted, "ADS resource type limit exceeded");
            }
            // Check the client map before making the owned subscription copy.
            ValidateSubscriptionBudget(versionBudget);
            current = new TypeWatch(new DeltaSubscription(request.ResourceNamesSubscribe, request.ResourceNamesUnsubscribe,
                request.InitialResourceVersions, options.IsLegacyWildcardActive(requestType)))
            {
                InitialVersions = versionBudget,
            };
            watches.Add(requestType, current);
        }
        else
        {
            await current.CloseAsync();
            // A publication may have queued a response during the request hook.
            // Account for it before the replacement watch selects changes.
            await DrainResponsesAsync(send, cancellationToken);
            current.Subscription.UpdateResourceSubscriptions(request.ResourceNamesSubscribe, request.ResourceNamesUnsubscribe);
            // Subsequent maps never seed the subscription, but the watch can retain its request.
            current.LaterRequestVersions = versionBudget;
        }
        ValidateSubscriptionBudget();
        current.RequestBytes = requestBytes;
        current.Registration = cache switch
        {
            SnapshotCache snapshot => snapshot.CreateDeltaWatch(request, current.Subscription, responses.Writer, streamWriter: true),
            LinearCache linear => linear.CreateDeltaWatch(request, current.Subscription, responses.Writer, streamWriter: true),
            _ => cache.CreateDeltaWatch(request, current.Subscription, responses.Writer),
        } ?? throw new DeltaProtocolException(DeltaProtocolError.Unavailable, "missing resource watch");
    }

    private static VersionBudget MeasureVersions(IReadOnlyDictionary<string, string> versions)
    {
        long characters = 0;
        foreach (var (name, version) in versions)
        {
            characters += (long)name.Length + version.Length;
        }
        return new VersionBudget(versions.Count, characters);
    }

    private void ValidateSubscriptionBudget(VersionBudget additional = default)
    {
        long entries = additional.Entries;
        long characters = additional.Characters;
        foreach (var watch in watches.Values)
        {
            entries += watch.Subscription.RetainedEntryCount + watch.InitialVersions.Entries + watch.LaterRequestVersions.Entries;
            characters += watch.Subscription.RetainedCharacters + watch.InitialVersions.Characters + watch.LaterRequestVersions.Characters;
        }
        if (entries > options.MaxSubscriptionEntries || characters > options.MaxSubscriptionCharacters)
        {
            throw new DeltaProtocolException(DeltaProtocolError.ResourceExhausted, "Delta subscription limit exceeded");
        }
    }

    private static void ValidateDedicatedType(string requestType, string streamType)
    {
        if (streamType.Length > 0 && requestType.Length > 0 && requestType != streamType)
        {
            throw new DeltaProtocolException(DeltaProtocolError.InvalidArgument, "type URL does not match the discovery service");
        }
    }

    private async ValueTask DrainResponsesAsync(Func<DeltaDiscoveryResponse, CancellationToken, ValueTask> send,
        CancellationToken cancellationToken)
    {
        while (responses.Reader.TryRead(out var response))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await SendAsync(response, send, cancellationToken);
        }
    }

    private async ValueTask SendAsync(IDeltaResponse response,
        Func<DeltaDiscoveryResponse, CancellationToken, ValueTask> send, CancellationToken cancellationToken)
    {
        if (response is null)
        {
            throw new DeltaProtocolException(DeltaProtocolError.Unavailable, "empty resource response");
        }
        var request = response.Request ?? throw new InvalidOperationException("Missing request in response");
        if (!watches.TryGetValue(request.TypeUrl, out var current))
        {
            throw new InvalidOperationException("No current watch for " + request.TypeUrl);
        }
        // Only the built-in caches guarantee an envelope private to this delivery.
        var outgoing = response switch
        {
            RawDeltaResponse raw when cache is SnapshotCache => raw.BuildFreshResponse(),
            LinearDeltaResponse linear when cache is LinearCache => linear.GetDeltaDiscoveryResponse(),
            _ => response.GetDeltaDiscoveryResponse()?.Clone() ?? throw new InvalidOperationException("Missing Delta response"),
        };
        outgoing.Nonce = (++nonce).ToString(CultureInfo.InvariantCulture);
        if (callbacks is not null)
        {
            await callbacks.OnStreamResponseAsync(streamId, request, outgoing, cancellationToken);
        }
        await send(outgoing, cancellationToken);
        current.Subscription.SetReturnedResourcesFromResponse(response.ReturnedResources,
            cache is SnapshotCache && response is RawDeltaResponse { OrderedSnapshotVersions: true });
        current.InitialVersions = default;
        current.LaterRequestVersions = default;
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
        responses.Writer.TryComplete();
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

    private static async Task<bool> ReceiveAsync(IAsyncEnumerator<DeltaDiscoveryRequest> input)
    {
        try
        {
            return await input.MoveNextAsync();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The pinned Go receiver closes the input on every receive error.
            return false;
        }
    }

    private readonly record struct VersionBudget(int Entries, long Characters);

    private sealed class TypeWatch(DeltaSubscription subscription)
    {
        internal DeltaSubscription Subscription { get; } = subscription;
        internal IDisposable? Registration { get; set; }
        internal VersionBudget InitialVersions { get; set; }
        internal VersionBudget LaterRequestVersions { get; set; }
        internal long RequestBytes { get; set; }

        internal async ValueTask CloseAsync()
        {
            var owned = Registration;
            Registration = null;
            if (owned is IAsyncDisposable asynchronous)
            {
                await asynchronous.DisposeAsync();
            }
            else
            {
                owned?.Dispose();
            }
        }
    }
}
