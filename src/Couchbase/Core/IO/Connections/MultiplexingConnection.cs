using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Converters;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Utils;
using Couchbase.Diagnostics;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;
using IRequestSpan = Couchbase.Core.Diagnostics.Tracing.IRequestSpan;

#nullable enable

namespace Couchbase.Core.IO.Connections
{
    internal sealed partial class MultiplexingConnection : IConnection
    {
        private static readonly WeakInstanceRegistry<MultiplexingConnection> _connections = new();

        public static int GetConnectionCount() => GetConnectionCount(_connections);

        /// <summary>
        /// Counts the live connections in an explicit registry. Exists so that unit tests can exercise the
        /// count against a registry they own; the process-wide one cannot be asserted on because test
        /// classes running in parallel create connections of their own.
        /// </summary>
        internal static int GetConnectionCount(WeakInstanceRegistry<MultiplexingConnection> registry) => registry
            .EnumerateLive()
            .Count(static p => !p.IsDead);

        /// <summary>
        /// For UNIT TESTING ONLY. Whether this connection is still in the set tracked for diagnostics.
        /// Membership of a specific instance is unaffected by connections which other tests create in parallel.
        /// </summary>
        internal bool IsTrackedForDiagnostics => _connections.EnumerateLive().Contains(this);

        private readonly long _trackingId;

        internal const uint MaxDocSize = 20971520;
        private readonly Stream _stream;
        private readonly ILogger<MultiplexingConnection> _logger;
        private readonly InFlightOperationSet _statesInFlight;

        /// <summary>The operations sent on this connection and not yet answered.</summary>
        internal int InFlightCount => _statesInFlight.Count;
        private LightweightStopwatch _stopwatch;
        private int _disposed;
        private int _closing;

        // RFC 0087: set once the connection is ready for operations; a connection that never got there has no end line.
        private KvReadyConnection? _ready;
        private KvConnectionEnding? _ending;
        private int _endLogged;

        // Never disposed: ClosedToken must stay readable after the connection closes.
        private readonly CancellationTokenSource _closedCts = new();

        private readonly string _remoteHostString;
        private readonly string _localHostString;
        private readonly string _remotePortString;
        private readonly string _localPortString;

        // Only read and written by the receive loop.
        private bool _bucketSelected;
        private static readonly TimeSpan InvalidatedCloseTimeout = TimeSpan.FromMinutes(1);
        private readonly string _logicalRemoteHostname;

        // Connection pooling normally prevents simultaneous writes, but there are cases where they may occur,
        // such as when running Diagnostics pings. We therefore need to prevent them ourselves, as the internal
        // implementation of socket writes may interleave large buffers written from different threads.
        private readonly SemaphoreSlim _writeMutex = new(1);

        public MultiplexingConnection(Socket socket, int maximumInFlightOperations,
            ILogger<MultiplexingConnection> logger, string? logicalRemoteHostname = null, ulong? connectionId = null,
            SdkInstanceId? instanceId = null, TimeProvider? timeProvider = null)
            : this(new NetworkStream(socket, true), maximumInFlightOperations,
                socket.LocalEndPoint!, socket.RemoteEndPoint!, logger, logicalRemoteHostname, connectionId, instanceId,
                timeProvider)
        {
        }

