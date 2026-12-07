#if NETCOREAPP3_1_OR_GREATER
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Logging;
using Couchbase.Core.Retry;
using Couchbase.KeyValue;
using Couchbase.KeyValue.RangeScan;
using Couchbase.KeyValue.ZoneAware;
using Couchbase.Management.Query;
using Couchbase.Protostellar.KV.V1;
using Couchbase.Stellar.Core;
using Couchbase.Stellar.Core.Retry;
using Couchbase.Stellar.Management.Query;
using Couchbase.Stellar.Util;
using Couchbase.Utils;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ExistsRequest = Couchbase.Protostellar.KV.V1.ExistsRequest;
using GetAndLockRequest = Couchbase.Protostellar.KV.V1.GetAndLockRequest;
using GetAndTouchRequest = Couchbase.Protostellar.KV.V1.GetAndTouchRequest;
using GetRequest = Couchbase.Protostellar.KV.V1.GetRequest;
using InsertRequest = Couchbase.Protostellar.KV.V1.InsertRequest;
using LookupInRequest = Couchbase.Protostellar.KV.V1.LookupInRequest;
using MutateInRequest = Couchbase.Protostellar.KV.V1.MutateInRequest;
using MutationToken = Couchbase.Core.MutationToken;
using RemoveRequest = Couchbase.Protostellar.KV.V1.RemoveRequest;
using ReplaceRequest = Couchbase.Protostellar.KV.V1.ReplaceRequest;
using TouchRequest = Couchbase.Protostellar.KV.V1.TouchRequest;
using UnlockRequest = Couchbase.Protostellar.KV.V1.UnlockRequest;
using UpsertRequest = Couchbase.Protostellar.KV.V1.UpsertRequest;

namespace Couchbase.Stellar.KeyValue;

#nullable enable

internal class StellarCollection : ICouchbaseCollection, IBinaryCollection
{
    private readonly StellarCollectionQueryIndexManager _stellarCollectionQueryIndexes;
    private readonly StellarScope _stellarScope;
    private readonly StellarCluster _stellarCluster;
    private readonly KvService.KvServiceClient _kvClient;
    private readonly string _scopeName;
    private readonly string _bucketName;
    private readonly IRetryOrchestrator _retryHandler;
    private readonly ILogger<StellarCollection> _logger;
    private readonly IRedactor _redactor;

    private const string DefaultCollectionName = "_default";

    public StellarCollection(string collectionName, StellarScope stellarScope, StellarCluster stellarCluster)
    {
        Name = collectionName;
        IsDefaultCollection = Name == DefaultCollectionName;
        _stellarScope = stellarScope;
        _stellarCluster = stellarCluster;
        _kvClient = new KvService.KvServiceClient(_stellarCluster.CallInvoker);
        _bucketName = _stellarScope.Bucket.Name;
        _scopeName = _stellarScope.Name;
        _stellarCollectionQueryIndexes = new StellarCollectionQueryIndexManager(stellarCluster.QueryIndexes, _bucketName, _scopeName, Name);
        _retryHandler = stellarCluster.RetryHandler;
        _logger = new Logger<StellarCollection>(stellarCluster.ClusterOptions.Logging ?? NullLoggerFactory.Instance);
        _redactor = new Redactor(stellarCluster.ClusterOptions);
    }

    public uint? Cid =>
        throw ThrowHelper.ThrowFeatureNotAvailableException(nameof(Cid), "Protostellar");

    public string Name { get; }

    public IScope Scope => _stellarScope;

    public IBinaryCollection Binary => this;

    public bool IsDefaultCollection { get; }

    public bool SubdocAccessDeleted => false;

    public ICollectionQueryIndexManager QueryIndexes => _stellarCollectionQueryIndexes;

    public async Task<IExistsResult> ExistsAsync(string id, ExistsOptions? options = null)
    {
        _stellarCluster.ThrowIfBootStrapFailed();

        var opts = options?.AsReadOnly() ?? ExistsOptions.DefaultReadOnly;
        using var childSpan = TraceSpan(OuterRequestSpans.ServiceSpan.Kv.GetMetaExists, opts.RequestSpan);
        var request = KeyedRequest<ExistsRequest>(id);

        var stellarRequest = new StellarRequest
        {
            Idempotent = true,
            Token = opts.Token,
            Timeout = opts.Timeout ?? _stellarCluster.ClusterOptions.KvTimeout
        };
        stellarRequest.SetMetrics(OuterRequestSpans.ServiceSpan.Kv.Name, OuterRequestSpans.ServiceSpan.Kv.GetMetaExists, childSpan, _bucketName, _scopeName, Name);
        var response = await _retryHandler.RetryAsync(GrpcCall, stellarRequest).ConfigureAwait(false);
        return new ExistsResult(Exists: response.Result, Cas: response.Cas);

        async Task<ExistsResponse> GrpcCall()
        {
            return await _kvClient.ExistsAsync(request, _stellarCluster.GrpcCallOptions(stellarRequest.RemainingTimeout, opts.Token)).ConfigureAwait(false);
        }
    }

    public IEnumerable<Task<IGetReplicaResult>> GetAllReplicasAsync(string id, GetAllReplicasOptions? options = null)
    {
        // No retry, by design (NCBC-3626, Won't Fix): the caller retries.
        _stellarCluster.ThrowIfBootStrapFailed();

        var opts = options?.AsReadOnly() ?? GetAllReplicasOptions.DefaultReadOnly;
        using var childSpan = TraceSpan(OuterRequestSpans.ServiceSpan.Kv.GetAllReplicas, opts.RequestSpan);
        var request = KeyedRequest<GetAllReplicasRequest>(id);
        var transcoder = opts.Transcoder ?? _stellarCluster.TypeTranscoder;

        var response = _kvClient.GetAllReplicas(request,
            _stellarCluster.GrpcCallOptions(opts.Timeout ?? _stellarCluster.ClusterOptions.KvTimeout, opts.Token));

        IEnumerable<Task<IGetReplicaResult>> results = response.ResponseStream
            .ReadAllAsync()
            .Select(replicaResult =>
                Task.FromResult(replicaResult.AsGetReplicaResult(transcoder)))
            .ToBlockingEnumerable();

        return results;
    }

