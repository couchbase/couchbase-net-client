using System;

#nullable enable

namespace Couchbase.Core.IO.Operations
{
    /// <summary>
    /// Records the latency of a KV attempt whose response arrived after the attempt timed out (RFC 0084).
    /// </summary>
    internal interface IOrphanLatencyRecorder
    {
        /// <summary>
        /// Records <paramref name="latency"/>, the time from the write of <paramref name="operation"/> to its late
        /// response.
        /// </summary>
        void RecordOrphanLatency(IOperation operation, TimeSpan latency);
    }
}