        public MultiplexingConnection(Stream stream, int maximumInFlightOperations,
            EndPoint localEndPoint, EndPoint remoteEndPoint, ILogger<MultiplexingConnection> logger,
            string? logicalRemoteHostname = null, ulong? connectionId = null, SdkInstanceId? instanceId = null,
            TimeProvider? timeProvider = null)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            LocalEndPoint = localEndPoint ?? throw new ArgumentNullException(nameof(localEndPoint));
            EndPoint = remoteEndPoint ?? throw new ArgumentNullException(nameof(remoteEndPoint));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));

            _statesInFlight = new InFlightOperationSet(maximumInFlightOperations, TimeSpan.FromSeconds(75),
                timeProvider: timeProvider);

            ConnectionId = connectionId ?? ConnectionIdProvider.GetRandomLong();
            ContextId = (instanceId ?? SdkInstanceId.Standalone).FormatConnectionId(ConnectionId);

            _remoteHostString = ((IPEndPoint) EndPoint).Address.ToString() ?? DiagnosticsReportProvider.UnknownEndpointValue;
            _localHostString = ((IPEndPoint) LocalEndPoint).Address.ToString() ?? DiagnosticsReportProvider.UnknownEndpointValue;
            _remotePortString = ((IPEndPoint) EndPoint).Port.ToStringInvariant();
            _localPortString = ((IPEndPoint) LocalEndPoint).Port.ToStringInvariant();
            _logicalRemoteHostname = logicalRemoteHostname ?? _remoteHostString;

            EndpointState = EndpointState.Connecting;

            _stopwatch = LightweightStopwatch.StartNew();

            // Register before starting the receive loop, not after. ReceiveResponsesAsync runs
            // synchronously until its first await, so on an already-dead stream it can reach
            // Close() before this line would otherwise run - leaving Close() to remove a
            // _trackingId that is still 0 and this line to register an already-closed connection.
            _trackingId = _connections.Add(this);

            // We don't need the execution context to flow to the receive loop
            bool restoreFlow = false;
            try
            {
                if (!ExecutionContext.IsFlowSuppressed())
                {
                    ExecutionContext.SuppressFlow();
                    restoreFlow = true;
                }

                _ = ReceiveResponsesAsync();
            }
            finally
            {
                if (restoreFlow)
                {
                    ExecutionContext.RestoreFlow();
                }
            }
        }

        public string ContextId { get; }

        /// <inheritdoc />
        public ulong ConnectionId { get; }

        /// <inheritdoc />
        public bool IsConnected => !IsDead;

        /// <inheritdoc />
        public EndPoint EndPoint { get; }

        /// <inheritdoc />
        public EndPoint LocalEndPoint { get; }

        /// <inheritdoc />
        public EndpointState EndpointState { get; set; } = EndpointState.Disconnected;

        /// <inheritdoc />
        public bool IsAuthenticated { get; set; }

        /// <inheritdoc />
        public bool IsSecure => false;

        /// <inheritdoc />
        public bool IsDead => Volatile.Read(ref _disposed) > 0 || Volatile.Read(ref _closing) > 0;

        /// <inheritdoc />
        public CancellationToken ClosedToken => _closedCts.Token;

        /// <inheritdoc />
        public ServerFeatureSet ServerFeatures { get; set; } = ServerFeatureSet.Empty;

        /// <inheritdoc />
        public string? SupportedSaslMechanisms { get; set; }

        /// <inheritdoc />
        public async ValueTask SendAsync(ReadOnlyMemory<byte> request, IOperation operation, CancellationToken cancellationToken = default)
        {
            if (request.Length >= MaxDocSize)
            {
                throw new ValueToolargeException("Encoded document exceeds the 20MB document size limit.");
            }

            if (Volatile.Read(ref _closing) > 0)
            {
                ThrowHelper.ThrowSocketNotAvailableException(nameof(MultiplexingConnection));
            }

            AsyncStateBase state = operation.CanStream ?
                new AsyncStateStreaming(operation, _logger)
            {
                EndPoint = EndPoint,
                ConnectionId = ConnectionId,
                LocalEndpoint = _localHostString
            } : new AsyncState(operation)
            {
                EndPoint = EndPoint,
                ConnectionId = ConnectionId,
                LocalEndpoint = _localHostString
            };

            await _statesInFlight.AddAsync(state, cancellationToken).ConfigureAwait(false);

            // _writeMutex is used to prevent interleaved writes from different threads. This primarily
            // occurs when running Diagnostics pings or when using IConnectionPool.TrySendImmediatelyAsync.
            var lockTaken = false;
            try
            {
                await _writeMutex.WaitAsync(cancellationToken).ConfigureAwait(false);
                lockTaken = true;

                // The lock can be granted after the token fires. The write would then fail and close the connection.
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                if (lockTaken)
                {
                    _writeMutex.Release();
                }

                // Nothing was written, so no reply frees the slot.
                if (_statesInFlight.TryRemove(state.Opaque, out var removed))
                {
                    removed.Dispose();
                }

                throw;
            }

            // RFC 0084 latency starts at the write, as in the Java SDK, so the waits above and the encoding are left out.
            operation.MarkDispatched();

            try
            {
                // A write cut by the token can leave part of a frame on the stream, so the catch below closes the connection.
#if SPAN_SUPPORT
                await _stream.WriteAsync(request, cancellationToken).ConfigureAwait(false);
#else
                if (!MemoryMarshal.TryGetArray<byte>(request, out var arraySegment))
                {
                    // Fallback in case we can't use the more efficient TryGetArray method
                    arraySegment = new ArraySegment<byte>(request.ToArray());
                }

                await _stream.WriteAsync(arraySegment.Array, arraySegment.Offset, arraySegment.Count, cancellationToken)
                    .ConfigureAwait(false);
#endif
            }
            catch (OperationCanceledException e) when (cancellationToken.IsCancellationRequested)
            {
                SetEnding(KvConnectionEnding.Unexpected("a write was cancelled before it finished"));
                HandleDisconnect(e);
                throw;
            }
            catch (Exception e)
            {
                SetEnding(KvConnectionEnding.Error(e, "write failed"));
                HandleDisconnect(e);
            }
            finally
            {
                _writeMutex.Release();
            }
        }

        /// <summary>
        /// Continuously running task which constantly listens for responses
        /// coming back from the server and processes the responses once complete.
        /// </summary>
        internal async Task ReceiveResponsesAsync()
        {
            // bufferSize is the minimum buffer size to rent from ArrayPool<byte>.Shared. We can actually
            // buffer much more than this value, it is merely the size of the buffer segments which will be used.
            // When operations larger than this size are encountered, additional segments will be requested from
            // the pool and retained only until that operation is completed.
            //
            // minimumReadSize is the minimum block of data to read into a buffer segment from the stream. If there is
            // not enough space left in a segment, a new segment will be requested from the pool. This is set to 1500
            // to match the default IP MTU on most systems.
            var reader = PipeReader.Create(_stream, new StreamPipeReaderOptions(
                bufferSize: 65536,
                minimumReadSize: 1500));

            try
            {
                while (true)
                {
                    ReadResult result = await reader.ReadAsync().ConfigureAwait(false);
                    ReadOnlySequence<byte> buffer = result.Buffer;

                    // Process as many complete operation as we have in the buffer
                    while (TryReadOperation(ref buffer, out SlicedMemoryOwner<byte> operationResponse))
                    {
                        // Once Complete returns, the buffer belongs to the state (and the operation it queues),
                        // so the catch below must not dispose it. HandleServerRequest owns the buffer of a server
                        // request in the same way.
                        var handedOff = false;
                        try
                        {
                            var magic = (Magic) operationResponse.Memory.Span[HeaderOffsets.Magic];
                            if (magic == Magic.ServerRequest)
                            {
                                handedOff = true;
                                HandleServerRequest(operationResponse);
                            }
                            else
                            {
                                //all other operations go here and are handled via the historical way
                                var opaque =
                                    ByteConverter.ToUInt32(operationResponse.Memory.Span.Slice(HeaderOffsets.Opaque),
                                        false);
                                TrackBucketState(operationResponse.Memory.Span);
                                if (_statesInFlight.TryGet(opaque, out var state))
                                {
                                    var completed = state.Complete(in operationResponse);
                                    handedOff = true;
                                    AfterStateCompletedForTests?.Invoke();
                                    if (completed)
                                    {
                                        _statesInFlight.TryRemove(opaque, out _);
                                    }
                                }
                                else
                                {
                                    operationResponse.Dispose();
                                }
                            }
                        }
                        catch
                        {
                            // Release the buffer only if state.Complete did not take it (it threw before or inside Complete)
                            if (!handedOff)
                            {
                                operationResponse.Dispose();
                            }
                            throw;
                        }

                        UpdateLastActivity();
                    }

                    // Tell the reader how much data we've actually consumed, the rest will remain for the next read
                    reader.AdvanceTo(buffer.Start, buffer.End);

                    // Stop reading if there's no more data
                    if (result.IsCompleted)
                    {
                        break;
                    }
                }

                HandleDisconnect(null);
            }
#if NET452
            catch (ThreadAbortException) {}
#endif
            catch (ObjectDisposedException) {}
            catch (Exception e)
            {
                HandleDisconnect(e);
            }
            finally
            {
                await reader.CompleteAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Watches responses for the connection's bucket state. Once a bucket has been selected, a NO_BUCKET
        /// response means the server no longer associates this connection with it. The KV error map marks
        /// NO_BUCKET as conn-state-invalidated, so the connection must be dropped; the pool's replacement
        /// selects the bucket again.
        /// </summary>
        private void TrackBucketState(ReadOnlySpan<byte> response)
        {
            var status = (ResponseStatus) ByteConverter.ToInt16(response.Slice(HeaderOffsets.Status), true);
            if ((OpCode) response[HeaderOffsets.Opcode] == OpCode.SelectBucket)
            {
                if (status == ResponseStatus.Success)
                {
                    _bucketSelected = true;
                }
            }
            else if (status == ResponseStatus.BucketNotConnected && _bucketSelected && !IsDead)
            {
                _logger.LogDebug(
                    "Connection {cid} received NO_BUCKET after selecting a bucket; closing it so it can be replaced.",
                    ContextId);
                SetEnding(KvConnectionEnding.Unexpected("NO_BUCKET (0x08) after select bucket"));

                // Graceful: IsDead is set at once so nothing new is sent here, while responses to operations
                // already in flight are still received and handled normally.
                _ = CloseAsync(InvalidatedCloseTimeout).AsTask();
            }
        }

        /// <summary>
        /// Passes a request of the server to <see cref="OnServerRequest"/> and frees its buffer. An error of the
        /// handler is logged and the connection stays open, as it does not affect the operations in flight.
        /// </summary>
        internal void HandleServerRequest(SlicedMemoryOwner<byte> request)
        {
            try
            {
                OnServerRequest?.Invoke(request.Memory);
            }
            catch (Exception ex)
            {
                LogServerRequestFailed(ex, ContextId);
            }
            finally
            {
                request.Dispose();
            }
        }

        [LoggerMessage(1, LogLevel.Warning, "Handling a request of the server on connection {cid} failed")]
        private partial void LogServerRequestFailed(Exception exception, string cid);

        /// <summary>
        /// Parses the received data checking the buffer to see if a completed response has arrived.
        /// If it has, the operation is copied to a new, complete buffer and true is returned.
        /// </summary>
        internal bool TryReadOperation(ref ReadOnlySequence<byte> buffer, out SlicedMemoryOwner<byte> operationResponse)
        {
            if (buffer.Length < HeaderOffsets.HeaderLength)
            {
                // Not enough data to read the body length from the header
                operationResponse = default;
                return false;
            }

            var responseSize = ReadResponseSize(in buffer);
            if (buffer.Length < responseSize)
            {
                // Insufficient data, keep filling the buffer
                operationResponse = default;
                return false;
            }

            // Slice to get operationBuffer, which is just the operation
            // And slice the original buffer to start after this operation,
            // we pass this back by ref so it's ready for the next operation

            var position = buffer.GetPosition(responseSize);
            var operationBuffer = buffer.Slice(0, position);
            buffer = buffer.Slice(position);

            // Copy the response to a separate, contiguous memory buffer

#if NET6_0_OR_GREATER
            operationResponse = MemoryPool<byte>.Shared.RentAndSlice(responseSize);
#else
            operationResponse = OperationResponseMemoryPool.Instance.RentAndSlice(responseSize);
#endif
            try
            {
                operationBuffer.CopyTo(operationResponse.Memory.Span);
                return true;
            }
            catch
            {
                // Cleanup the memory in case of exception
                operationResponse.Dispose();
                throw;
            }
        }

        internal static int ReadResponseSize(in ReadOnlySequence<byte> buffer)
        {
            var responseSize = HeaderOffsets.HeaderLength;

            var firstSpan = buffer.GetFirstSpan();
            if (firstSpan.Length >= HeaderOffsets.BodyLength + sizeof(int))
            {
                // This is the common fast path where the first 12 bytes are all in the first segment of the sequence.
                // Slicing a span with no length parameter is significantly faster than slicing a sequence.

                responseSize += ByteConverter.ToInt32(firstSpan.Slice(HeaderOffsets.BodyLength));
            }
            else
            {
                var sizeSegment = buffer.Slice(HeaderOffsets.BodyLength, sizeof(int));
                if (sizeSegment.IsSingleSegment)
                {
                    // Less likely is the case where the first 12 bytes contain a split across segments but
                    // the body length in bytes 9-12 is in a single segment.

                    responseSize += ByteConverter.ToInt32(sizeSegment.GetFirstSpan());
                }
                else
                {
                    // Least likely is the split across segments is in the body length itself.

                    Span<byte> tempSpan = stackalloc byte[sizeof(int)];

                    sizeSegment.CopyTo(tempSpan);

                    responseSize += ByteConverter.ToInt32(tempSpan);
                }
            }

            return responseSize;
        }

        //our receive thread will always find out immediately when connection closes
        //we can easily catch the spots that mean connection was closed from the other
        //side and attach handling here
        private void HandleDisconnect(Exception? exception)
        {
            if (exception != null && Volatile.Read(ref _disposed) == 0)
            {
                //you might throw an event here to be handled by owner of this class, or can implement reconnect directly here etc...
                _logger.LogDebug(exception, "Handling disconnect for connection {cid}", ContextId);
            }

            // RFC 0087: the stream ended with no error, so the server closed it.
            SetEnding(exception is null ? KvConnectionEnding.ClosedByServer : KvConnectionEnding.Error(exception));

            //in any case the current socket object should be closed, all states in flight released etc.
            Close();
        }

        /// <inheritdoc />
        public TimeSpan IdleTime => _stopwatch.Elapsed;

        public string RemoteHost => _remoteHostString;

        public string LocalHost => _localHostString;

        /// <inheritdoc />
        public Action<ReadOnlyMemory<byte>>? OnServerRequest { get; set; }

        /// <summary>
        /// Test seam, always null in production: invoked in the receive loop after a state has taken a response's
        /// buffer, so a test can fail that point and check that the buffer stays with the operation.
        /// </summary>
        /// <remarks>
        /// A property, not a field: signed builds have no InternalsVisibleTo, so nothing in the assembly assigns it,
        /// and an unassigned field is error CS0649 there.
        /// </remarks>
        internal Action? AfterStateCompletedForTests { get; set; }

        private void UpdateLastActivity()
        {
            _stopwatch.Restart();
        }

        public void Close()
        {
            // Close is the single funnel for connection teardown; CloseAsync always ends here. Untracking
            // eagerly keeps the diagnostics registry sized to the number of live connections rather than
            // the number ever created, which matters because the pool scale controller cycles connections
            // continuously under a bursty workload.
            _connections.Remove(_trackingId);

            // set _closing just in case Close() was called before CloseAsync
            Interlocked.Exchange(ref _closing, 1);

            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                LogEnding();
                _logger.LogDebug("Closing connection {cid}", ContextId);

                try
                {
                    _stream?.Close();
                }
                catch (Exception e)
                {
                    _logger.LogInformation(e, "Closing the stream of connection {cid} failed", ContextId);
                }
                finally
                {
                    _stream?.Dispose();
                }

                _statesInFlight.Dispose();

                EndpointState = EndpointState.Disconnected;

                _closedCts.Cancel();
            }
            else
            {
                _logger.LogDebug("Close called on already closed connection {cid}", ContextId);
            }
        }

        /// <inheritdoc />
        public async ValueTask CloseAsync(TimeSpan timeout)
        {
            _logger.LogDebug("CloseAsync called on {cid} with timeout {timeout}", ContextId, timeout);
            if (Volatile.Read(ref _disposed) > 0)
            {
                return;
            }

            if (Interlocked.Exchange(ref _closing, 1) == 0)
            {
                // The connection is dead from here, so it has ended, and its owner can replace it while the
                // operations in flight drain.
                LogEnding();
                _closedCts.Cancel();

                _logger.LogDebug(
                    "Closing connection {cid}, waiting {timeout} for {count} in-flight operations to complete.",
                    ContextId, timeout, _statesInFlight.Count);

                try
                {
                    await _statesInFlight.WaitForAllOperationsAsync(timeout).ConfigureAwait(false);
                    // if we are racing with close, we can bail out here
                    if (Volatile.Read(ref _disposed) > 0)
                    {
                        _logger.LogDebug("Close called while CloseAsync was waiting on operations on connection {cid}", ContextId);
                        return;
                    }

                    Debug.Assert(_statesInFlight.Count == 0,
                            $"Expect no in-flight operations on {ContextId}");

                    _logger.LogDebug(
                        "In-flight operations are complete on connection {cid}, proceeding to close.",
                        ContextId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Error waiting for all operations to gracefully complete before connection close.");
                }

                EndpointState = EndpointState.Disconnecting;

                Close();
            }
            else
            {
                _logger.LogDebug("CloseAsync already called on {cid}", ContextId);
            }
        }

        public void Dispose() => Close();

        /// <inheritdoc />
        public void OnReady(KvReadyConnection ready)
        {
            Interlocked.Exchange(ref _ready, ready);

            // The connection can die between select bucket and here. Its end was not logged then, as it was not yet
            // ready, so log it now. Both sides use a full fence, so at least one of them logs it.
            if (IsDead)
            {
                LogEnding();
            }
        }

        /// <inheritdoc />
        public void SetEnding(KvConnectionEnding ending) => Interlocked.CompareExchange(ref _ending, ending, null);

        /// <inheritdoc />
        public KvConnectionEnding? Ending => Volatile.Read(ref _ending);

        /// <summary>
        /// Logs the end of the connection once, when it becomes dead, if it was ready for operations.
        /// </summary>
        private void LogEnding()
        {
            // Not ready yet: OnReady logs the end when it finds the connection dead.
            if (Volatile.Read(ref _ready) is not { } ready || Interlocked.Exchange(ref _endLogged, 1) != 0)
            {
                return;
            }

            KvConnectLog.Ended(ready, this, Volatile.Read(ref _ending) ?? KvConnectionEnding.ClosedBySdk);
        }

        /// <inheritdoc />
        public void AddTags(IRequestSpan span)
        {
            if (span.CanWrite)
            {
                span.SetAttribute(InnerRequestSpans.DispatchSpan.Attributes.LocalHostname, _localHostString);
                span.SetAttribute(InnerRequestSpans.DispatchSpan.Attributes.LocalPort, _localPortString);
                span.SetAttribute(InnerRequestSpans.DispatchSpan.Attributes.RemoteHostname, _logicalRemoteHostname);
                span.SetAttribute(InnerRequestSpans.DispatchSpan.Attributes.RemotePort, _remotePortString);
                span.SetAttribute(InnerRequestSpans.DispatchSpan.Attributes.NetworkPeerAddress, _remoteHostString);
                span.SetAttribute(InnerRequestSpans.DispatchSpan.Attributes.NetworkPeerPort, _remotePortString);
                span.SetAttribute(InnerRequestSpans.DispatchSpan.Attributes.LocalId, ContextId);
            }
        }
    }
}


/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2021 Couchbase, Inc.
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