    public IAsyncEnumerable<IGetReplicaResult> GetAllReplicasStreamAsync(string id, GetAllReplicasOptions? options = null)
    {
        var opts = options?.AsReadOnly() ?? GetAllReplicasOptions.DefaultReadOnly;

        // The gateway picks the nodes to read and the request cannot name a server group, so a
        // read preference cannot be honoured. Reject it rather than read every group.
        if (opts.ReadPreference != InternalReadPreference.NoPreference)
        {
            throw ThrowHelper.ThrowFeatureNotAvailableException(nameof(ReadPreference), "Protostellar");
        }

        // No retry, by design (NCBC-3626, Won't Fix): the caller retries.
        _stellarCluster.ThrowIfBootStrapFailed();

        return GetAllReplicasStreamCoreAsync(id, opts);
    }

    private async IAsyncEnumerable<IGetReplicaResult> GetAllReplicasStreamCoreAsync(string id, GetAllReplicasOptions.ReadOnly opts,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var childSpan = TraceSpan(OuterRequestSpans.ServiceSpan.Kv.GetAllReplicas, opts.RequestSpan);
        var request = KeyedRequest<GetAllReplicasRequest>(id);
        var transcoder = opts.Transcoder ?? _stellarCluster.TypeTranscoder;

        // The per-call timeout, or the cluster's KV timeout if none is set.
        var timeout = opts.Timeout ?? _stellarCluster.ClusterOptions.KvTimeout;

        // Either the options token or the token passed to the enumerator, such as by
        // WithCancellation, cancels the call.
        var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(opts.Token, cancellationToken);
        try
        {
            var token = linkedSource.Token;

            using var response = _kvClient.GetAllReplicas(request,
                _stellarCluster.GrpcCallOptions(timeout, token));

            // Only used to map an error to an SDK exception. The call is not retried (NCBC-3626).
            var stellarRequest = new StellarRequest
            {
                Idempotent = true,
                Token = token,
                Timeout = timeout
            };

            // Enumerated by hand, so that a cancel can be given the caller's token: a catch cannot
            // enclose a yield.
            var results = ReadReplicaStreamAsync(response.ResponseStream, transcoder, id,
                    e => _retryHandler is StellarRetryHandler handler
                        ? handler.MapMidStreamException(e, stellarRequest)
                        : e,
                    token)
                .GetAsyncEnumerator(token);
            try
            {
                while (true)
                {
                    bool hasNext;
                    try
                    {
                        hasNext = await results.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException e) when (e.NeedsCallerToken(opts.Token, cancellationToken))
                    {
                        throw e.WithCallerToken(opts.Token, cancellationToken);
                    }

                    if (!hasNext)
                    {
                        yield break;
                    }

                    yield return results.Current;
                }
            }
            finally
            {
                await results.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            linkedSource.CancelAndDispose();
        }
    }

    /// <summary>
    /// Yields the results in the order the gateway streams them. The gateway sends every read that
    /// succeeds and then, if any read failed, ends the stream with that read's error. A missing
    /// document ends it with NOT_FOUND: like the classic stream, which leaves out a failed read,
    /// that ends the stream rather than faulting it. Any other error is mapped and thrown.
    /// </summary>
    internal async IAsyncEnumerable<IGetReplicaResult> ReadReplicaStreamAsync(
        IAsyncStreamReader<GetAllReplicasResponse> stream,
        ITypeTranscoder transcoder,
        string id,
        Func<Exception, Exception> mapError,
        [EnumeratorCancellation] CancellationToken token)
    {
        while (true)
        {
            bool hasNext;
            try
            {
                hasNext = await stream.MoveNext(token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is RpcException || StellarRetryHandler.IsTransientTransportException(e))
            {
                token.ThrowIfCancellationRequested();

                var mapped = mapError(e);
                if (mapped is not DocumentNotFoundException)
                {
                    throw mapped;
                }

                _logger.LogDebug(mapped, "A read for GetAllReplicasStreamAsync of [{Id}] found no document, which ends the stream.",
                    _redactor.UserData(id));
                yield break;
            }

            if (!hasNext)
            {
                yield break;
            }

            yield return stream.Current.AsGetReplicaResult(transcoder);
        }
    }

    public async Task<IGetResult> GetAndLockAsync(string id, TimeSpan expiry, GetAndLockOptions? options = null)
    {
        _stellarCluster.ThrowIfBootStrapFailed();

        var opts = options?.AsReadOnly() ?? GetAndLockOptions.DefaultReadOnly;
        using var childSpan = TraceSpan(OuterRequestSpans.ServiceSpan.Kv.GetAndLock, opts.RequestSpan);
        var transcoder = opts.Transcoder ?? _stellarCluster.TypeTranscoder;

        var request = KeyedRequest<GetAndLockRequest>(id);
        request.LockTimeSecs = expiry.ToTtl();
        if (_stellarCluster.IsCompressionEnabled)
        {
            request.Compression = CompressionEnabled.Optional;
        }

        var stellarRequest = new StellarRequest
        {
            Idempotent = true,
            ReadOnly = false, // acquires a lock
            Token = opts.Token,
            Timeout = opts.Timeout ?? _stellarCluster.ClusterOptions.KvTimeout
        };
        stellarRequest.SetMetrics(OuterRequestSpans.ServiceSpan.Kv.Name, OuterRequestSpans.ServiceSpan.Kv.GetAndLock, childSpan, _bucketName, _scopeName, Name);
        var response = await _retryHandler.RetryAsync(GrpcCall, stellarRequest).ConfigureAwait(false);
        return response.AsGetResult(transcoder, _stellarCluster.IsCompressionEnabled ? _stellarCluster.OperationCompressor : null, childSpan);

        async Task<GetAndLockResponse> GrpcCall()
        {
            return await _kvClient.GetAndLockAsync(request, _stellarCluster.GrpcCallOptions(stellarRequest.RemainingTimeout, opts.Token)).ConfigureAwait(false);
        }
    }

    public async Task<IGetResult> GetAndTouchAsync(string id, TimeSpan expiry, GetAndTouchOptions? options = null)
    {
        _stellarCluster.ThrowIfBootStrapFailed();

        var opts = options?.AsReadOnly() ?? GetAndTouchOptions.DefaultReadOnly;
        var transcoder = opts.Transcoder ?? _stellarCluster.TypeTranscoder;

        using var childSpan = TraceSpan(OuterRequestSpans.ServiceSpan.Kv.GetAndTouch, opts.RequestSpan);

        var request = KeyedRequest<GetAndTouchRequest>(id);
        request.ExpiryTime = Timestamp.FromDateTime(expiry.FromNow());
        if (_stellarCluster.IsCompressionEnabled)
        {
            request.Compression = CompressionEnabled.Optional;
        }

        var stellarRequest = new StellarRequest
        {
            Idempotent = true,
            ReadOnly = false, // updates the document expiry
            Token = opts.Token,
            Timeout = opts.Timeout ?? _stellarCluster.ClusterOptions.KvTimeout
        };
        stellarRequest.SetMetrics(OuterRequestSpans.ServiceSpan.Kv.Name, OuterRequestSpans.ServiceSpan.Kv.GetAndTouch, childSpan, _bucketName, _scopeName, Name);
        var response = await _retryHandler.RetryAsync(GrpcCall, stellarRequest).ConfigureAwait(false);
        return response.AsGetResult(transcoder, _stellarCluster.IsCompressionEnabled ? _stellarCluster.OperationCompressor : null, childSpan);

        async Task<GetAndTouchResponse> GrpcCall()
        {
            return await _kvClient.GetAndTouchAsync(request, _stellarCluster.GrpcCallOptions(stellarRequest.RemainingTimeout, opts.Token)).ConfigureAwait(false);
        }
    }

    public Task<IGetReplicaResult> GetAnyReplicaAsync(string id, GetAnyReplicaOptions? options = null)=>
        throw ThrowHelper.ThrowFeatureNotAvailableException(nameof(GetAllReplicasAsync), "Protostellar");

    public Task<IGetReplicaResult> GetReplicaAsync(string id, GetReplicaStrategy strategy, GetReplicaOptions? options = null) =>
        throw ThrowHelper.ThrowFeatureNotAvailableException(nameof(GetReplicaAsync), "Protostellar");

    public async Task<IGetResult> GetAsync(string id, GetOptions? options = null)
    {
        _stellarCluster.ThrowIfBootStrapFailed();

        var opts = options?.AsReadOnly() ?? GetOptions.DefaultReadOnly;
        using var childSpan = TraceSpan(OuterRequestSpans.ServiceSpan.Kv.Get, opts.RequestSpan);
        var transcoder = opts.Transcoder ?? _stellarCluster.TypeTranscoder;

        var request = KeyedRequest<GetRequest>(id);
        if (_stellarCluster.IsCompressionEnabled)
        {
            request.Compression = CompressionEnabled.Optional;
        }
        var stellarRequest = new StellarRequest
        {
            Idempotent = true,
            Token = opts.Token,
            Timeout = opts.Timeout ?? _stellarCluster.ClusterOptions.KvTimeout
        };
        stellarRequest.SetMetrics(OuterRequestSpans.ServiceSpan.Kv.Name, OuterRequestSpans.ServiceSpan.Kv.Get, childSpan, _bucketName, _scopeName, Name);
        if (opts.ProjectList.Count > 0)
        {
            request.Project.Add(opts.ProjectList);
        }
        var response = await _retryHandler.RetryAsync(GrpcCall, stellarRequest).ConfigureAwait(false);

        // When projections are requested but none of the paths exist, the Protostellar
        // gateway returns the JSON literal 'null' (4 bytes) as the content body. This is
        // passed straight through rather than substituted for an empty JSON object: unlike
        // the classic (memcached) protocol, CNG's own null response is the expected,
        // documented behavior for this edge case (see FIT's GetTest.getWithProjectionNoPathsExist).
        return response.AsGetResult(transcoder, _stellarCluster.IsCompressionEnabled ? _stellarCluster.OperationCompressor : null, childSpan);

        async Task<GetResponse> GrpcCall()
        {
            return await _kvClient.GetAsync(request, _stellarCluster.GrpcCallOptions(stellarRequest.RemainingTimeout, opts.Token)).ConfigureAwait(false);
        }
    }

    public async Task<IMutationResult> InsertAsync<T>(string id, T content, InsertOptions? options = null)
    {
        _stellarCluster.ThrowIfBootStrapFailed();

        if (content is null) throw new InvalidArgumentException($"Parameter {nameof(content)} cannot be null.");

        var opts = options?.AsReadOnly() ?? InsertOptions.DefaultReadOnly;
        var transcoder = opts.Transcoder ??
                         _stellarCluster.TypeTranscoder;
        using var childSpan = TraceSpan(OuterRequestSpans.ServiceSpan.Kv.AddInsert, opts.RequestSpan);
        var request = ContentRequest<InsertRequest, T>(
                key: id,
                content: content,
                preserveTtl: false,
                expiry: opts.Expiry,
                durabilityLevel: opts.DurabilityLevel,
                transcoder: transcoder,
                span: childSpan
            );

        var stellarRequest = new StellarRequest
        {
            Idempotent = false,
            Token = opts.Token,
            Timeout = opts.Timeout ?? (opts.DurabilityLevel != Couchbase.KeyValue.DurabilityLevel.None
                ? _stellarCluster.ClusterOptions.KvDurabilityTimeout
                : _stellarCluster.ClusterOptions.KvTimeout)
        };
        stellarRequest.SetMetrics(OuterRequestSpans.ServiceSpan.Kv.Name, OuterRequestSpans.ServiceSpan.Kv.AddInsert, childSpan, _bucketName, _scopeName, Name);
        var response = await _retryHandler.RetryAsync(GrpcCall, stellarRequest).ConfigureAwait(false);
        return new MutationResult(response.Cas)
        {
            MutationToken = response.MutationToken
        };

        async Task<InsertResponse> GrpcCall()
        {
            return await _kvClient.InsertAsync(request, _stellarCluster.GrpcCallOptions(stellarRequest.RemainingTimeout, opts.Token)).ConfigureAwait(false);
        }
    }

    public async Task<ILookupInResult> LookupInAsync(string id, IEnumerable<LookupInSpec> specs, LookupInOptions? options = null)
    {
        _stellarCluster.ThrowIfBootStrapFailed();

        var opts = options?.AsReadOnly() ?? LookupInOptions.DefaultReadOnly;
        var transcoder = opts.Transcoder ?? _stellarCluster.TypeTranscoder;
        using var childSpan = TraceSpan(OuterRequestSpans.ServiceSpan.Kv.LookupIn, opts.RequestSpan);
        var request = KeyedRequest<LookupInRequest>(id);
        foreach (var spec in specs)
        {
            request.Specs.Add(new LookupInRequest.Types.Spec()
            {
                Path = spec.Path,
                Operation = spec.OpCode.ToProtoLookupInCode(),
                Flags = spec.PathFlags.ToProtoLookupInFlags()
            });
        }

        var stellarRequest = new StellarRequest
        {
            Idempotent = true,
            Token = opts.Token,
            Timeout = opts.Timeout ?? _stellarCluster.ClusterOptions.KvTimeout
        };
        stellarRequest.SetMetrics(OuterRequestSpans.ServiceSpan.Kv.Name, OuterRequestSpans.ServiceSpan.Kv.LookupIn, childSpan, _bucketName, _scopeName, Name);
        var response = await _retryHandler.RetryAsync(GrpcCall, stellarRequest).ConfigureAwait(false);
        return new LookupInResult(response, request, transcoder);

        async Task<LookupInResponse> GrpcCall()
        {
            return await _kvClient.LookupInAsync(request, _stellarCluster.GrpcCallOptions(stellarRequest.RemainingTimeout, opts.Token)).ConfigureAwait(false);
        }
    }

    public Task<ILookupInReplicaResult> LookupInAnyReplicaAsync(string id, IEnumerable<LookupInSpec> specs, LookupInAnyReplicaOptions? options = null) =>
        throw ThrowHelper.ThrowFeatureNotAvailableException(nameof(LookupInAnyReplicaAsync), "Protostellar");

    public IAsyncEnumerable<ILookupInReplicaResult> LookupInAllReplicasAsync(string id, IEnumerable<LookupInSpec> specs, LookupInAllReplicasOptions? options = null) =>
        throw ThrowHelper.ThrowFeatureNotAvailableException(nameof(LookupInAllReplicasAsync), "Protostellar");

    public async Task<IMutateInResult> MutateInAsync(string id, IEnumerable<MutateInSpec> specs, MutateInOptions? options = null)
    {
        _stellarCluster.ThrowIfBootStrapFailed();

        var opts = options?.AsReadOnly() ?? MutateInOptions.DefaultReadOnly;

        using var childSpan = TraceSpan(OuterRequestSpans.ServiceSpan.Kv.MutateIn, opts.RequestSpan);

        var request = KeyedRequest<MutateInRequest>(id);
        if (opts.Cas > 0)
        {
            request.Cas = opts.Cas;
        }

        HandleExpiry(request, opts.Expiry, opts.PreserveTtl);

        if (opts.DurabilityLevel.TryConvertToProto(out var protoDurability)) request.DurabilityLevel = protoDurability;

        request.StoreSemantic = opts.StoreSemantics.ToProto();

        var transcoder = opts.Transcoder ?? _stellarCluster.TypeTranscoder;
        // RFC 77 keeps the classic request_encoding span for couchbase2.
        using (childSpan.EncodingSpan())
        {
            foreach (var spec in specs)
            {
                var newSpec = new MutateInRequest.Types.Spec
                {
                    Path = spec.Path,
                    Operation = spec.OpCode.ToProtoMutateInCode(),
                    Flags = spec.PathFlags.ToProtoMutateInFlags()
                };

                if (spec.Value is not null)
                {
                    (newSpec.Content, _) = SerializeToByteString(spec.Value, transcoder, spec.OpCode, spec.RemoveBrackets);
                }

                request.Specs.Add(newSpec);
            }
        }

        var stellarRequest = new StellarRequest
        {
            Idempotent = true,
            ReadOnly = false, // applies subdocument mutations
            Token = opts.Token,
            Timeout = opts.Timeout ?? (opts.DurabilityLevel != Couchbase.KeyValue.DurabilityLevel.None
                ? _stellarCluster.ClusterOptions.KvDurabilityTimeout
                : _stellarCluster.ClusterOptions.KvTimeout)
        };
        stellarRequest.SetMetrics(OuterRequestSpans.ServiceSpan.Kv.Name, OuterRequestSpans.ServiceSpan.Kv.MutateIn, childSpan, _bucketName, _scopeName, Name);
        var response = await _retryHandler.RetryAsync(GrpcCall, stellarRequest).ConfigureAwait(false);
        return new MutateInResult(response, request, transcoder);

        async Task<MutateInResponse> GrpcCall()
        {
            return await _kvClient.MutateInAsync(request, _stellarCluster.GrpcCallOptions(stellarRequest.RemainingTimeout, opts.Token)).ConfigureAwait(false);
        }
    }

    public async Task RemoveAsync(string id, RemoveOptions? options = null)
    {
        _stellarCluster.ThrowIfBootStrapFailed();

        var opts = options?.AsReadOnly() ?? RemoveOptions.DefaultReadOnly;
        using var childSpan = TraceSpan(OuterRequestSpans.ServiceSpan.Kv.DeleteRemove, opts.RequestSpan);
        var request = KeyedRequest<RemoveRequest>(id);
        if (opts.Cas > 0)
        {
            request.Cas = opts.Cas;
        }

        var stellarRequest = new StellarRequest
        {
            Idempotent = false,
            Token = opts.Token,
            Timeout = opts.Timeout ?? _stellarCluster.ClusterOptions.KvTimeout
        };
        stellarRequest.SetMetrics(OuterRequestSpans.ServiceSpan.Kv.Name, OuterRequestSpans.ServiceSpan.Kv.DeleteRemove, childSpan, _bucketName, _scopeName, Name);
        _ = await _retryHandler.RetryAsync(GrpcCall, stellarRequest).ConfigureAwait(false);
        return;

        async Task<RemoveResponse> GrpcCall()
        {
            return await _kvClient.RemoveAsync(request, _stellarCluster.GrpcCallOptions(stellarRequest.RemainingTimeout, opts.Token)).ConfigureAwait(false);
        }
    }

    public async Task<IMutationResult> ReplaceAsync<T>(string id, T content, ReplaceOptions? options = null)
    {
        _stellarCluster.ThrowIfBootStrapFailed();

        if (content is null) throw new InvalidArgumentException($"Parameter {nameof(content)} cannot be null.");

        var opts = options?.AsReadOnly() ?? ReplaceOptions.DefaultReadOnly;
        var transcoder = options?.TranscoderValue ?? _stellarCluster.TypeTranscoder;
        using var childSpan = TraceSpan(OuterRequestSpans.ServiceSpan.Kv.Replace, opts.RequestSpan);
        var request = ContentRequest<ReplaceRequest, T>(
            key: id,
            content: content,
            preserveTtl: opts.PreserveTtl,
            expiry: opts.Expiry,
            durabilityLevel: opts.DurabilityLevel,
            transcoder: transcoder,
            span: childSpan);

        if (opts.Cas > 0)
        {
            request.Cas = opts.Cas;
        }

        var stellarRequest = new StellarRequest
        {
            Idempotent = false,
            Token = opts.Token,
            Timeout = opts.Timeout ?? (opts.DurabilityLevel != Couchbase.KeyValue.DurabilityLevel.None
                ? _stellarCluster.ClusterOptions.KvDurabilityTimeout
                : _stellarCluster.ClusterOptions.KvTimeout)
        };
        stellarRequest.SetMetrics(OuterRequestSpans.ServiceSpan.Kv.Name, OuterRequestSpans.ServiceSpan.Kv.Replace, childSpan, _bucketName, _scopeName, Name);
        var response = await _retryHandler.RetryAsync(GrpcCall, stellarRequest).ConfigureAwait(false);

        return new MutationResult(response.Cas)
        {
            MutationToken = response.MutationToken
        };

        async Task<ReplaceResponse> GrpcCall()
        {
            return await _kvClient.ReplaceAsync(request, _stellarCluster.GrpcCallOptions(stellarRequest.RemainingTimeout, opts.Token)).ConfigureAwait(false);
        }
    }

    public IAsyncEnumerable<IScanResult> ScanAsync(IScanType scanType, ScanOptions? options = null)=>
        throw ThrowHelper.ThrowFeatureNotAvailableException(nameof(ScanAsync), "Protostellar");

    public async Task TouchAsync(string id, TimeSpan expiry, TouchOptions? options = null)
    {
        _ = await TouchWithCasAsync(id, expiry, options).ConfigureAwait(false);
    }

    public async Task<IMutationResult?> TouchWithCasAsync(string id, TimeSpan expiry, TouchOptions? options = null)
    {
        _stellarCluster.ThrowIfBootStrapFailed();

        var opts = options?.AsReadOnly() ?? TouchOptions.DefaultReadOnly;
        using var childSpan = TraceSpan(OuterRequestSpans.ServiceSpan.Kv.Touch, opts.RequestSpan);

        var request = KeyedRequest<TouchRequest>(id);
        request.ExpirySecs = (uint)expiry.TotalSeconds;

        var stellarRequest = new StellarRequest
        {
            Idempotent = false,
            Token = opts.Token,
            Timeout = opts.Timeout ?? _stellarCluster.ClusterOptions.KvTimeout
        };
        stellarRequest.SetMetrics(OuterRequestSpans.ServiceSpan.Kv.Name, OuterRequestSpans.ServiceSpan.Kv.Touch, childSpan, _bucketName, _scopeName, Name);
        var response = await _retryHandler.RetryAsync(GrpcCall, stellarRequest).ConfigureAwait(false);
        return new MutationResult(response.Cas)
        {
            MutationToken = response.MutationToken ?? MutationToken.Empty
        };

        async Task<TouchResponse> GrpcCall()
        {
            return await _kvClient.TouchAsync(request, _stellarCluster.GrpcCallOptions(stellarRequest.RemainingTimeout, opts.Token)).ConfigureAwait(false);
        }
    }

    public Task UnlockAsync<T>(string id, ulong cas, UnlockOptions? options = null) =>
        UnlockAsync(id, cas, options);

    public async Task UnlockAsync(string id, ulong cas, UnlockOptions? options = null)
    {
        _stellarCluster.ThrowIfBootStrapFailed();

        var opts = options?.AsReadOnly() ?? UnlockOptions.DefaultReadOnly;
        using var childSpan = TraceSpan(OuterRequestSpans.ServiceSpan.Kv.Unlock, opts.RequestSpan);

        var request = KeyedRequest<UnlockRequest>(id);
        request.Cas = cas;

        var stellarRequest = new StellarRequest
        {
            Idempotent = false,
            Token = opts.Token,
            Timeout = opts.Timeout ?? _stellarCluster.ClusterOptions.KvTimeout
        };
        stellarRequest.SetMetrics(OuterRequestSpans.ServiceSpan.Kv.Name, OuterRequestSpans.ServiceSpan.Kv.Unlock, childSpan, _bucketName, _scopeName, Name);
        _ = await _retryHandler.RetryAsync(GrpcCall, stellarRequest).ConfigureAwait(false);
        return;

        async Task<UnlockResponse> GrpcCall()
        {
            return await _kvClient
                .UnlockAsync(request, _stellarCluster.GrpcCallOptions(stellarRequest.RemainingTimeout, opts.Token))
                .ConfigureAwait(false);
        }
    }

    public async Task<IMutationResult> UpsertAsync<T>(string id, T content, UpsertOptions? options = null)
    {
        _stellarCluster.ThrowIfBootStrapFailed();

        if (content is null) throw new InvalidArgumentException($"Parameter {nameof(content)} cannot be null.");

        var opts = options?.AsReadOnly() ?? UpsertOptions.DefaultReadOnly;
        var transcoder = options?.TranscoderValue ?? _stellarCluster.TypeTranscoder;
        using var childSpan = TraceSpan(OuterRequestSpans.ServiceSpan.Kv.SetUpsert, opts.RequestSpan);

        var request = ContentRequest<UpsertRequest, T>(
            key: id,
            content: content,
            preserveTtl: opts.PreserveTtl,
            expiry: opts.Expiry,
            durabilityLevel: opts.DurabilityLevel,
            transcoder: transcoder,
            span: childSpan);

        var stellarRequest = new StellarRequest
        {
            Idempotent = false,
            Token = opts.Token,
            Timeout = opts.Timeout ?? (opts.DurabilityLevel != Couchbase.KeyValue.DurabilityLevel.None
                ? _stellarCluster.ClusterOptions.KvDurabilityTimeout
                : _stellarCluster.ClusterOptions.KvTimeout)
        };
        stellarRequest.SetMetrics(OuterRequestSpans.ServiceSpan.Kv.Name, OuterRequestSpans.ServiceSpan.Kv.SetUpsert, childSpan, _bucketName, _scopeName, Name);
        var response = await _retryHandler.RetryAsync(GrpcCall, stellarRequest).ConfigureAwait(false);
        return new MutationResult(response.Cas)
        {
            MutationToken = response.MutationToken
        };

        async Task<UpsertResponse> GrpcCall()
        {
            return await _kvClient
                .UpsertAsync(request, _stellarCluster.GrpcCallOptions(stellarRequest.RemainingTimeout, opts.Token))
                .ConfigureAwait(false);
        }
    }

    public async Task<IMutationResult> AppendAsync(string id, byte[] value, AppendOptions? options = null)
    {
        _stellarCluster.ThrowIfBootStrapFailed();

        var opts = options?.AsReadOnly() ?? AppendOptions.DefaultReadOnly;
        using var childSpan = TraceSpan(OuterRequestSpans.ServiceSpan.Kv.Append, opts.RequestSpan);
        if (value.Length >= MultiplexingConnection.MaxDocSize)
        {
            throw new ValueToolargeException("Encoded document exceeds the 20MB document size limit.");
        }

        var request = new AppendRequest()
        {
            BucketName = _bucketName,
            ScopeName = _scopeName,
            CollectionName = Name,
            Key = id,
            Content = ByteString.CopyFrom(value)
        };
        if (opts.Cas > 0) request.Cas = opts.Cas;

        var stellarRequest = new StellarRequest
        {
            Idempotent = false,
            Token = opts.Token,
            Timeout = opts.Timeout ?? _stellarCluster.ClusterOptions.KvTimeout
        };
        stellarRequest.SetMetrics(OuterRequestSpans.ServiceSpan.Kv.Name, OuterRequestSpans.ServiceSpan.Kv.Append, childSpan, _bucketName, _scopeName, Name);
        async Task<AppendResponse> GrpcCall()
        {
            return await _kvClient.AppendAsync(request, _stellarCluster.GrpcCallOptions(stellarRequest.RemainingTimeout, opts.Token)).ConfigureAwait(false);
        }
        var response = await _retryHandler.RetryAsync(GrpcCall, stellarRequest).ConfigureAwait(false);
        return new MutationResult(response.Cas)
        {
            MutationToken = response.MutationToken
        };
    }

    public async Task<IMutationResult> PrependAsync(string id, byte[] value, PrependOptions? options = null)
    {
        _stellarCluster.ThrowIfBootStrapFailed();

        var opts = options?.AsReadOnly() ?? PrependOptions.DefaultReadOnly;
        using var childSpan = TraceSpan(OuterRequestSpans.ServiceSpan.Kv.Append, opts.RequestSpan);
        if (value.Length >= MultiplexingConnection.MaxDocSize)
        {
            throw new ValueToolargeException("Encoded document exceeds the 20MB document size limit.");
        }

        var request = new PrependRequest()
        {
            BucketName = _bucketName,
            ScopeName = _scopeName,
            CollectionName = Name,
            Key = id,
            Content = ByteString.CopyFrom(value)
        };
        if (opts.Cas > 0) request.Cas = opts.Cas;

        var stellarRequest = new StellarRequest
        {
            Idempotent = false,
            Token = opts.Token,
            Timeout = opts.Timeout ?? _stellarCluster.ClusterOptions.KvTimeout
        };
        stellarRequest.SetMetrics(OuterRequestSpans.ServiceSpan.Kv.Name, OuterRequestSpans.ServiceSpan.Kv.Prepend, childSpan, _bucketName, _scopeName, Name);
        async Task<PrependResponse> GrpcCall()
        {
            return await _kvClient.PrependAsync(request, _stellarCluster.GrpcCallOptions(stellarRequest.RemainingTimeout, opts.Token)).ConfigureAwait(false);
        }
        var response = await _retryHandler.RetryAsync(GrpcCall, stellarRequest).ConfigureAwait(false);
        return new MutationResult(response.Cas)
        {
            MutationToken = response.MutationToken
        };
    }

    public async Task<ICounterResult> IncrementAsync(string id, IncrementOptions? options = null)
    {
        _stellarCluster.ThrowIfBootStrapFailed();

        var opts = options?.AsReadOnly() ?? IncrementOptions.DefaultReadOnly;
        using var childSpan = TraceSpan(OuterRequestSpans.ServiceSpan.Kv.Append, opts.RequestSpan);
        var request = new IncrementRequest
        {
            BucketName = _bucketName,
            ScopeName = _scopeName,
            CollectionName = Name,
            Key = id,
            Delta = opts.Delta,
            ExpirySecs = opts.Expiry.ToTtl()
        };
        if (opts.DurabilityLevel.TryConvertToProto(out var protoDurability)) request.DurabilityLevel = protoDurability;
        if (opts.Initial.HasValue) request.Initial = (long)opts.Initial.Value;

        var stellarRequest = new StellarRequest
        {
            Idempotent = false,
            Token = opts.Token,
            Timeout = opts.Timeout ?? (opts.DurabilityLevel != Couchbase.KeyValue.DurabilityLevel.None
                ? _stellarCluster.ClusterOptions.KvDurabilityTimeout
                : _stellarCluster.ClusterOptions.KvTimeout)
        };
        stellarRequest.SetMetrics(OuterRequestSpans.ServiceSpan.Kv.Name, OuterRequestSpans.ServiceSpan.Kv.Increment, childSpan, _bucketName, _scopeName, Name);
        async Task<IncrementResponse> GrpcCall()
        {
            return await _kvClient.IncrementAsync(request, _stellarCluster.GrpcCallOptions(stellarRequest.RemainingTimeout, opts.Token)).ConfigureAwait(false);
        }
        var response = await _retryHandler.RetryAsync(GrpcCall, stellarRequest).ConfigureAwait(false);
        return new CounterResult((ulong)response.Content, response.Cas, null, response.MutationToken);
    }

    public async Task<ICounterResult> DecrementAsync(string id, DecrementOptions? options = null)
    {
        _stellarCluster.ThrowIfBootStrapFailed();

        var opts = options?.AsReadOnly() ?? DecrementOptions.DefaultReadOnly;
        using var childSpan = TraceSpan(OuterRequestSpans.ServiceSpan.Kv.Append, opts.RequestSpan);
        var request = new DecrementRequest
        {
            BucketName = _bucketName,
            ScopeName = _scopeName,
            CollectionName = Name,
            Key = id,
            Delta = opts.Delta,
            ExpirySecs = opts.Expiry.ToTtl()
        };
        if (opts.DurabilityLevel.TryConvertToProto(out var protoDurability)) request.DurabilityLevel = protoDurability;
        if (opts.Initial.HasValue) request.Initial = (long)opts.Initial.Value;

        var stellarRequest = new StellarRequest
        {
            Idempotent = false,
            Token = opts.Token,
            Timeout = opts.Timeout ?? (opts.DurabilityLevel != Couchbase.KeyValue.DurabilityLevel.None
                ? _stellarCluster.ClusterOptions.KvDurabilityTimeout
                : _stellarCluster.ClusterOptions.KvTimeout)
        };
        stellarRequest.SetMetrics(OuterRequestSpans.ServiceSpan.Kv.Name, OuterRequestSpans.ServiceSpan.Kv.Decrement, childSpan, _bucketName, _scopeName, Name);
        async Task<DecrementResponse> GrpcCall()
        {
            return await _kvClient.DecrementAsync(request, _stellarCluster.GrpcCallOptions(stellarRequest.RemainingTimeout, opts.Token)).ConfigureAwait(false);
        }
        var response = await _retryHandler.RetryAsync(GrpcCall, stellarRequest).ConfigureAwait(false);
        return new CounterResult((ulong)response.Content, response.Cas, null, response.MutationToken);
    }

    private static (ByteString, uint) SerializeToByteString<T>(T content,
        ITypeTranscoder transcoder,  OpCode opCode, bool removeBrackets = false)
    {
        using var ms = new MemoryStream();
        var flags = transcoder.GetFormat(content);

        transcoder.Encode(ms, content, flags, opCode);

        // convert flags to uint32
        Span<byte> buffer = stackalloc byte[4];
        transcoder.GetFormat(content).Write(buffer);
        var flagsUint = BinaryPrimitives.ReadUInt32BigEndian(buffer);

        ReadOnlySpan<byte> bytes = ms.GetBuffer().AsSpan(0, (int)ms.Length);

        // strip brackets if asked
        if (removeBrackets)
            bytes = bytes.StripBrackets();

        // CopyFrom(ReadOnlySpan<byte>) avoids the intermediate array allocation
        return (ByteString.CopyFrom(bytes), flagsUint);
    }

    private T KeyedRequest<T>(string key) where T : IKeySpec, new()
    {
        var request = new T
        {
            BucketName = _bucketName,
            ScopeName = _scopeName,
            CollectionName = Name,
            Key = key
        };
        return request;
    }

    private static void HandleExpiry<TRequest>(TRequest request, TimeSpan expiry, bool preserveTtl)
        where TRequest : IKeySpec, IExpiryRequest
    {
        // UpsertRequest can mix the Expiry with preserveTTL because upsert may insert,
        // with the expiry given, or Replace, which can preserve the existing TTL
        if (request is UpsertRequest upsertRequest)
        {
            // always have to set this.
            upsertRequest.PreserveExpiryOnExisting = preserveTtl;

            // we are given an expiry, so we set it.
            if (expiry != TimeSpan.Zero)
            {
                request.ExpiryTime =
                    Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow.Add(expiry));
                return;
            }

            // ok expiry is 0, so if preserveTTL is true, we set nothing, otherwise
            // we set the ExpirySec (not time...) to 0
            if (!preserveTtl) request.ExpirySecs = 0;
            return;
        }
        // We are not an upsert request, so lets handle all other types here:
        if (preserveTtl) {
            // Only the UpsertRequest can mix Expiry with PreserveTtl
            // TODO: what about MutateIn with Upsert store semantics??
            if (expiry != TimeSpan.Zero)
            {
                throw new NotSupportedException("Cannot mix Expiry and PreserveTtl");
            }
            return;
        }
        // so we are not preserving the TTL, we either were given one, or we default to 0 seconds
        // which is forever.
        if (expiry != TimeSpan.Zero)
        {
            request.ExpiryTime = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow.Add(expiry));
        }
        else
        {
            request.ExpirySecs = 0;
        }
    }

