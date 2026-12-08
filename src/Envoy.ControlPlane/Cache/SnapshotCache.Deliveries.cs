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
            if (rest is null)
            {
                return delivery.Start(cancellationToken);
            }

            var tasks = new Task[rest.Count + 1];
            tasks[0] = delivery.Start(cancellationToken);
            for (int index = 0; index < rest.Count; index++)
            {
                tasks[index + 1] = rest[index].Start(cancellationToken);
            }
            return Task.WhenAll(tasks);
        }
    }
}
