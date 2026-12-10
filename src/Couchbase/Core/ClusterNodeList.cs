using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;

#nullable enable

namespace Couchbase.Core;

internal class ClusterNodeList : IEnumerable<IClusterNode>
{
    private readonly object _syncObj = new();

    /// <summary>
    /// Simple list of nodes, must be locked before using.
    /// </summary>
    private readonly HashSet<IClusterNode> _nodes = new();

    /// <summary>
    /// Number of nodes in the collection.
    /// </summary>
    public int Count
    {
        get
        {
            lock (_syncObj)
            {
                return _nodes.Count;
            }
        }
    }

    /// <summary>
    /// Adds a node to the collection.
    /// </summary>
    /// <param name="node">Node to add.</param>
    /// <returns>True if added, false if already in the collection.</returns>
    public bool Add(IClusterNode node)
    {
        if (node == null)
        {
            throw new ArgumentNullException(nameof(node));
        }

        lock (_syncObj)
        {
            if (!_nodes.Add(node))
            {
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Removes a node from the collection, if any.
    /// </summary>
    /// <param name="nodeToRemove">Node which was removed, if any.</param>
    /// <returns>True if the node was removed.</returns>
    public bool Remove(IClusterNode nodeToRemove)
    {
        lock (_syncObj)
        {
            // By reference, as nodes with no K/V service can share an endpoint and owner.
            var removeCount = _nodes.RemoveWhere(x => ReferenceEquals(x, nodeToRemove));
            return removeCount > 0;
        }
    }

    /// <summary>
    /// Removes all nodes from the collection.
    /// </summary>
    /// <returns>List of nodes that were removed.</returns>
    public IList<IClusterNode> Clear()
    {
        lock (_syncObj)
        {
            var removed = new List<IClusterNode>(_nodes);

            _nodes.Clear();

            return removed;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Thread-safe, takes a snapshot of the current state at the time it is executed.
    /// </remarks>
    public IEnumerator<IClusterNode> GetEnumerator()
    {
        lock (_syncObj)
        {
            return new List<IClusterNode>(_nodes).GetEnumerator();
        }
    }

    /// <inheritdoc />
    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }
}
