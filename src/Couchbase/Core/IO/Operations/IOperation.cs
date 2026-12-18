using System;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Diagnostics.PeriodicStats;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations.Errors;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Retry;
using Couchbase.KeyValue;
using Couchbase.Utils;

#nullable enable

namespace Couchbase.Core.IO.Operations
{
    internal interface IOperation : IDisposable, IRequest
    {
        /// <summary>
        /// If true and the server returns KeyNotFound the DocumentNotFoundException will
        /// not be thrown; instead the ResponseStatus will be returned for an Exists check.
        /// </summary>
        bool PreferReturns { get; }

        bool CanStream { get; }

        bool PreserveTtl { get; }

        /// <summary>
        /// OpCode of the operation.
        /// </summary>
        OpCode OpCode { get; }

        /// <summary>
        /// Bucket name, if applicable.
        /// </summary>
        string? BucketName { get; }

        /// <summary>
        /// Scope name, if applicable.
        /// </summary>
        string? SName { get; }

        /// <summary>
        /// Collection name, if applicable.
        /// </summary>
        string? CName { get; }

        /// <summary>
        /// Collection identifier, if applicable.
        /// </summary>
        uint? Cid { get; set; }

        /// <summary>
        /// Document key, if applicable, or an empty string.
        /// </summary>
        string Key { get; }

        /// <summary>
        /// Encoded document Key, if applicable, or an empty string
        /// </summary>
        byte[]? EncodedKey { get; }

        /// <summary>
        /// True if the operation requires a VBucketId, otherwise false.
        /// </summary>
        bool RequiresVBucketId { get; }

        /// <summary>
        /// vBucket identifier, if applicable.
        /// </summary>
        short? VBucketId { get; set; }

        /// <summary>
        /// The replica number of a replica read, meaning its position in the chain of the vBucket after the active,
        /// 0 being the first replica. Each send finds the node from the chain of the vBucket it is mapped with.
        /// Null for all other operations.
        /// </summary>
        short? ReplicaIdx { get; }

        /// <summary>
        /// Picks the replica on each dispatch. Null when <see cref="ReplicaIdx"/> is used or the operation is not a replica read.
        /// </summary>
        GetReplicaStrategy? ReplicaStrategy { get; }

        /// <summary>
        /// Opaque operation identifier, unique for each operation.
        /// </summary>
        uint Opaque { get; }

        /// <summary>
        /// Compare-and-swap value.
        /// </summary>
        ulong Cas { get; }

        /// <summary>
        /// Response operation header.
        /// </summary>
        OperationHeader Header { get; }

        /// <summary>
        /// Tracing span.
        /// </summary>
        IRequestSpan Span { get; }

        /// <summary>
        /// Indicates that a mutation operation has a durability requirement.
        /// </summary>
        bool HasDurability { get; }

        /// <summary>
        /// Indicates if this operation is only performing a read operation and not changing state.
        /// </summary>
        bool IsReadOnly { get; }

        /// <summary>
        /// Indicates if this operation has been sent down the wire to the server.
        /// </summary>
        bool IsSent { get; }

        /// <summary>
        /// Cancellation token pair which can cancel the operation. Usually set by the <see cref="OperationCancellationRegistration"/>.
        /// </summary>
        CancellationTokenPair TokenPair { get; set; }

        /// <summary>
        /// Task which indicates completion of the operation. Once this task is complete,
        /// the result has been received and, if successful, read.
        /// </summary>
        /// <remarks>
        /// It is important that rules about ValueTask be followed here. The task should only
        /// be awaited once, never more than once. Calling <see cref="Reset"/> will reset the
        /// task, after which it may be awaited again.
        ///
        /// For more information, see https://devblogs.microsoft.com/dotnet/understanding-the-whys-whats-and-whens-of-valuetask/#valid-consumption-patterns-for-valuetasks
        /// </remarks>
        ValueTask<ResponseStatus> Completed { get; }

        /// <summary>
        /// Reset the operation so it may be retried.
        /// </summary>
        void Reset();

        /// <summary>
        /// Serializes the operation body and sends it to a connection.
        /// </summary>
        /// <param name="connection">Connection on which to send the operation.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>Task which is completed when the operation is sent.</returns>
        Task SendAsync(IConnection connection, CancellationToken cancellationToken = default);

        /// <summary>
        /// Marks the operation as canceled with an optional reference to the cancellation token, if it isn't already completed.
        /// </summary>
        /// <param name="cancellationToken">Optional cancellation token which triggered the cancellation.</param>
        /// <returns>True if the operation was canceled.</returns>
        bool TrySetCanceled(CancellationToken cancellationToken = default);

        /// <summary>
        /// Marks the operation as completed with the given exception, if it isn't already completed.
        /// </summary>
        /// <param name="ex">Exception which occurred.</param>
        /// <returns>True if the operation was completed with the provided exception.</returns>
        bool TrySetException(Exception ex);

        /// <summary>
        /// Called by the connection when a complete response packet is received.
        /// </summary>
        /// <param name="data">Data which was received.</param>
        /// <remarks>
        /// Ownership of the data buffer is passed to the caller, which is then responsible
        /// for disposing of the buffer. Failure to dispose may call memory leaks.
        /// </remarks>
        void HandleOperationCompleted(in SlicedMemoryOwner<byte> data);

        /// <summary>
        /// Starts the timing of an attempt: clears the timestamps of any earlier attempt, and sets the clock for
        /// <see cref="DispatchLatency"/>. The node that sends the operation calls it once for each attempt.
        /// </summary>
        /// <param name="dispatchClock">The clock to time the attempt with, or null to not time it. An operation
        /// that never gets this call is not timed.</param>
        void BeginAttempt(TimeProvider? dispatchClock);

