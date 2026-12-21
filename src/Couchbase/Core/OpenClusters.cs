#nullable enable
using System;
using System.Collections.Generic;

namespace Couchbase.Core
{
    /// <summary>
    /// Counts the <see cref="Cluster"/> objects open in the process, for each connection string (RFC 0087, "Multiple
    /// Cluster objects").
    /// </summary>
    /// <remarks>
    /// A Cluster that is never disposed stays counted, which is the purpose: it shows a leak. The count is per
    /// connection string, so an application that connects to several clusters gets no warning. Two connection strings
    /// for the same cluster are counted apart, which the RFC accepts.
    /// </remarks>
    internal sealed class OpenClusters
    {
        /// <summary>
        /// The count of the process.
        /// </summary>
        public static readonly OpenClusters Process = new();

        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
        private int _total;

        /// <summary>
        /// Counts one more Cluster for <paramref name="key"/>.
        /// </summary>
        /// <param name="key">The connection string, without user info.</param>
        /// <returns>The open Clusters for <paramref name="key"/> and in all, with the new one.</returns>
        public (int ForKey, int Total) Open(string key)
        {
            lock (_counts)
            {
                _counts.TryGetValue(key, out var count);
                _counts[key] = ++count;
                return (count, ++_total);
            }
        }

        /// <summary>
        /// Counts one less Cluster for <paramref name="key"/>. Call it once for each <see cref="Open"/>.
        /// </summary>
        public void Close(string key)
        {
            lock (_counts)
            {
                if (!_counts.TryGetValue(key, out var count))
                {
                    return;
                }

                if (count <= 1)
                {
                    _counts.Remove(key);
                }
                else
                {
                    _counts[key] = count - 1;
                }

                _total--;
            }
        }
    }
}
