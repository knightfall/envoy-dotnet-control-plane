using Grpc.Core;

namespace Envoy.ControlPlane.AspNetCore;

internal sealed class GrpcRequestStream<T>(IAsyncStreamReader<T> reader) : IAsyncEnumerable<T>
{
    public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
        new Enumerator(reader, cancellationToken);

    private sealed class Enumerator(IAsyncStreamReader<T> reader, CancellationToken cancellationToken) : IAsyncEnumerator<T>
    {
        public T Current => reader.Current;
        public ValueTask<bool> MoveNextAsync() => new(reader.MoveNext(cancellationToken));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
