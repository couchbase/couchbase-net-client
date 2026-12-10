using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Compatibility;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Operations.Collections;
using Couchbase.Core.IO.Operations.SubDocument;
using Couchbase.Core.IO.Serializers;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Logging;
using Couchbase.Core.Sharding;
using Couchbase.KeyValue.RangeScan;
using Couchbase.KeyValue.ZoneAware;
using Couchbase.Management.Query;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;

#nullable enable

namespace Couchbase.KeyValue
{
    internal sealed class CouchbaseCollection : ICouchbaseCollection, IBinaryCollection, IInternalCollection
    {
        public const string DefaultCollectionName = "_default";

        /// <summary>
        /// The collection ID of the default collection. Also the correct ID for a bucket that does
        /// not support collections at all, when the connection has negotiated collections.
        /// </summary>
        internal const uint DefaultCollectionId = 0;
        private const string NoPreferredServerGroupMessage = "No preferred Server group was set in the ClusterOptions.";
        private readonly string? _preferredServerGroup;
        private readonly bool _rangeScanSupported;
        private readonly BucketBase _bucket;
        private readonly ILogger<GetResult> _getLogger;
        private readonly IOperationConfigurator _operationConfigurator;
        private readonly IRequestTracer _tracer;
        private readonly ITypeTranscoder _rawStringTranscoder = new RawStringTranscoder(InternalSerializationContext.DefaultTypeSerializer);
        private readonly IFallbackTypeSerializerProvider _fallbackTypeSerializerProvider;
        private Lazy<Task<uint?>>? GetCidLazyRetry = null;
        private Lazy<Task<uint?>>? GetCidLazyNoRetry = null;

        private readonly object _cidLock = new();

        /// <summary>
        /// True while the collection holds a shared collection ID lookup. Each lookup holds the span of the caller
        /// that started it, so the collection must not keep a lookup after it completes. For tests.
        /// </summary>
        internal bool HoldsCidLookup
        {
            get
            {
                lock (_cidLock)
                {
                    return GetCidLazyRetry is not null || GetCidLazyNoRetry is not null;
                }
            }
        }

        internal CouchbaseCollection(BucketBase bucket, IOperationConfigurator operationConfigurator,
            ILogger<CouchbaseCollection> logger,
            ILogger<GetResult> getLogger, Redactor redactor,
            string name, IScope scope, IRequestTracer tracer, IFallbackTypeSerializerProvider fallbackTypeSerializerProvider,
            IServiceProvider serviceProvider)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            _bucket = bucket ?? throw new ArgumentNullException(nameof(bucket));
            Logger = logger ?? throw new ArgumentNullException(nameof(logger));
            Redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
            _operationConfigurator =
                operationConfigurator ?? throw new ArgumentNullException(nameof(operationConfigurator));
            _getLogger = getLogger ?? throw new ArgumentNullException(nameof(getLogger));
            _tracer = tracer;
            Scope = scope ?? throw new ArgumentNullException(nameof(scope));
            _fallbackTypeSerializerProvider = fallbackTypeSerializerProvider ?? throw new ArgumentNullException(nameof(fallbackTypeSerializerProvider));

            IsDefaultCollection = scope.IsDefaultScope && name == DefaultCollectionName;
            if (_bucket.CurrentConfig != null)
            {
                if (_bucket.CurrentConfig.BucketCapabilities.Contains(BucketCapabilities.RANGE_SCAN)) _rangeScanSupported = true;
            }
            _preferredServerGroup = _bucket.Context.ClusterOptions.PreferredServerGroup;
            _lazyQueryIndexManagerFactory = new LazyService<ICollectionQueryIndexManagerFactory>(serviceProvider);

            if (_bucket is CouchbaseBucket couchBucket)
            {
                SubdocAccessDeleted = couchBucket.CurrentConfig?.BucketCapabilities.Contains(BucketCapabilities
                    .SUBDOC_ACCESS_DELETED) == true;
            }
        }

        internal Redactor Redactor { get; }

        /// <inheritdoc />
        public string ScopeName => Scope.Name;

        /// <inheritdoc />
        public uint? Cid { get; set; }

        public ILogger<CouchbaseCollection> Logger { get; }

        /// <inheritdoc />
        public string Name { get; }

        /// <inheritdoc />
        public IScope Scope { get; }

        /// <inheritdoc />
        public IBinaryCollection Binary => this;

        /// <inheritdoc />
        public bool IsDefaultCollection { get; }

        /// <inheritdoc />
        public bool SubdocAccessDeleted { get; }

        #region KV Range Scan

        [InterfaceStability(Level.Volatile)]
        public IAsyncEnumerable<IScanResult> ScanAsync(IScanType scanType, ScanOptions? options = null) =>
            ScanCoreAsync(scanType, options ?? ScanOptions.Default);