    private TRequest ContentRequest<TRequest, TContent> (
        string key,
        TContent content,
        bool preserveTtl,
        TimeSpan expiry,
        Couchbase.KeyValue.DurabilityLevel durabilityLevel,
        ITypeTranscoder transcoder,
        IRequestSpan span)
        where TRequest : IKeySpec, IContentRequest, IExpiryRequest, new()
    {
        var request = KeyedRequest<TRequest>(key);

        // RFC 77 keeps the classic request_encoding span for couchbase2.
        using var encodingSpan = span.EncodingSpan();

        // Inline serialization so we can work with the MemoryStream's live buffer
        // directly, avoiding an intermediate copy. The ByteString is created from
        // the buffer before the MemoryStream is disposed — exactly 1 copy.
        using var ms = new MemoryStream();
        var format = transcoder.GetFormat(content);
        transcoder.Encode(ms, content, format, OpCode.Set);

        if (ms.Length >= MultiplexingConnection.MaxDocSize)
        {
            throw new ValueToolargeException("Encoded document exceeds the 20MB document size limit.");
        }

        Span<byte> flagBuffer = stackalloc byte[4];
        format.Write(flagBuffer);
        request.ContentFlags = BinaryPrimitives.ReadUInt32BigEndian(flagBuffer);

        ReadOnlyMemory<byte> bytes = ms.GetBuffer().AsMemory(0, (int)ms.Length);

        if (_stellarCluster.IsCompressionEnabled)
        {
            using var compressed = _stellarCluster.OperationCompressor.Compress(bytes, encodingSpan);
            if (compressed != null)
            {
                request.ContentCompressed = ByteString.CopyFrom(compressed.Memory.Span);
            }
            else
            {
                request.ContentUncompressed = ByteString.CopyFrom(bytes.Span);
            }
        }
        else
        {
            request.ContentUncompressed = ByteString.CopyFrom(bytes.Span);
        }

        HandleExpiry(request, expiry, preserveTtl);

        if (durabilityLevel.TryConvertToProto(out var protoDurability)) request.DurabilityLevel = protoDurability;

        return request;
    }

    private IRequestSpan TraceSpan(string attr, IRequestSpan? parentSpan)
    {
        var span = _stellarCluster.RequestTracer.RequestSpan(attr, parentSpan);

        if (span.CanWrite)
        {
            span.SetAttribute(OuterRequestSpans.Attributes.System.Key, OuterRequestSpans.Attributes.System.Value);
            span.SetAttribute(OuterRequestSpans.Attributes.Service, OuterRequestSpans.ServiceSpan.Kv.Name);
            span.SetAttribute(OuterRequestSpans.Attributes.Operation, attr);
            span.SetAttribute(OuterRequestSpans.Attributes.BucketName, _bucketName);
            span.SetAttribute(OuterRequestSpans.Attributes.ScopeName, _scopeName);
            span.SetAttribute(OuterRequestSpans.Attributes.CollectionName, Name);
        }

        return span;
    }
}
#endif