        /// <summary>
        /// Called by the connection immediately before it writes this attempt, after any wait for capacity.
        /// </summary>
        void MarkDispatched();

        /// <summary>
        /// Called by the connection when it reads the first response to this attempt, before it handles the
        /// response. Later responses of a streamed operation do not change <see cref="DispatchLatency"/>.
        /// </summary>
        void MarkResponseReceived();

        /// <summary>
        /// The time from the write of this attempt to the server's response, or null if the attempt got no response.
        /// </summary>
        TimeSpan? DispatchLatency { get; }

        /// <summary>
        /// Whether the periodic stats time this request (RFC 0087 sampling). <see cref="PhaseTiming.Unknown"/> until
        /// <see cref="BeginRequestPhases"/>.
        /// </summary>
        PhaseTiming PhaseTiming { get; }

        /// <summary>
        /// Starts the request, once for all its attempts. With a recorder, the request is timed: its phases go to the
        /// recorder when <see cref="FinishRequestPhases"/> is called. With none, it is counted but not timed.
        /// </summary>
        void BeginRequestPhases(TimeProvider clock, RequestPhaseRecorder? recorder);

        /// <summary>Called by the node when it hands an attempt to a connection pool.</summary>
        void MarkQueued();

        /// <summary>
        /// Called by the node when an attempt is over. It ends the phase that a send that failed leaves in progress, so
        /// that a retry backoff does not count in it.
        /// </summary>
        void EndAttemptPhases();

        /// <summary>The start of a wait between two attempts, such as a retry backoff, or null when the request is not
        /// timed.</summary>
        long? RetryWaitStarted();

        /// <summary>The end of a wait that <see cref="RetryWaitStarted"/> started.</summary>
        void RetryWaitEnded(long startedAt);

        /// <summary>Records the phases of a timed request, when the request ends.</summary>
        void FinishRequestPhases();

        /// <summary>
        /// Records the latency of a response that arrives after this attempt timed out. The node that sends the
        /// operation sets it.
        /// </summary>
        IOrphanLatencyRecorder? OrphanLatencyRecorder { get; set; }

        /// <summary>
        /// Records why this attempt was canceled, if no cause is recorded yet, and returns the recorded cause.
        /// </summary>
        OperationCancelCause LatchCancelCause(OperationCancelCause cause);

        /// <summary>
        /// Why this attempt was canceled, or <see cref="OperationCancelCause.None"/>.
        /// </summary>
        OperationCancelCause CancelCause { get; }

        /// <summary>
        /// Returns a block of memory containing the body of the operation response. May only be called once.
        /// Ownership of the block of memory is transferred to the caller, which is then responsible for disposing it.
        /// </summary>
        /// <returns>An owned block of memory containing the body of the operation response.</returns>
        SlicedMemoryOwner<byte> ExtractBody();

        /// <summary>
        /// Reads the <see cref="BucketConfig"/> in the body of a
        /// <see cref="ResponseStatus.VBucketBelongsToAnotherServer"/> reply.
        /// </summary>
        /// <param name="transcoder">Transcoder to use while reading.</param>
        /// <param name="originHost">The host of the node that sent the reply.</param>
        /// <param name="selector">The network selector of the cluster.</param>
        /// <param name="receiptLog">The config log of the cluster.</param>
        /// <param name="source">The node that sent the reply.</param>
        /// <param name="knownVersion">The version of the config that the bucket of the op applied. A body of that
        /// bucket that is not newer is dropped before the full parse. Null to always parse the body.</param>
        /// <param name="droppedVersion">The version in the body when the body is dropped, else null.</param>
        /// <returns>The bucket config, or null when the reply has another status or an empty body, when the body is
        /// dropped, or when the config is ignored as no node has an address on the picked network.</returns>
        /// <exception cref="Exception">The body is not a config the SDK can read.</exception>
        BucketConfig? ReadConfig(ITypeTranscoder transcoder, string originHost, NetworkSelector selector,
            ConfigReceiptLog receiptLog, ConfigSource source, ConfigVersion? knownVersion,
            out ConfigVersion? droppedVersion);

        long? LastServerDuration { get; }

        string? LastDispatchedFrom { get; }

        string? LastDispatchedTo { get; }

        bool IsCompleted { get; }

        /// <summary>
        /// Represents the last <see cref="ErrorCode"/> if it exists for an operation.
        /// </summary>
        ErrorCode? LastErrorCode { get; set; }

        bool RetryNow();

        /// <summary>
        /// The version of the cluster map config used for each send.
        /// </summary>
        ConfigVersion? ConfigVersion { get; set; }

        /// <summary>
        /// The config version of the last send that the server refused with not-my-vbucket.
        /// <see cref="Reset"/> keeps it, as the next send reads it to choose the forward map.
        /// </summary>
        ConfigVersion? NotMyVBucketConfigVersion { get; set; }
    }
}

#region [ License information          ]

/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2014 Couchbase, Inc.
 *
 *    Licensed under the Apache License, Version 2.0 (the "License");
 *    you may not use this file except in compliance with the License.
 *    You may obtain a copy of the License at
 *
 *        http://www.apache.org/licenses/LICENSE-2.0
 *
 *    Unless required by applicable law or agreed to in writing, software
 *    distributed under the License is distributed on an "AS IS" BASIS,
 *    WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 *    See the License for the specific language governing permissions and
 *    limitations under the License.
 *
 * ************************************************************/

#endregion [ License information          ]