        private async IAsyncEnumerable<IScanResult> ScanCoreAsync(IScanType scanType, ScanOptions options,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            //fail-fast if the server doesn't support range scans
            if (!_rangeScanSupported)
            {
                throw new FeatureNotAvailableException(
                    "This Cluster version does not support the scan operation (Only supported with Couchbase Server 7.6 and later).");
            }

            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            var mutationTokens = options.ConsistencyTokens;

            // Either the options token or the token passed to the enumerator, such as by
            // WithCancellation, cancels the scan. The partition scans get a copy of the options
            // with the linked token, so the caller's options object is not changed.
            var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(options.TokenValue, cancellationToken);
            List<PartitionScan>? partitionScans = null;
            var endedByScan = false;
            var completed = false;
            // True while the caller holds a result. If the finally block runs then, the caller stopped early.
            var atYield = false;

            // RFC 73: one range_scan span per scan. It ends after the scans left open are closed, so that
            // it contains the spans of those close requests.
            var scanSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.RangeScan, options.ParentSpanValue);
            RangeScanSpans.SetScanTypeAttributes(scanSpan, scanType, options.IdsOnlyValue, isCreateSpan: false);
            try
            {
                //PartitionScan builds its own operations and reads Cid directly, so it cannot go
                //through PrepareAsync: resolve the collection ID before handing it this collection.
                //The lookup is part of the scan, so its span goes under range_scan.
                await EnsureCollectionIdAsync(scanSpan).ConfigureAwait(false);

                var scanOptions = options.WithToken(linkedSource.Token);

                var partitionCount = (short)_bucket.CurrentConfig!.VBucketServerMap.VBucketMap.Length;
                if (scanSpan.CanWrite)
                {
                    scanSpan.SetAttribute(RangeScanSpans.NumPartitions, (uint)partitionCount);
                }

                partitionScans = new List<PartitionScan>(partitionCount);
                for (short partitionId = 0; partitionId < partitionCount; partitionId++)
                {
                    var partitionScan = new PartitionScan(_operationConfigurator, _bucket, this, _getLogger, scanOptions, scanType, partitionId,
                        scanSpan);

                    if (mutationTokens != null && mutationTokens.ContainsKey(partitionId))
                    {
                        partitionScan.MutationToken = mutationTokens[partitionId];
                    }
                    partitionScans.Add(partitionScan);

                }

                //randomize the scan tasks
                partitionScans.Shuffle();

                //hacky but only sample scans have a global limit
                var isSamplingScan = false;
                var limit = 0ul;
                if (scanType is SamplingScan samplingScan)
                {
                    isSamplingScan = true;
                    limit = samplingScan.Limit;
                }

                var emptyPartitions = 0;
                var count = 0ul;
                while (emptyPartitions < partitionCount)
                {
                    // A partition with no documents in range answers the create with KeyNotFound. It is done too.
                    foreach (var partitionScan in partitionScans.Where(x =>
                                 x.Status is not (ResponseStatus.RangeScanComplete or ResponseStatus.KeyNotFound)))
                    {
                        options.TokenValue.ThrowIfEitherCancellationRequested(cancellationToken);

                        PartitionScan result;
                        try
                        {
                            result = await partitionScan.ScanAsync().ConfigureAwait(false);
                        }
                        catch (OperationCanceledException e) when (e.NeedsCallerToken(options.TokenValue, cancellationToken))
                        {
                            throw e.WithCallerToken(options.TokenValue, cancellationToken);
                        }

                        if (partitionScan.Status == ResponseStatus.Success ||
                            partitionScan.Status == ResponseStatus.RangeScanComplete ||
                            partitionScan.Status == ResponseStatus.RangeScanMore)
                        {
                            foreach (var scanResult in result.Results.Values)
                            {
                                var overLimit = isSamplingScan && count >= limit;
                                if (overLimit || scanResult == null)
                                {
                                    // The finally block closes the scans that are still open.
                                    endedByScan = true;
                                    completed = true;
                                    yield break;
                                }
                                atYield = true;
                                yield return scanResult;
                                atYield = false;
                                count++;
                            }
                        }
                    }
                    emptyPartitions = partitionScans.Count(x =>
                        x.Status == ResponseStatus.RangeScanComplete ||
                        x.Status == ResponseStatus.KeyNotFound);
                }

                completed = true;
            }
            finally
            {
                // RFC 67: Ok when the scan completes, Error when it fails. A stop that the caller asked for,
                // early or by a cancel, is neither, so the status stays Unset.
                if (completed)
                {
                    scanSpan.SetStatus(RequestSpanStatusCode.Ok);
                }
                else if (!atYield && !options.TokenValue.IsCancellationRequested &&
                         !cancellationToken.IsCancellationRequested)
                {
                    scanSpan.SetStatus(RequestSpanStatusCode.Error);
                }

                // The scan completed, reached its sampling limit, the caller stopped early, or it
                // threw. Stop the partition read in progress, if any, then close the scans that are
                // still open on the server.
                linkedSource.CancelAndDispose();
                if (partitionScans is null)
                {
                    scanSpan.Dispose();
                }
                else
                {
                    ScanCleanup = CloseOpenScansAndEndSpansAsync(partitionScans, scanSpan);

                    // When the scan ends the stream itself, at the sampling limit, the caller did not
                    // ask to stop, so the stream ends only after the closes, as before NCBC-4365. When
                    // the caller stops early or cancels, it does not wait for the cleanup.
                    if (endedByScan)
                    {
                        await ScanCleanup.ConfigureAwait(false);
                    }
                }
            }
        }

        /// <summary>
        /// The cleanup started by the most recent scan on this collection, which closes the scans it
        /// left open. For tests only: it lets a test wait for every close the scan sends. With
        /// concurrent scans on one collection, it holds the cleanup of the scan that ended last.
        /// </summary>
        internal Task ScanCleanup { get; private set; } = Task.CompletedTask;

        /// <summary>
        /// Closes the partition scans that are still open, then ends the partition spans and the
        /// range_scan span. Never throws.
        /// </summary>
        private async Task CloseOpenScansAndEndSpansAsync(List<PartitionScan> partitionScans, IRequestSpan scanSpan)
        {
            try
            {
                await CloseOpenScansAsync(partitionScans).ConfigureAwait(false);
            }
            finally
            {
                foreach (var partitionScan in partitionScans)
                {
                    partitionScan.EndSpan();
                }

                scanSpan.Dispose();
            }
        }

        /// <summary>
        /// Closes each partition scan that is still open on the server. A close is best-effort:
        /// a failure is logged and does not stop the other closes. Never throws.
        /// </summary>
        private async Task CloseOpenScansAsync(List<PartitionScan> partitionScans)
        {
            var openScans = partitionScans.Where(x => x.IsOpen).ToList();
            if (openScans.Count == 0)
            {
                return;
            }

            _getLogger.LogDebug("Closing {Count} leftover scans.", openScans.Count);
            await Task.WhenAll(openScans.Select(CloseScanAsync)).ConfigureAwait(false);

            async Task CloseScanAsync(PartitionScan partitionScan)
            {
                try
                {
                    await partitionScan.CancelAsync().ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    _getLogger.LogDebug(e, "Closing the scan of partition {PartitionId} failed.", partitionScan.PartitionId);
                }
            }
        }

        #endregion

        #region Get

        /// <inheritdoc />
        public async Task<IGetResult> GetAsync(string id, GetOptions? options = null)
        {
            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            options ??= GetOptions.Default;

            // TODO: Since we're actually using LookupIn for Get requests, which operation name should we use?
            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.Get, options.RequestSpanValue);

            var projectList = options.ProjectListValue;

            var specCount = projectList.Count;
            if (options.IncludeExpiryValue) specCount++;

            if (specCount == 0)
            {
                // We aren't including the expiry value and we have no projections so fetch the whole doc using a Get operation
                using var getOp = new Get<byte[]>
                {
                    Key = id,
                    Span = rootSpan,
                    PreferReturns = options.PreferReturn
                };
                using var ctp = await PrepareAsync(getOp, options).ConfigureAwait(false);
                var status = await _bucket.RetryAsync(getOp, ctp.TokenPair).ConfigureAwait(false);

                var result = new GetResult(getOp.ExtractBody(), getOp.Transcoder, _getLogger, _fallbackTypeSerializerProvider, status)
                {
                    Id = getOp.Key,
                    Cas = getOp.Cas,
                    OpCode = getOp.OpCode,
                    Flags = getOp.Flags,
                    Header = getOp.Header,
                    Opaque = getOp.Opaque
                };
                return result;
            }

            var specs = new List<LookupInSpec>();

            if (options.IncludeExpiryValue)
                specs.Add(new LookupInSpec
                {
                    OpCode = OpCode.SubGet,
                    Path = VirtualXttrs.DocExpiryTime,
                    PathFlags = SubdocPathFlags.Xattr
                });

            if (projectList.Count == 0 || specCount > 16)
                // No projections or we have exceeded the max #fields returnable by sub-doc so fetch the whole doc
                specs.Add(new LookupInSpec
                {
                    Path = "",
                    OpCode = OpCode.Get,
                    DocFlags = SubdocDocFlags.None
                });
            else
                //Add the projections for fetching
                foreach (var path in projectList)
                    specs.Add(new LookupInSpec
                    {
                        OpCode = OpCode.SubGet,
                        Path = path
                    });

            var lookupInOptions = !ReferenceEquals(options, GetOptions.Default)
                ? new LookupInOptions()
                    .Timeout(options.TimeoutValue)
                    .Transcoder(options.TranscoderValue).AsReadOnly()
                : LookupInOptions.Default.AsReadOnly();

            using var lookupOp = await ExecuteLookupIn(id,
                    specs, lookupInOptions, rootSpan)
                .ConfigureAwait(false);
            rootSpan.WithOperationId(lookupOp);
            return new GetResult(lookupOp.ExtractBody(), lookupOp.Transcoder, _getLogger, _fallbackTypeSerializerProvider, specs, projectList)
            {
                Id = lookupOp.Key,
                Cas = lookupOp.Cas,
                OpCode = lookupOp.OpCode,
                Flags = lookupOp.Flags,
                Header = lookupOp.Header,
                Opaque = lookupOp.Opaque
            };
        }

        #endregion

        #region Exists

        /// <inheritdoc />
        public async Task<IExistsResult> ExistsAsync(string id, ExistsOptions? options = null)
        {
            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            options ??= ExistsOptions.Default;

            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.GetMetaExists, options.RequestSpanValue);
            using var getMetaOp = new GetMeta
            {
                Key = id,
                Span = rootSpan
            };
            using var ctp = await PrepareAsync(getMetaOp, options).ConfigureAwait(false);
            var status = await _bucket.RetryAsync(getMetaOp, ctp.TokenPair).ConfigureAwait(false);
            var result = getMetaOp.GetValue();

            return new ExistsResult
            {
                Cas = getMetaOp.Cas,
                Exists = !result.Deleted && status == ResponseStatus.Success
            };
        }

        #endregion

        #region Insert

        /// <inheritdoc />
        public async Task<IMutationResult> InsertAsync<T>(string id, T content, InsertOptions? options = null)
        {
            if (content is null) throw new InvalidArgumentException($"Parameter {nameof(content)} cannot be null.");

            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            options ??= InsertOptions.Default;
            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.AddInsert, options.RequestSpanValue);
            using var insertOp = new Add<T>(_bucket.Name, id)
            {
                Content = content,
                Expires = options.ExpiryValue.ToTtl(),
                DurabilityLevel = options.DurabilityLevel,
                Span = rootSpan
            };
            using var ctp = await PrepareAsync(insertOp, options).ConfigureAwait(false);
            await _bucket.RetryAsync(insertOp, ctp.TokenPair).ConfigureAwait(false);
            return new MutationResult(insertOp.Cas, null, insertOp.MutationToken);
        }

        #endregion

        #region Replace

        /// <inheritdoc />
        public async Task<IMutationResult> ReplaceAsync<T>(string id, T content, ReplaceOptions? options = null)
        {
            if (content is null) throw new InvalidArgumentException($"Parameter {nameof(content)} cannot be null.");

            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            options ??= ReplaceOptions.Default;

            //Reality check for preserveTtl server support
            if (!_bucket.Context.SupportsPreserveTtl && options.PreserveTtlValue)
            {
                throw new FeatureNotAvailableException(
                    "This version of Couchbase Server does not support preserving expiry when modifying documents.");
            }

            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.Replace, options.RequestSpanValue);
            using var replaceOp = new Replace<T>(_bucket.Name, id)
            {
                Content = content,
                Cas = options.CasValue,
                Expires = options.ExpiryValue.ToTtl(),
                DurabilityLevel = options.DurabilityLevel,
                Span = rootSpan,
                PreserveTtl = options.PreserveTtlValue
            };
            using var ctp = await PrepareAsync(replaceOp, options).ConfigureAwait(false);
            var status = await _bucket.RetryAsync(replaceOp, ctp.TokenPair).ConfigureAwait(false);
            return new MutationResult(replaceOp.Cas, null, replaceOp.MutationToken, status);
        }

        #endregion

        #region Remove

        /// <inheritdoc />
        public async Task RemoveAsync(string id, RemoveOptions? options = null)
        {
            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            options ??= RemoveOptions.Default;
            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.DeleteRemove, options.RequestSpanValue);
            using var removeOp = new Delete
            {
                Key = id,
                Cas = options.CasValue,
                DurabilityLevel = options.DurabilityLevel,
                DurabilityTimeout = TimeSpan.FromMilliseconds(1500),
                Span = rootSpan,
                PreferReturns = options.PreferReturn
            };
            using var ctp = await PrepareAsync(removeOp, options).ConfigureAwait(false);
            var status = await _bucket.RetryAsync(removeOp, ctp.TokenPair).ConfigureAwait(false);
            options.Status = status;
        }

        #endregion

        #region Unlock

        /// <inheritdoc />
        [Obsolete("Use overload that does not have a Type parameter T.")]
        public async Task UnlockAsync<T>(string id, ulong cas, UnlockOptions? options = null)
        {
            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            options ??= UnlockOptions.Default;
            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.Unlock, options.RequestSpanValue);
            using var unlockOp = new Unlock
            {
                Key = id,
                Cas = cas,
                Span = rootSpan,
                PreferReturns = options.PreferReturn
            };
            using var ctp = await PrepareAsync(unlockOp, options).ConfigureAwait(false);
            await _bucket.RetryAsync(unlockOp, ctp.TokenPair).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task UnlockAsync(string id, ulong cas, UnlockOptions? options = null)
        {
            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            options ??= UnlockOptions.Default;
            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.Unlock);
            using var unlockOp = new Unlock
            {
                Key = id,
                Cas = cas,
                Span = rootSpan,
                PreferReturns = options.PreferReturn
            };
            using var ctp = await PrepareAsync(unlockOp, options).ConfigureAwait(false);
            var status = await _bucket.RetryAsync(unlockOp, ctp.TokenPair).ConfigureAwait(false);
            options.Status = status;
        }

        #endregion

        #region Touch

        /// <inheritdoc />
        public async Task TouchAsync(string id, TimeSpan expiry, TouchOptions? options = null)
        {
            _ = await TouchWithCasAsync(id, expiry, options).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public async Task<IMutationResult?> TouchWithCasAsync(string id, TimeSpan expiry, TouchOptions? options = null)
        {
            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            options ??= TouchOptions.Default;
            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.Touch, options.RequestSpanValue);
            using var touchOp = new Touch
            {
                Key = id,
                Expires = expiry.ToTtl(),
                DurabilityTimeout = TimeSpan.FromMilliseconds(1500),
                Span = rootSpan,
                PreferReturns = options.PreferReturn,
            };
            using var ctp = await PrepareAsync(touchOp, options).ConfigureAwait(false);
            var status = await _bucket.RetryAsync(touchOp, ctp.TokenPair).ConfigureAwait(false);
            options.Status = status;
            return status == ResponseStatus.Success
                ? new MutationResult(touchOp.Cas, null, touchOp.MutationToken, status)
                : null;
        }

        #endregion

        #region GetAndTouch

        /// <inheritdoc />
        public async Task<IGetResult> GetAndTouchAsync(string id, TimeSpan expiry, GetAndTouchOptions? options = null)
        {
            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            options ??= GetAndTouchOptions.Default;
            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.GetAndTouch, options.RequestSpanValue);
            using var getAndTouchOp = new GetT<byte[]>(_bucket.Name, id)
            {
                Expires = expiry.ToTtl(),
                Span = rootSpan
            };
            using var ctp = await PrepareAsync(getAndTouchOp, options).ConfigureAwait(false);
            await _bucket.RetryAsync(getAndTouchOp, ctp.TokenPair).ConfigureAwait(false);

            return new  GetResult(getAndTouchOp.ExtractBody(), getAndTouchOp.Transcoder, _getLogger, _fallbackTypeSerializerProvider)
            {
                Id = getAndTouchOp.Key,
                Cas = getAndTouchOp.Cas,
                Flags = getAndTouchOp.Flags,
                Header = getAndTouchOp.Header,
                OpCode = getAndTouchOp.OpCode
            };
        }

        #endregion

        #region GetAndLock

        /// <inheritdoc />
        public async Task<IGetResult> GetAndLockAsync(string id, TimeSpan lockTime, GetAndLockOptions? options = null)
        {
            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            options ??= GetAndLockOptions.Default;
            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.GetAndLock, options.RequestSpanValue);
            using var getAndLockOp = new GetL<byte[]>
            {
                Key = id,
                Expiry = lockTime.ToTtl(),
                Span = rootSpan,
                PreferReturns = options.PreferReturn
            };
            using var ctp = await PrepareAsync(getAndLockOp, options).ConfigureAwait(false);
            var status = await _bucket.RetryAsync(getAndLockOp, ctp.TokenPair).ConfigureAwait(false);
            return new GetResult(getAndLockOp.ExtractBody(), getAndLockOp.Transcoder, _getLogger, _fallbackTypeSerializerProvider, status)
            {
                Id = getAndLockOp.Key,
                Cas = getAndLockOp.Cas,
                Flags = getAndLockOp.Flags,
                Header = getAndLockOp.Header,
                OpCode = getAndLockOp.OpCode
            };
        }

        #endregion

        #region Upsert

        /// <inheritdoc />
        public async Task<IMutationResult> UpsertAsync<T>(string id, T content, UpsertOptions? options = null)
        {
            if (content is null) throw new InvalidArgumentException($"Parameter {nameof(content)} cannot be null.");

            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            options ??= UpsertOptions.Default;

            //Reality check for preserveTtl server support
            if (!_bucket.Context.SupportsPreserveTtl && options.PreserveTtlValue)
            {
                throw new FeatureNotAvailableException(
                    "This version of Couchbase Server does not support preserving expiry when modifying documents.");
            }

            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.SetUpsert, options.RequestSpanValue);
            using var upsertOp = new Set<T>(_bucket.Name, id)
            {
                Content = content,
                Expires = options.ExpiryValue.ToTtl(),
                DurabilityLevel = options.DurabilityLevel,
                Span = rootSpan,
                PreserveTtl = options.PreserveTtlValue
            };

            using var ctp = await PrepareAsync(upsertOp, options).ConfigureAwait(false);
            await _bucket.RetryAsync(upsertOp, ctp.TokenPair).ConfigureAwait(false);
            return new MutationResult(upsertOp.Cas, null, upsertOp.MutationToken);
        }

        #endregion

        #region LookupIn

        /// <inheritdoc />
        public async Task<ILookupInResult> LookupInAsync(string id, IEnumerable<LookupInSpec> specs,
            LookupInOptions? options = null)
        {
            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();
            var opts = options?.AsReadOnly() ?? LookupInOptions.DefaultReadOnly;

            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.LookupIn, opts.RequestSpan);
            using var lookup = await ExecuteLookupIn(id, specs, opts, rootSpan).ConfigureAwait(false);
            var responseStatus = lookup.Header.Status;
            var isDeleted = responseStatus == ResponseStatus.SubDocSuccessDeletedDocument ||
                            responseStatus == ResponseStatus.SubdocMultiPathFailureDeleted;
            return new LookupInResult(lookup, isDeleted); //Transcoder is set by OperationConfigurator
        }



        public async Task<ILookupInReplicaResult> LookupInAnyReplicaAsync(string id,
            IEnumerable<LookupInSpec> specs,
            LookupInAnyReplicaOptions? options = null)
        {
            _bucket.AssertCap(BucketCapabilities.SUBDOC_REPLICA_READ);
            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();
            var opts = options?.AsReadOnly() ?? LookupInAnyReplicaOptions.DefaultReadOnly;

            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.LookupInAnyReplica, opts.RequestSpan);
            var snapshot = _bucket.ConfigSnapshot;
            var vBucket = VBucketForReplicas(snapshot, id);
            var enumeratedSpecs = specs.ToList();
            var indexesInGroup = ResolveZoneAwareGroupIndexes(snapshot, id, vBucket, opts.ReadPreferenceValue);

            var tasks = indexesInGroup is null
                ? LookupInTasksForAllReplicas(vBucket, id, enumeratedSpecs, rootSpan, opts)
                : LookupInTasksForServerGroup(vBucket, indexesInGroup, id, enumeratedSpecs, rootSpan, opts);

            var completed = TaskHelpers.WhenAnySuccessful(tasks, opts.Token);
            try
            {
                await completed.ConfigureAwait(false);
            }
            catch (AggregateException e)
            {
                throw new DocumentUnretrievableException(e);
            }
            using var lookup = completed.Result;
            var responseStatus = lookup.Header.Status;
            var isDeleted = responseStatus is ResponseStatus.SubDocSuccessDeletedDocument or ResponseStatus.SubdocMultiPathFailureDeleted;
            return new LookupInResult(lookup, isDeleted, isReplica: lookup.ReplicaIdx != null);
        }

        public IAsyncEnumerable<ILookupInReplicaResult> LookupInAllReplicasAsync(string id,
            IEnumerable<LookupInSpec> specs,
            LookupInAllReplicasOptions? options = null)
        {
            // The stream below only runs once enumerated, so anything that must fail at the call site
            // like LookupInAnyReplica does is resolved here. The key is mapped once and handed over.
            _bucket.AssertCap(BucketCapabilities.SUBDOC_REPLICA_READ);

            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            var opts = options?.AsReadOnly() ?? LookupInAllReplicasOptions.DefaultReadOnly;
            var snapshot = _bucket.ConfigSnapshot;
            var vBucket = VBucketForReplicas(snapshot, id);
            var indexesInGroup = ResolveZoneAwareGroupIndexes(snapshot, id, vBucket, opts.ReadPreferenceValue);

            return LookupInAllReplicasStreamAsync(id, specs, opts, vBucket, indexesInGroup);
        }

        private async IAsyncEnumerable<ILookupInReplicaResult> LookupInAllReplicasStreamAsync(string id,
            IEnumerable<LookupInSpec> specs,
            LookupInOptions.ReadOnly opts,
            VBucket vBucket,
            int[]? indexesInGroup,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.LookupInAllReplicas, opts.RequestSpan);
            var enumeratedSpecs = specs.ToList();

            // Either the options token or the token passed to the enumerator, such as by
            // WithCancellation, cancels the lookups.
            var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(opts.Token, cancellationToken);
            List<Task<MultiLookup<byte[]>>>? tasks = null;
            var consumed = 0;
            try
            {
                var linkedOpts = opts with { Token = linkedSource.Token };
                tasks = indexesInGroup is null
                    ? LookupInTasksForAllReplicas(vBucket, id, enumeratedSpecs, rootSpan, linkedOpts)
                    : LookupInTasksForServerGroup(vBucket, indexesInGroup, id, enumeratedSpecs, rootSpan, linkedOpts);

                while (consumed < tasks.Count)
                {
                    var lookupTask = tasks[consumed++];
                    MultiLookup<byte[]> lookup;
                    try
                    {
                        lookup = await lookupTask.ConfigureAwait(false);
                    }
                    catch (CouchbaseException)
                    {
                        // A replica (or the active) failed this lookup at the top level - e.g. an invalid
                        // or too-long path, or more specs than the server allows. Unlike LookupIn and
                        // LookupInAnyReplica, per the lookupInAllReplicas contract such failures are omitted
                        // from the stream (yielding an empty stream when they all fail) rather than
                        // faulting it.
                        continue;
                    }
                    catch (OperationCanceledException e) when (e.NeedsCallerToken(opts.Token, cancellationToken))
                    {
                        throw e.WithCallerToken(opts.Token, cancellationToken);
                    }

                    var responseStatus = lookup.Header.Status;
                    var isDeleted = responseStatus == ResponseStatus.SubDocSuccessDeletedDocument ||
                                    responseStatus == ResponseStatus.SubdocMultiPathFailureDeleted;
                    yield return new LookupInResult(lookup, isDeleted, isReplica: lookup.ReplicaIdx != null);
                }
            }
            finally
            {
                // The caller stopped early or the stream threw: stop the lookups still in progress.
                linkedSource.CancelAndDispose();

                // A lookup holds a pooled response buffer and the caller owns only the results it was
                // given, so dispose the rest, including lookups that finish after this point. A failed
                // lookup is already disposed by ExecuteLookupIn.
                if (tasks is not null)
                {
                    TaskHelpers.DisposeWhenCompleted(tasks.Skip(consumed));
                }
            }
        }

        private List<Task<MultiLookup<byte[]>>> LookupInTasksForAllReplicas(VBucket vBucket, string id,
            List<LookupInSpec> specs, IRequestSpan span, LookupInOptions.ReadOnly options)
        {
            var tasks = new List<Task<MultiLookup<byte[]>>> { ExecuteLookupIn(id, specs, options, span) };

            tasks.AddRange(GetReplicaNumbers(vBucket, null).Select(number =>
                ExecuteLookupIn(id, specs, options with { ReplicaIndex = number }, span)));

            return tasks;
        }

        private List<Task<MultiLookup<byte[]>>> LookupInTasksForServerGroup(VBucket vBucket, int[] indexesInGroup,
            string id, List<LookupInSpec> specs, IRequestSpan span, LookupInOptions.ReadOnly options)
        {
            var tasks = GetReplicaNumbers(vBucket, indexesInGroup)
                .Select(number => ExecuteLookupIn(id, specs, options with { ReplicaIndex = number }, span))
                .ToList();

            if (indexesInGroup.Contains(vBucket.Primary))
            {
                tasks.Add(ExecuteLookupIn(id, specs, options, span));
            }

            return tasks;
        }

        private async Task<MultiLookup<byte[]>> ExecuteLookupIn(string id, IEnumerable<LookupInSpec> specs,
            LookupInOptions.ReadOnly options, IRequestSpan span)
        {
            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            //add the virtual xattr attribute to get the doc expiration time
            if (options.Expiry)
            {
                specs = specs.Concat(new [] {
                    new LookupInSpec
                    {
                        Path = VirtualXttrs.DocExpiryTime,
                        OpCode = OpCode.SubGet,
                        PathFlags = SubdocPathFlags.Xattr,
                        DocFlags = SubdocDocFlags.None
                    }
                });
            }
            // if we are a replica read _and_ wanting access deleted, we have to be sure to
            // check that AccessDeleted is "fully" supported...
            var docFlags = options.AccessDeleted ? SubdocDocFlags.AccessDeleted : SubdocDocFlags.None;
            docFlags |= options.ReplicaIndex.HasValue ? SubdocDocFlags.ReplicaRead : SubdocDocFlags.None;
            if (options is { AccessDeleted: true, ReplicaIndex: not null } && !SubdocAccessDeleted)
            {
                docFlags &= ~SubdocDocFlags.AccessDeleted;
            }

            // if the server doesn't support binary xattr, strip the flag from the specs
            if (!_bucket.Context.SupportsBinaryXattr)
            {
                foreach (var spec in specs)
                {
                    spec.PathFlags &= ~SubdocPathFlags.BinaryValue;
                }
            }

            var lookup = new MultiLookup<byte[]>(id, specs, options.ReplicaIndex)
            {
                DocFlags = docFlags,
                Span = span,
                PreferReturns = options.PreferReturn,
            };
            try
            {
                using var ctp = await PrepareAsync(lookup, options).ConfigureAwait(false);
                var status = await _bucket.RetryAsync(lookup, ctp.TokenPair).ConfigureAwait(false);
                return lookup;
            }
            catch
            {
                // Make sure we cleanup the operation in the error case where it isn't returned
                lookup.Dispose();
                throw;
            }
        }

        #endregion

        #region MutateIn

        /// <inheritdoc />
        public async Task<IMutateInResult> MutateInAsync(string id, IEnumerable<MutateInSpec> specs,
            MutateInOptions? options = null)
        {
            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            options ??= MutateInOptions.Default;

            //Reality check for preserveTtl server support
            if (!_bucket.Context.SupportsPreserveTtl && options.PreserveTtlValue)
            {
                throw new FeatureNotAvailableException(
                    "This version of Couchbase Server does not support preserving expiry when modifying documents.");
            }

            //resolve StoreSemantics to SubdocDocFlags
            var docFlags = SubdocDocFlags.None;
            switch (options.StoreSemanticsValue)
            {
                case StoreSemantics.Replace:
                    break;
                case StoreSemantics.Upsert:
                    docFlags |= SubdocDocFlags.UpsertDocument;
                    break;
                case StoreSemantics.Insert:
                    docFlags |= SubdocDocFlags.InsertDocument;
                    break;
                case StoreSemantics.AccessDeleted:
                    docFlags |= SubdocDocFlags.AccessDeleted;
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }

            if (options.CreateAsDeletedValue)
            {
                if (!_bucket.CurrentConfig?.BucketCapabilities.Contains(BucketCapabilities.CREATE_AS_DELETED) == true)
                    throw new FeatureNotAvailableException(nameof(BucketCapabilities.CREATE_AS_DELETED));

                docFlags |= SubdocDocFlags.CreateAsDeleted;
            }
            if (options.ReviveDocumentValue)
            {
                // We insist on AccessDeleted being set whenever we set ReviveDocument.
                if (!_bucket.CurrentConfig?.BucketCapabilities.Contains(BucketCapabilities.SUBDOC_REVIVE_DOCUMENT) == true)
                    throw new FeatureNotAvailableException(nameof(BucketCapabilities.SUBDOC_REVIVE_DOCUMENT));
                docFlags |= SubdocDocFlags.ReviveDocument | SubdocDocFlags.AccessDeleted;
            }

            if (options.AccessDeletedValue ) docFlags |= SubdocDocFlags.AccessDeleted;

            // if the server doesn't support binary xattrs, strip the flag from the specs
            if (!_bucket.Context.SupportsBinaryXattr)
            {
                foreach(var spec in specs)
                {
                    spec.PathFlags &= ~SubdocPathFlags.BinaryValue;
                }
            }

            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.MutateIn, options.RequestSpanValue);
            using var mutation = new MultiMutation<byte[]>(id, specs)
            {
                Cas = options.CasValue,
                Expires = options.ExpiryValue.ToTtl(),
                DurabilityLevel = options.DurabilityLevel,
                DocFlags = docFlags,
                OptionalFlags = _bucket.Context.SupportsBinaryXattr ? options.FlagsValue : null,
                Span = rootSpan,
                PreserveTtl = options.PreserveTtlValue
            };
            using var ctp = await PrepareAsync(mutation, options).ConfigureAwait(false);
            await _bucket.RetryAsync(mutation, ctp.TokenPair).ConfigureAwait(false);

