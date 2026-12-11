using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Authentication;
using Couchbase.Core.IO.Authentication.Authenticators;
using Couchbase.Core.IO.Compression;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Operations.Authentication;
using Couchbase.Core.IO.Operations.Errors;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Logging;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using BucketNotFoundException = Couchbase.Management.Buckets.BucketNotFoundException;

namespace Couchbase.Core.IO.Connections
{
    /// <summary>
    /// Prepares a new KV connection of a node. It runs HELLO, gets the error map and the SASL mechanism list,
    /// authenticates, sets the push hook and selects the bucket. It also authenticates an existing connection again.
    /// </summary>
    internal sealed partial class KvConnectionInitializer : IConnectionInitializer
    {
        private readonly IKvHandshakeNode _node;
        private readonly ClusterOptions _clusterOptions;
        private readonly ITypeTranscoder _transcoder;
        private readonly Func<ICompressionAlgorithm> _getCompressionAlgorithm;
        private readonly ObjectPool<OperationBuilder> _operationBuilderPool;
        private readonly ISaslMechanismFactory _saslMechanismFactory;
        private readonly IRequestTracer _tracer;
        private readonly ILogger<KvConnectionInitializer> _logger;
        private readonly Redactor _redactor;
        private readonly Func<TimeProvider> _getTimeProvider;

        // 1 while the node refuses the bucket, so the refusal is logged at error once per outage.
        private int _bucketRefused;

        internal KvConnectionInitializer(IKvHandshakeNode node, ClusterOptions clusterOptions,
            ITypeTranscoder transcoder, Func<ICompressionAlgorithm> getCompressionAlgorithm,
            ObjectPool<OperationBuilder> operationBuilderPool,
            ISaslMechanismFactory saslMechanismFactory, IRequestTracer tracer, ILogger<KvConnectionInitializer> logger,
            Redactor redactor, Func<TimeProvider> getTimeProvider)
        {
            _node = node;
            _clusterOptions = clusterOptions;
            _transcoder = transcoder;
            _getCompressionAlgorithm = getCompressionAlgorithm;
            _operationBuilderPool = operationBuilderPool;
            _saslMechanismFactory = saslMechanismFactory;
            _tracer = tracer;
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _redactor = redactor;
            _getTimeProvider = getTimeProvider;
        }

        /// <inheritdoc />
        public HostEndpointWithPort EndPoint => _node.EndPoint;

        private async Task<ErrorMap> GetErrorMap(IConnection connection, IRequestSpan span, CancellationToken cancellationToken = default)
        {
            using var childSpan = span.ChildSpan(OuterRequestSpans.ServiceSpan.Internal.GetErrorMap);
            using var errorMapOp = new GetErrorMap
            {
                Transcoder = _transcoder,
                OperationBuilderPool = _operationBuilderPool,
                Opaque = SequenceGenerator.GetNext(),
                Span = childSpan
            };

            return await InternalOperationExecutor.ExecuteAsync(connection, errorMapOp,
                _node.ExecuteOp,
                static (_, op, _) => new ErrorMap(op.GetValue()),
                _redactor,
                _clusterOptions.KvConnectTimeout,
                cancellationToken)
                .ConfigureAwait(false);
        }

        private async Task<string> GetSaslMechanisms(IConnection connection, IRequestSpan span, CancellationToken cancellationToken = default)
        {
            using var childSpan = span.ChildSpan(OuterRequestSpans.ServiceSpan.Internal.SaslListMechs);
            using var saslListOp = new SaslList
            {
                // SASL_LIST_MECHS returns a raw space-delimited string (e.g. "SCRAM-SHA512 SCRAM-SHA256 PLAIN"),
                // so it must not be JSON-decoded by the global transcoder.
                Transcoder = new RawStringTranscoder(InternalSerializationContext.DefaultTypeSerializer),
                OperationBuilderPool = _operationBuilderPool,
                Opaque = SequenceGenerator.GetNext(),
                Span = childSpan
            };

            return await InternalOperationExecutor.ExecuteAsync(connection, saslListOp,
                _node.ExecuteOp,
                // The list comes from a server that has not proved who it is, and error messages quote it.
                static (_, op, _) => SaslMechanismBase.SafeServerReply(op.GetValue()),
                _redactor,
                _clusterOptions.KvConnectTimeout,
                cancellationToken)
                .ConfigureAwait(false);
        }

