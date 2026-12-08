namespace Envoy.ControlPlane.Cache;

public sealed partial class SnapshotCache
{
    private readonly record struct SelectedDelivery(IWatchResponse Response,
        ResponseWatchRegistration<ISotwResponse>? Sotw, ResponseWatchRegistration<IDeltaResponse>? Delta)
    {
        internal Task Start(CancellationToken cancellationToken) => Sotw is not null
            ? Sotw.DeliverAsync((ISotwResponse)Response, cancellationToken)
            : Delta!.DeliverAsync((IDeltaResponse)Response, cancellationToken);
    }

    private struct SelectedDeliveries
    {
        private SelectedDelivery? first;
        private List<SelectedDelivery>? rest;

        internal void Add(SelectedDelivery delivery)
        {
            if (first is null)
            {
                first = delivery;
            }
            else
            {
                (rest ??= []).Add(delivery);
            }
        }

        internal Task Start(CancellationToken cancellationToken)
        {
            if (first is not { } delivery)
            {
                return Task.CompletedTask;
            }
            var firstWrite = delivery.Start(cancellationToken);
            if (rest is null)
            {
                return firstWrite;
            }

            List<Task>? pending = firstWrite.IsCompletedSuccessfully ? null : [firstWrite];
            foreach (var additional in rest)
            {
                var write = additional.Start(cancellationToken);
                if (!write.IsCompletedSuccessfully)
                {
                    (pending ??= []).Add(write);
                }
            }
            return pending is null ? Task.CompletedTask : Task.WhenAll(pending);
        }
    }
}