#pragma warning disable 618 // MutateInResult is marked obsolete until it is made internal
            return new MutateInResult(mutation);
#pragma warning restore 618
        }

        private TimeSpan GetTimeout(TimeSpan? optionsTimeout, IOperation op)
        {
            if (optionsTimeout == null || optionsTimeout.Value == TimeSpan.Zero)
            {
                if (op.HasDurability)
                {
                    op.Timeout = _bucket.Context.ClusterOptions.KvDurabilityTimeout;
                    return op.Timeout;
                }

                optionsTimeout = _bucket.Context.ClusterOptions.KvTimeout;
            }

            return op.Timeout = optionsTimeout.Value;
        }

        #endregion

        #region Append

        /// <inheritdoc />
        public async Task<IMutationResult> AppendAsync(string id, byte[] value, AppendOptions? options = null)
        {
            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            options ??= AppendOptions.Default;
            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.Append, options.RequestSpanValue);
            using var op = new Append<byte[]>(_bucket.Name, id)
            {
                Content = value,
                DurabilityLevel = options.DurabilityLevel,
                Span = rootSpan,
                Cas = options.CasValue
            };
            using var ctp = await PrepareAsync(op, options).ConfigureAwait(false);
            await _bucket.RetryAsync(op, ctp.TokenPair).ConfigureAwait(false);
            return new MutationResult(op.Cas, null, op.MutationToken);
        }

        #endregion

        #region Prepend

        /// <inheritdoc />
        public async Task<IMutationResult> PrependAsync(string id, byte[] value, PrependOptions? options = null)
        {
            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            options ??= PrependOptions.Default;
            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.Prepend, options.RequestSpanValue);
            using var op = new Prepend<byte[]>(_bucket.Name, id)
            {
                Content = value,
                DurabilityLevel = options.DurabilityLevel,
                Span = rootSpan,
                Cas = options.CasValue
            };
            using var ctp = await PrepareAsync(op, options).ConfigureAwait(false);
            await _bucket.RetryAsync(op, ctp.TokenPair).ConfigureAwait(false);
            return new MutationResult(op.Cas, null, op.MutationToken);
        }

        #endregion

        #region Increment

        /// <inheritdoc />
        public async Task<ICounterResult> IncrementAsync(string id, IncrementOptions? options = null)
        {
            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            options ??= IncrementOptions.Default;
            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.Increment, options.RequestSpanValue);
            using var op = new Increment(_bucket.Name, id)
            {
                Delta = options.DeltaValue,
                Initial = options.InitialValue,
                DurabilityLevel = options.DurabilityLevel,
                Span = rootSpan,
                Expires = options.ExpiryValue.ToTtl()
            };
            using var ctp = await PrepareAsync(op, options).ConfigureAwait(false);
            await _bucket.RetryAsync(op, ctp.TokenPair).ConfigureAwait(false);
            return new CounterResult(op.GetValue(), op.Cas, null, op.MutationToken);
        }

        #endregion

        #region Decrement

        /// <inheritdoc />
        public async Task<ICounterResult> DecrementAsync(string id, DecrementOptions? options = null)
        {
            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            options ??= DecrementOptions.Default;
            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.Decrement, options.RequestSpanValue);
            using var op = new Decrement(_bucket.Name, id)
            {
                Delta = options.DeltaValue,
                Initial = options.InitialValue,
                DurabilityLevel = options.DurabilityLevel,
                Span = rootSpan,
                Expires = options.ExpiryValue.ToTtl()
            };
            using var ctp = await PrepareAsync(op, options).ConfigureAwait(false);
            await _bucket.RetryAsync(op, ctp.TokenPair).ConfigureAwait(false);
            return new CounterResult(op.GetValue(), op.Cas, null, op.MutationToken);
        }

        #endregion

        #region GetAnyReplica / GetAllReplicas

        /// <inheritdoc />
        public async Task<IGetReplicaResult> GetAnyReplicaAsync(string id, GetAnyReplicaOptions? options = null)
        {
            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            options ??= GetAnyReplicaOptions.Default;

            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.GetAnyReplica, options.RequestSpanValue);
            var snapshot = _bucket.ConfigSnapshot;
            var vBucket = VBucketForReplicas(snapshot, id);
            var indexesInGroup = ResolveZoneAwareGroupIndexes(snapshot, id, vBucket, options.ReadPreferenceValue);

            var tasks = indexesInGroup is null
                ? GetTasksForAllReplicas(vBucket, id, rootSpan, options)
                : GetTasksForServerGroup(vBucket, indexesInGroup, id, rootSpan, options);

            var firstCompleted = TaskHelpers.WhenAnySuccessful(tasks, options.TokenValue);
            try
            {
                await firstCompleted.ConfigureAwait(false);
            }
            catch (AggregateException e)
            {
                throw new DocumentUnretrievableException(e);
            }

            return firstCompleted.Result;
        }

        /// <inheritdoc />
        public async Task<IGetReplicaResult> GetReplicaAsync(string id, GetReplicaStrategy strategy, GetReplicaOptions? options = null)
        {
            _bucket.ThrowIfBootStrapFailed();

            if (strategy is null) throw new InvalidArgumentException($"Parameter {nameof(strategy)} cannot be null.");

            options ??= GetReplicaOptions.Default;

            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.ReplicaRead, options.RequestSpanValue);
            using var getOp = new ReplicaRead<byte[]>(id, strategy)
            {
                Span = rootSpan
            };
            using var ctp = await PrepareAsync(getOp, options).ConfigureAwait(false);
            await _bucket.RetryAsync(getOp, ctp.TokenPair).ConfigureAwait(false);

            return new GetReplicaResult(getOp.ExtractBody(), getOp.Transcoder, _getLogger, _fallbackTypeSerializerProvider)
            {
                Id = getOp.Key,
                Cas = getOp.Cas,
                OpCode = getOp.OpCode,
                Flags = getOp.Flags,
                Header = getOp.Header,
                IsActive = false
            };
        }

        private string ZoneAwareUnretrievableMessage(string id) =>
            $"Either neither the primary or replicas for Document: {id}" +
            $" live in the selected Server Group: {_preferredServerGroup}," +
            $" or no node/group matches could be made from the config.";

        /// <summary>
        /// The preferred server group node indexes to read the document from, or null when every replica
        /// should be read: either no preference was asked for, or the group cannot serve the document and
        /// the fallback was asked for.
        /// </summary>
        /// <exception cref="DocumentUnretrievableException">
        /// The group cannot serve the document and no fallback was asked for, or no group was selected in
        /// the <see cref="ClusterOptions"/> at all, which no read preference can work around.
        /// </exception>
        private int[]? ResolveZoneAwareGroupIndexes(ConfigSnapshot snapshot, string id, VBucket vBucket,
            InternalReadPreference readPreference)
        {
            if (readPreference == InternalReadPreference.NoPreference)
            {
                return null;
            }

            if (_preferredServerGroup is null)
            {
                throw new DocumentUnretrievableException(NoPreferredServerGroupMessage);
            }

            if (GetPreferredServerGroupIndexes(snapshot.Config) is { } indexesInGroup && GroupHoldsDocument(vBucket, indexesInGroup))
            {
                return indexesInGroup;
            }

            if (readPreference != InternalReadPreference.SelectedServerGroupWithFallback)
            {
                throw new DocumentUnretrievableException(ZoneAwareUnretrievableMessage(id));
            }

            Logger.LogDebug("Falling back to all replicas with no server group preference for {Id}", Redactor.UserData(id));
            return null;
        }

        /// <summary>
        /// The node indexes of the preferred server group, or null when the group is unset, when no
        /// node/group pairs could be made from the config, or when the group holds no nodes.
        /// </summary>
        private int[]? GetPreferredServerGroupIndexes(BucketConfig? config)
        {
            if (_preferredServerGroup is null
                || config?.ServerGroupNodeIndexes is not { } groupNodeIndexes
                || !groupNodeIndexes.TryGetValue(_preferredServerGroup, out var indexesInGroup)
                || indexesInGroup is not { Length: > 0 })
            {
                return null;
            }

            return indexesInGroup;
        }

        /// <summary>
        /// Whether the given group node indexes hold the primary or any replica of the document.
        /// </summary>
        private static bool GroupHoldsDocument(VBucket vBucket, int[] indexesInGroup) =>
            indexesInGroup.Contains(vBucket.Primary)
            || vBucket.Replicas.Any(index => index > -1 && indexesInGroup.Contains(index));

        private VBucket VBucketForReplicas(ConfigSnapshot snapshot, string id, [CallerMemberName]string caller = "AnyReplica")
        {
            var vBucket = (VBucket)snapshot.KeyMapper!.MapKey(id);

            if (!vBucket.HasReplicas)
                Logger.LogWarning("Call to {Caller} for key [{Id}] but none are configured. Only the active document will be retrieved", caller, Redactor.UserData(id));
            return vBucket;
        }

        /// <inheritdoc />
        public IEnumerable<Task<IGetReplicaResult>> GetAllReplicasAsync(string id,
            GetAllReplicasOptions? options = null)
        {
            //sanity check for deferred bootstrapping errors
            _bucket.ThrowIfBootStrapFailed();

            options ??= GetAllReplicasOptions.Default;

            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.GetAllReplicas, options.RequestSpanValue);
            var snapshot = _bucket.ConfigSnapshot;
            var vBucket = VBucketForReplicas(snapshot, id);
            var indexesInGroup = ResolveZoneAwareGroupIndexes(snapshot, id, vBucket, options.ReadPreferenceValue);

            return indexesInGroup is null
                ? GetTasksForAllReplicas(vBucket, id, rootSpan, options)
                : GetTasksForServerGroup(vBucket, indexesInGroup, id, rootSpan, options);
        }

        /// <inheritdoc />
        public IAsyncEnumerable<IGetReplicaResult> GetAllReplicasStreamAsync(string id,
            GetAllReplicasOptions? options = null)
        {
            // The stream below only runs once enumerated, so anything that must fail at the call site
            // is resolved here, as LookupInAllReplicasAsync does.
            _bucket.ThrowIfBootStrapFailed();

            var opts = options?.AsReadOnly() ?? GetAllReplicasOptions.DefaultReadOnly;
            var snapshot = _bucket.ConfigSnapshot;
            var vBucket = VBucketForReplicas(snapshot, id);
            var indexesInGroup = ResolveZoneAwareGroupIndexes(snapshot, id, vBucket, opts.ReadPreference);

            return GetAllReplicasInCompletionOrderAsync(id, opts, vBucket, indexesInGroup);
        }

        private async IAsyncEnumerable<IGetReplicaResult> GetAllReplicasInCompletionOrderAsync(string id,
            GetAllReplicasOptions.ReadOnly opts,
            VBucket vBucket,
            int[]? indexesInGroup,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Kv.GetAllReplicas, opts.RequestSpan);

            // Either the options token or the token passed to the enumerator, such as by
            // WithCancellation, cancels the reads.
            var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(opts.Token, cancellationToken);
            Task<Task<IGetReplicaResult>>[]? ordered = null;
            var consumed = 0;
            try
            {
                var linkedOpts = opts with { Token = linkedSource.Token };
                var tasks = indexesInGroup is null
                    ? GetTasksForAllReplicas(vBucket, id, rootSpan, linkedOpts)
                    : GetTasksForServerGroup(vBucket, indexesInGroup, id, rootSpan, linkedOpts);

                ordered = TaskHelpers.InCompletionOrder(tasks);
                while (consumed < ordered.Length)
                {
                    var next = ordered[consumed++];
                    IGetReplicaResult result;
                    try
                    {
                        result = await (await next.ConfigureAwait(false)).ConfigureAwait(false);
                    }
                    catch (CouchbaseException e)
                    {
                        // A read of the active or of one replica failed, such as a timeout or a document
                        // that is not on that replica. Like LookupInAllReplicas, leave it out of the
                        // stream rather than faulting the stream. Log it, because an empty stream
                        // alone cannot tell a missing document from a failed read.
                        Logger.LogDebug(e, "A read for GetAllReplicasStreamAsync of [{Id}] failed and is left out of the stream.",
                            Redactor.UserData(id));
                        continue;
                    }
                    catch (OperationCanceledException e) when (e.NeedsCallerToken(opts.Token, cancellationToken))
                    {
                        throw e.WithCallerToken(opts.Token, cancellationToken);
                    }

                    yield return result;
                }
            }
            finally
            {
                // The caller stopped early or the stream threw: stop the reads still in progress.
                linkedSource.CancelAndDispose();

                // A result holds a pooled response buffer and the caller owns only those it was
                // given, so dispose the rest, including reads that finish after this point.
                if (ordered is not null)
                {
                    TaskHelpers.DisposeWhenCompleted(ordered.Skip(consumed).Select(finished => finished.Unwrap()));
                }
            }
        }

        /// <summary>
        /// The replica numbers, meaning positions in the chain after the active, that are not -1 in this map.
        /// With group node indexes, only the replicas on a node of the group. The group filter runs once, on this map.
        /// Each read looks up the node of its replica number when it is sent, meaning a read can go to a node outside
        /// the group when a newer map arrives during the call, or when a refused read follows the forward map.
        /// </summary>
        private static List<short> GetReplicaNumbers(VBucket vBucket, int[]? indexesInGroup)
        {
            var chain = vBucket.Replicas;
            var numbers = new List<short>(chain.Length);
            for (short number = 0; number < chain.Length; number++)
            {
                var server = chain[number];
                if (server > -1 && (indexesInGroup is null || Array.IndexOf(indexesInGroup, server) >= 0))
                {
                    numbers.Add(number);
                }
            }

            return numbers;
        }

        private List<Task<IGetReplicaResult>> GetTasksForAllReplicas(VBucket vBucket, string id, IRequestSpan span,
            ITranscoderOverrideOptions options)
        {
            var tasks = new List<Task<IGetReplicaResult>> { GetPrimary(id, span, options) };

            tasks.AddRange(GetReplicaNumbers(vBucket, null).Select(number => GetReplica(id, number, span, options)));

            return tasks;
        }

        private List<Task<IGetReplicaResult>> GetTasksForServerGroup(VBucket vBucket, int[] indexesInGroup, string id,
            IRequestSpan span, ITranscoderOverrideOptions options)
        {
            var tasks = GetReplicaNumbers(vBucket, indexesInGroup)
                .Select(number => GetReplica(id, number, span, options))
                .ToList();

            if (indexesInGroup.Contains(vBucket.Primary))
            {
                tasks.Add(GetPrimary(id, span, options));
            }

            return tasks;
        }

        private async Task<IGetReplicaResult> GetPrimary(string id, IRequestSpan span,
            ITranscoderOverrideOptions options)
        {
            using var childSpan = _tracer.RequestSpan(OuterRequestSpans.ServiceSpan.Kv.Get, span);
            using var getOp = new Get<object>
            {
                Key = id,
                Span = childSpan
            };
            using var ctp =
                await PrepareAsync(getOp, (ITimeoutOptions) options).ConfigureAwait(false);
            await _bucket.RetryAsync(getOp, ctp.TokenPair).ConfigureAwait(false);
            return new GetReplicaResult(getOp.ExtractBody(), getOp.Transcoder, _getLogger, _fallbackTypeSerializerProvider)
            {
                Id = getOp.Key,
                Cas = getOp.Cas,
                OpCode = getOp.OpCode,
                Flags = getOp.Flags,
                Header = getOp.Header,
                IsActive = true
            };
        }

        private async Task<IGetReplicaResult> GetReplica(string id, short replicaNumber, IRequestSpan span,
            ITranscoderOverrideOptions options)
        {
            using var childSpan = _tracer.RequestSpan(OuterRequestSpans.ServiceSpan.Kv.ReplicaRead, span);
            using var getOp = new ReplicaRead<object>(id, replicaNumber)
            {
                Key = id,
                Span = childSpan
            };
            using var ctp =
                await PrepareAsync(getOp, (ITimeoutOptions) options).ConfigureAwait(false);
            await _bucket.RetryAsync(getOp, ctp.TokenPair).ConfigureAwait(false);
            return new GetReplicaResult(getOp.ExtractBody(), getOp.Transcoder, _getLogger, _fallbackTypeSerializerProvider)
            {
                Id = getOp.Key,
                Cas = getOp.Cas,
                OpCode = getOp.OpCode,
                Flags = getOp.Flags,
                Header = getOp.Header,
                IsActive = false
            };
        }

        #endregion

        #region Operation Preparation

        /// <summary>
        /// Prepares a key/value operation for dispatch: resolves the collection ID if this bucket
        /// supports collections, stamps the operation with this collection's identity, applies the
        /// configured services, and rents the retry/timeout token source needed to send it.
        /// </summary>
        /// <param name="op">The operation to prepare.</param>
        /// <param name="options">Options for the operation.</param>
        /// <returns>
        /// The rented token source, which the caller owns and must dispose. The caller needs its
        /// <c>TokenPair</c> in order to dispatch, which is what stops this method from being
        /// skipped when a new operation is added: see NCBC-4285, where <c>GetPrimary</c> was a
        /// near-identical copy of <c>GetReplica</c> that never resolved its collection ID.
        /// </returns>
        private async Task<CancellationTokenPairSourceWrapper> PrepareAsync(OperationBase op,
            ITimeoutOptions options)
        {
            await EnsureCollectionIdAsync(op.Span).ConfigureAwait(false);

            op.BucketName = _bucket.Name;
            op.SName = ScopeName;
            op.CName = Name;
            op.Cid = Cid;

            _operationConfigurator.Configure(op, options);

            return CreateRetryTimeoutCancellationTokenSource(options, op);
        }

        /// <summary>
        /// Resolves the collection ID, if this bucket supports collections and it is not already
        /// cached.
        /// </summary>
        /// <remarks>
        /// Prefer <see cref="PrepareAsync"/>, which does this as well and cannot be skipped. This is
        /// separate only for the range scan path: <see cref="PartitionScan"/> builds its own
        /// operations and reads <see cref="Cid"/> directly, so the ID has to be resolved before it
        /// is handed this collection.
        /// </remarks>
        /// <param name="parentSpan">The span of the operation that needs the ID. The get_collection_id span goes under it.</param>
        private async ValueTask EnsureCollectionIdAsync(IRequestSpan parentSpan)
        {
            if (!_bucket.SupportsCollections)
            {
                if (!IsDefaultCollection)
                {
                    //Asking for a named collection on a cluster that has none cannot be satisfied.
                    //Say so at the boundary rather than sending an operation whose collection the
                    //server has no way to resolve, which used to surface as CollectionNotFound after
                    //the full KvTimeout. Matches the JVM's
                    //BaseKeyValueRequest.encodedExternalKeyWithCollection.
                    throw new FeatureNotAvailableException(
                        "Collections are not supported by this cluster or bucket, so the collection " +
                        $"'{ScopeName}.{Name}' cannot be used.");
                }

                //Only the default collection exists here - a memcached bucket, or a pre-7.0 server.
                //The connection may still have negotiated collections in HELO, in which case the
                //server reads a leb128 collection ID from the start of every key, and the correct
                //value is 0. Leaving it null is why every KV operation against a memcached bucket
                //failed with CollectionNotFound after burning the full KvTimeout.
                Cid ??= DefaultCollectionId;
                return;
            }

            if (IsDefaultCollection)
            {
                //The default scope and collection are defined to be collection ID 0, so there is
                //nothing to look up. This saves a GET_CID round trip on the first operation against
                //every default collection, which is most of them.
                Cid ??= DefaultCollectionId;
                return;
            }

            //Check to see if the CID is needed
            if (RequiresCid())
            {
                //Get the collection ID
                await PopulateCidAsync(parentSpan: parentSpan).ConfigureAwait(false);
            }
        }


        #endregion

        #region GET_CID

        /// <summary>
        /// Servers 7.0 and above support collections and require the CID to be fetched.
        /// Earlier versions of the server may support collections in dev-preview mode so
        /// we check to see if its been enabled via the results of the HELLO command.
        /// </summary>
        /// <returns>true if the server supports collections and the CID is null.</returns>
        private bool RequiresCid()
        {
            return !Cid.HasValue && _bucket.SupportsCollections;
        }

        /// <inheritdoc />
        public async ValueTask PopulateCidAsync(bool retryIfFailure = true, bool forceUpdate = false,
            IRequestSpan? parentSpan = null)
        {
            // Short-circuit if we have the CID already
            if (!forceUpdate && Cid.HasValue)
            {
                return;
            }

            // old servers do not support collections so we exit
            if (!_bucket.SupportsCollections)
            {
                return;
            }

            if (forceUpdate)
            {
                Cid = await GetCidWithFallbackAsync(retryIfFailure, parentSpan).ConfigureAwait(false);
                lock (_cidLock)
                {
                    GetCidLazyRetry = null;
                    GetCidLazyNoRetry = null;
                }

                return;
            }
            else
            {
                //Concurrent callers share one lookup. Its get_collection_id span goes under the span of the
                //caller that started it, so only create the lazy this caller uses: a lazy created
                //here but started later by another caller would put the span under this one.
                Lazy<Task<uint?>> lookup;
                lock (_cidLock)
                {
                    lookup = retryIfFailure
                        ? GetCidLazyRetry ??= new Lazy<Task<uint?>>(
                            () => GetCidWithFallbackAsync(retryIfFailure: true, parentSpan),
                            LazyThreadSafetyMode.ExecutionAndPublication)
                        : GetCidLazyNoRetry ??= new Lazy<Task<uint?>>(
                            () => GetCidWithFallbackAsync(retryIfFailure: false, parentSpan),
                            LazyThreadSafetyMode.ExecutionAndPublication);
                }

                try
                {
                    Cid = await lookup.Value.ConfigureAwait(false);

                    // The lazy holds the span of the caller that started it. Drop the lazy when it is done,
                    // so that the collection does not keep that span alive. Only drop it if it is still the
                    // current one: after a forced refresh, the field can hold a newer lookup.
                    lock (_cidLock)
                    {
                        if (ReferenceEquals(GetCidLazyRetry, lookup))
                        {
                            GetCidLazyRetry = null;
                        }

                        if (ReferenceEquals(GetCidLazyNoRetry, lookup))
                        {
                            GetCidLazyNoRetry = null;
                        }
                    }
                }
                catch (Exception)
                {
                    lock (_cidLock)
                    {
                        GetCidLazyRetry = null;
                        GetCidLazyNoRetry = null;
                    }

                    throw;
                }
            }

            Logger.LogDebug("Completed fetching CID for {scope}.{collection}", ScopeName, Name);
        }

        /// <summary>
        /// Sends the scope/collection in the key or the operation body as content based on the flag.
        /// </summary>
        /// <param name="fullyQualifiedName">The fully qualified scope.collection name.</param>
        /// <param name="sendAsBody">true to send as the body; false in the key for dev-preview (pre-7.0 servers). </param>
        /// <param name="retryIfFailure">true to retry the CID operation if it fails.</param>
        /// <param name="parentSpan">The span of the operation that needs the ID.</param>
        /// <returns></returns>
        private async Task<uint?> GetCidAsync(string fullyQualifiedName, bool sendAsBody, bool retryIfFailure,
            IRequestSpan? parentSpan)
        {
            using var rootSpan = RootSpan(OuterRequestSpans.ServiceSpan.Internal.GetCollectionId, parentSpan);
            using var getCid = new GetCid
            {
                Opaque = SequenceGenerator.GetNext(),
                Span = rootSpan,
                SName = ScopeName,
                CName = Name
            };

            if (sendAsBody)
            {
                getCid.Content = fullyQualifiedName;
            }
            else
            {
                getCid.Key = fullyQualifiedName;
            }

            var options = new GetOptions();
            _operationConfigurator.Configure(getCid, options.Transcoder(_rawStringTranscoder));
            using var ctp = CreateRetryTimeoutCancellationTokenSource(options, getCid);
            var status = retryIfFailure
                ? await _bucket.RetryAsync(getCid, ctp.TokenPair).ConfigureAwait(false)
                : await _bucket.SendAsync(getCid, ctp.TokenPair).ConfigureAwait(false);

            var resultWithValue = getCid.GetValueAsUint();

            if (status == ResponseStatus.Success && !resultWithValue.HasValue)
            {
                //GetValueAsUint returns null for a Success response whose body is empty or cannot be
                //parsed. That null used to be assigned to Cid and carried to the wire; it now fails
                //at framing time, but with a message about the operation rather than about the
                //lookup, so name what actually happened while we still know it. The deliberate null
                //from GetCidWithFallbackAsync's UnsupportedException path is untouched: that one
                //means the server has no collections, which is a different answer.
                ThrowHelper.ThrowCollectionIdNotResolvedException(ScopeName, Name);
            }

            return resultWithValue;
        }

        private async Task<uint?> GetCidWithFallbackAsync(bool retryIfFailure, IRequestSpan? parentSpan)
        {
            var fullyQualifiedName = $"{ScopeName}.{Name}";
            try
            {
                return await GetCidAsync(fullyQualifiedName, true, retryIfFailure, parentSpan).ConfigureAwait(false);
            }
            catch (Core.Exceptions.TimeoutException)
            {
                throw;
            }
            catch (Exception e)
            {
                Logger.LogInformation(e, "Possible non-terminal error fetching CID. Cluster may be in Dev-Preview mode.");
                if (e is InvalidArgumentException)
                    try
                    {
                        //if this is encountered were on a older server pre-cheshire cat changes
                        return await GetCidAsync($"{ScopeName}.{Name}", false, retryIfFailure, parentSpan).ConfigureAwait(false);
                    }
                    catch (UnsupportedException)
                    {
                        //an older server without collections enabled
                        Logger.LogInformation("Collections are not supported on this server version.");
                        return null;
                    }
                else
                {
                    throw;
                }
            }
        }
        #endregion

        #region tracing



        internal IRequestSpan RootSpan(string operation, IRequestSpan? parentSpan = null)
        {
            var span = _tracer.RequestSpan(operation, parentSpan);
            if (span.CanWrite)
            {
                span.SetAttribute(OuterRequestSpans.Attributes.System.Key, OuterRequestSpans.Attributes.System.Value);
                span.SetAttribute(OuterRequestSpans.Attributes.Service, OuterRequestSpans.ServiceSpan.Kv.Name);
                span.SetAttribute(OuterRequestSpans.Attributes.BucketName, _bucket.Name);
                span.SetAttribute(OuterRequestSpans.Attributes.ScopeName, ScopeName);
                span.SetAttribute(OuterRequestSpans.Attributes.CollectionName, Name);
                span.SetAttribute(OuterRequestSpans.Attributes.Operation, operation);
            }

            return span;
        }
        #endregion

        #region Timeouts

        private CancellationTokenPairSourceWrapper CreateRetryTimeoutCancellationTokenSource(ITimeoutOptions options, IOperation op) =>
            CancellationTokenPairSourcePool.Shared.Rent(GetTimeout(options.Timeout, op), options.Token);

        #endregion

        #region Index Management

        private readonly LazyService<ICollectionQueryIndexManagerFactory> _lazyQueryIndexManagerFactory;

        // It isn't imperative that race conditions accessing this field the first time must
        // always return the same singleton. In the unlikely event two threads access it the
        // first time simultaneously one may receive a temporary extra instance but that's okay.
        private ICollectionQueryIndexManager? _queryIndexManager;

        public ICollectionQueryIndexManager QueryIndexes => _queryIndexManager ??= _lazyQueryIndexManagerFactory.GetValueOrThrow().Create(_bucket, this);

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
