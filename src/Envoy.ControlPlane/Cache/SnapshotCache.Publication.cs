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
        while (true)
        {
            node = nodes.GetOrAdd(nodeId, static id => new NodeState(id));
            lock (node.Gate)
            {
                if (!node.Retired)
                {
                    node.PublicationUsers++;
                    break;
                }
            }
        }

        try
        {
            // An uncontended setter retains the install-before-cancellation behavior.
            if (!node.Publication.Wait(0))
            {
                await node.Publication.WaitAsync(cancellationToken);
            }
            return node;
        }
        catch
        {
            ReleasePublicationReference(node);
            throw;
        }
    }

    private void ExitPublication(NodeState node)
    {
        node.Publication.Release();
        ReleasePublicationReference(node);
    }

    private void ReleasePublicationReference(NodeState node)
    {
        lock (node.Gate)
        {
            node.PublicationUsers--;
            RemoveIdleNode(node);
        }
    }
}
