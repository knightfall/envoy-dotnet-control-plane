using Envoy.ControlPlane.Resources;

namespace Envoy.ControlPlane.Cache;

public sealed partial class SnapshotCache
{
    private SelectionScope EnterSelection(NodeState node, bool usesExtension = false)
    {
        if (!usesExtension)
        {
            var nodeScope = node.Gate.EnterScope();
            if ((node.Snapshot is null or Snapshot) && node.Status is not { ExtensionWatches: > 0 })
            {
                return new SelectionScope(nodeScope, default);
            }

            nodeScope.Dispose();
        }

        // Application-defined callbacks can reenter other nodes. Acquire their shared lock before any node lock.
        var extensionScope = extensionGate.EnterScope();
        try
        {
            return new SelectionScope(node.Gate.EnterScope(), extensionScope);
        }
        catch
        {
            extensionScope.Dispose();
            throw;
        }
    }

    private readonly ref struct SelectionScope(Lock.Scope nodeScope, Lock.Scope extensionScope)
    {
        private readonly Lock.Scope nodeLock = nodeScope;
        private readonly Lock.Scope extensionLock = extensionScope;

        public void Dispose()
        {
            nodeLock.Dispose();
            extensionLock.Dispose();
        }
    }

    private async ValueTask<NodeState> EnterPublicationAsync(string nodeId, CancellationToken cancellationToken)
    {
        NodeState node;
        SemaphoreSlim publication;
        while (true)
        {
            node = nodes.GetOrAdd(nodeId, static id => new NodeState(id));
            lock (node.Gate)
            {
                if (!node.Retired)
                {
                    node.PublicationUsers++;
                    if (node.PublicationUsers == 1 && node.Publication is null)
                    {
                        return node;
                    }
                    // The first contender creates a closed semaphore. The current publisher opens it on exit.
                    publication = node.Publication ??= new SemaphoreSlim(0, 1);
                    break;
                }
            }
        }

        try
        {
            // An uncontended setter retains the install-before-cancellation behavior.
            if (!publication.Wait(0))
            {
                await publication.WaitAsync(cancellationToken);
            }
            return node;
        }
        catch
        {
            ExitPublication(node, releaseSlot: false);
            throw;
        }
    }

    private void ExitPublication(NodeState node, bool releaseSlot = true)
    {
        lock (node.Gate)
        {
            if (releaseSlot)
            {
                node.Publication?.Release();
            }
            node.PublicationUsers--;
            RemoveIdleNode(node);
        }
    }
}