        private async Task<ServerFeatures[]> Hello(IConnection connection, IRequestSpan span, CancellationToken cancellationToken = default)
        {
            var features = new List<ServerFeatures>
            {
                IO.Operations.ServerFeatures.SelectBucket,
                IO.Operations.ServerFeatures.AlternateRequestSupport,
                IO.Operations.ServerFeatures.SynchronousReplication,
                IO.Operations.ServerFeatures.SubdocXAttributes,
                IO.Operations.ServerFeatures.XError,
                IO.Operations.ServerFeatures.PreserveTtl,
                IO.Operations.ServerFeatures.JSON,
                IO.Operations.ServerFeatures.SubDocReplicaRead,
                IO.Operations.ServerFeatures.SubdocBinaryXattr,
                IO.Operations.ServerFeatures.Collections
            };

            if (_clusterOptions.Experiments.EnablePushConfig)
            {
                features.Add(IO.Operations.ServerFeatures.ClustermapChangeNotification);
                features.Add(IO.Operations.ServerFeatures.ClustermapChangeNotificationBrief);
                features.Add(IO.Operations.ServerFeatures.Duplex);
                features.Add(IO.Operations.ServerFeatures.GetClusterConfigWithKnownVersion);
                features.Add(IO.Operations.ServerFeatures.DedupeNotMyVbucketClustermap);
            }

            if (_clusterOptions.EnableMutationTokens)
            {
                features.Add(IO.Operations.ServerFeatures.MutationSeqno);
            }

            if (_clusterOptions.EnableOperationDurationTracing)
            {
                features.Add(IO.Operations.ServerFeatures.ServerDuration);
            }

            if (_clusterOptions.UnorderedExecutionEnabled)
            {
                features.Add(IO.Operations.ServerFeatures.UnorderedExecution);
            }

            if (_clusterOptions.Compression)
            {
                switch (_getCompressionAlgorithm().Algorithm)
                {
                    case CompressionAlgorithm.Snappy:
                        features.Add(IO.Operations.ServerFeatures.SnappyCompression);
                        //only negotiate when snappy enabled
                        features.Add(IO.Operations.ServerFeatures.SnappyEverywhere);
                        break;
                }
            }

            using var childSpan = span.ChildSpan(OuterRequestSpans.ServiceSpan.Internal.Hello);
            using var heloOp = new Hello
            {
                Key = Core.IO.Operations.Hello.BuildHelloKey(connection.ConnectionId),
                Content = features.ToArray(),
                Transcoder = _transcoder,
                OperationBuilderPool = _operationBuilderPool,
                Opaque = SequenceGenerator.GetNext(),
                Span = childSpan,
            };

            return await InternalOperationExecutor.ExecuteAsync(connection, heloOp,
                _node.ExecuteOp,
                static (status, op, _) =>
                {
                    //A failed HELO used to be swallowed: the status was discarded here, GetValue()
                    //returned null on anything but success, and the caller quietly assigned
                    //ServerFeatureSet.Empty. The connection then stayed in the pool with no
                    //negotiated features while still being framed as though it had them, which is
                    //how a rejected HELO produces corrupted document keys. There is no usable
                    //connection without a HELO, so fail it.
                    if (status != ResponseStatus.Success)
                    {
                        ThrowHelper.ThrowHelloFailedException(status);
                    }

                    return op.GetValue();
                },
                _redactor,
                _clusterOptions.KvConnectTimeout,
                cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task InitializeConnectionAsync(IConnection connection, CancellationToken cancellationToken = default)
        {
            if (_node.IsDisposed)
            {
                // A disposed node must not authenticate or select a bucket on a new connection.
                ThrowHelper.ThrowSocketNotAvailableException(nameof(ClusterNode));
            }

            LogConnectionInitialization(_redactor.SystemData(_node.EndPoint));
            using var rootSpan = _tracer.KvRootSpan("initialize_connection");

            // The pool gives the whole connect attempt one KvConnectTimeout deadline through cancellationToken
            // (RFC 0059), so each step can use the time that remains. The step limits below only bound a call made
            // outside a pool.
            using (var ctp = CancellationTokenPairSource.FromTimeout(_clusterOptions.KvConnectTimeout,
                       cancellationToken))
            {
                var serverFeatureList = await Hello(connection, rootSpan, ctp.TokenPair).ConfigureAwait(false);
                connection.ServerFeatures = serverFeatureList != null
                    ? new ServerFeatureSet(serverFeatureList)
                    : ServerFeatureSet.Empty;
                _node.SetServerFeatures(connection.ServerFeatures);

                #if DEBUG
                _logger.LogDebug("{Features}", connection.ServerFeatures.ToString());
                #endif
            }

            using (var ctp = CancellationTokenPairSource.FromTimeout(_clusterOptions.KvConnectTimeout,
                       cancellationToken))
            {
                _node.ErrorMap = await GetErrorMap(connection, rootSpan, ctp.TokenPair).ConfigureAwait(false);
            }

            // Use the authenticator to handle KV authentication
            var authenticator = _clusterOptions.GetEffectiveAuthenticator();

            // Validate authenticator supports current TLS mode
            if (_clusterOptions.EffectiveEnableTls && !authenticator.SupportsTls)
            {
                throw new AuthenticationFailureException(
                    $"Authenticator {authenticator.GetType().Name} does not support TLS connections");
            }

            if (!_clusterOptions.EffectiveEnableTls && !authenticator.SupportsNonTls)
            {
                throw new AuthenticationFailureException(
                    $"Authenticator {authenticator.GetType().Name} requires TLS connections");
            }

            // Pre-fetch and cache the server's SASL mechanism list on non-TLS connections so the
            // authenticator can negotiate the strongest mutually-supported SCRAM mechanism without an
            // extra round-trip per auth. TLS connections use PLAIN without negotiation, so we skip it.
            // Decided from the connection itself, as the SASL mechanism factory does, so the two agree.
            if (!connection.IsSecure)
            {
                using var ctp = CancellationTokenPairSource.FromTimeout(_clusterOptions.KvConnectTimeout,
                    cancellationToken);
                connection.SupportedSaslMechanisms =
                    await GetSaslMechanisms(connection, rootSpan, ctp.TokenPair).ConfigureAwait(false);
            }

            await authenticator.AuthenticateKvConnectionAsync(
                connection,
                _saslMechanismFactory,
                cancellationToken
            ).ConfigureAwait(false);

            //Callback for the case where the server sends a CMCN to the client; this is raised in the
            //MultiplexingConnection when it detects that the request has come from the server.
            connection.OnClusterMapChangeNotification += _node.HandleClusterMapChangeNotification;

            rootSpan.Dispose();
        }

        public async Task SelectBucketAsync(IConnection connection, string bucketName, CancellationToken cancellationToken = default)
        {
            try
            {
                using var rootSpan = _tracer.KvRootSpan(OuterRequestSpans.ServiceSpan.Internal.SelectBucket);
                using var selectBucketOp = new SelectBucket
                {
                    Transcoder = _transcoder,
                    OperationBuilderPool = _operationBuilderPool,
                    Key = bucketName,
                    Span = rootSpan,
                };

                await InternalOperationExecutor.ExecuteAsync(connection, selectBucketOp,
                    _node.ExecuteOp,
                    static (status, op, redactor) =>
                    {
                        if (status != ResponseStatus.Success)
                        {
                            throw status.CreateException(op, op.Key, redactor);
                        }

                        return (object) null; // We don't need the return value
                    },
                    _redactor,
                    _clusterOptions.KvConnectTimeout,
                    cancellationToken)
                    .ConfigureAwait(false);

                Volatile.Write(ref _bucketRefused, 0);
            }
            catch (DocumentNotFoundException e)
            {
                // KeyNotFound means the node does not serve the bucket, for example a new node in its first moments.
                // Use the synchronous dispose as we don't need to wait for in-flight operations to complete.
                connection.Dispose();

                // Each later connect meets the same refusal while the node refuses, so only the first one is an error.
                if (Interlocked.Exchange(ref _bucketRefused, 1) == 0)
                {
                    LogCouldNotSelectBucket(_redactor.MetaData(bucketName));
                }
                else
                {
                    LogBucketStillRefused(_redactor.MetaData(bucketName));
                }

                throw new BucketNotFoundException(bucketName, e);
            }
        }

        internal async Task ReauthenticateConnectionAsync(IConnection connection, IAuthenticator authenticator, CancellationToken cancellationToken)
        {
            try
            {
                LogReauthenticatingConnection(connection.ContextId, _redactor.SystemData(_node.EndPoint));

                // Reauthentication is a request on an open connection, so KvTimeout bounds it, on the cluster clock.
                using (var ctp = CancellationTokenPairSource.FromTimeout(_getTimeProvider(),
                           _clusterOptions.KvTimeout, cancellationToken))
                {
                    await authenticator.AuthenticateKvConnectionAsync(
                        connection,
                        _saslMechanismFactory,
                        ctp.TokenPair
                    ).ConfigureAwait(false);
                }

                LogReauthenticationSucceeded(connection.ContextId, _redactor.SystemData(_node.EndPoint));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Re-auth was cancelled, don't dispose the connection
                throw;
            }
            catch (Exception ex)
            {
                // Re-authentication is best-effort. If it fails, log and close the connection gracefully.
                // The connection pool will create a new connection to replace it
                LogReauthenticationFailed(ex, connection.ContextId, _redactor.SystemData(_node.EndPoint));

                _ = connection.CloseAsync(TimeSpan.FromMinutes(1)).AsTask();
            }
        }

        #region Logging

        [LoggerMessage(1, LogLevel.Debug, "Starting connection initialization on server {endpoint}.")]
        private partial void LogConnectionInitialization(Redacted<HostEndpointWithPort> endpoint);

        [LoggerMessage(LoggingEvents.BootstrapEvent, LogLevel.Error, "The Bucket [{bucketName}] could not be selected. Either it does not exist, " +
                                                                     "is unavailable or the node itself does not have the Data service enabled.")]
        private partial void LogCouldNotSelectBucket(Redacted<string> bucketName);

        [LoggerMessage(301, LogLevel.Debug, "Re-authenticating connection {connectionId} on {endpoint}.")]
        private partial void LogReauthenticatingConnection(string connectionId, Redacted<HostEndpointWithPort> endpoint);

        [LoggerMessage(302, LogLevel.Debug, "Re-authentication succeeded for connection {connectionId} on {endpoint}.")]
        private partial void LogReauthenticationSucceeded(string connectionId, Redacted<HostEndpointWithPort> endpoint);

        [LoggerMessage(303, LogLevel.Warning, "Re-authentication failed for connection {connectionId} on {endpoint}. Connection will be disposed.")]
        private partial void LogReauthenticationFailed(Exception ex, string connectionId, Redacted<HostEndpointWithPort> endpoint);

        [LoggerMessage(400, LogLevel.Debug, "The Bucket [{bucketName}] could still not be selected.")]
        private partial void LogBucketStillRefused(Redacted<string> bucketName);

        #endregion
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
