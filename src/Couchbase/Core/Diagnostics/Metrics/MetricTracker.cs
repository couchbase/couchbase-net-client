#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Threading;
using Couchbase.Analytics;
using Couchbase.Core.Diagnostics.Metrics.AppTelemetry;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Retry.Query;
using Couchbase.Core.Retry.Search;
using Couchbase.Utils;
using Couchbase.Views;


namespace Couchbase.Core.Diagnostics.Metrics
{
    /// <summary>
    /// Constants for Couchbase .NET metrics.
    /// </summary>
    public static class CouchbaseMetrics
    {
        /// <summary>
        /// The name of the legacy Couchbase meter.
        /// </summary>
        public const string MeterName = "CouchbaseNetClient";

        /// <summary>
        /// The name of the modern Couchbase meter (following OTel semantic conventions).
        /// </summary>
        public const string ModernMeterName = "CouchbaseNetClient.Modern";
    }

    /// <summary>
    /// Methods for easily tracking metrics via the .NET metrics system.
    /// </summary>
    internal static class MetricTracker
    {
        public const string MeterName = CouchbaseMetrics.MeterName;
        public const string ModernMeterName = CouchbaseMetrics.ModernMeterName;

        public static class Names
        {
            // ReSharper disable MemberHidesStaticFromOuterClass

            // Legacy metric names
            public const string Connections = "db.couchbase.connections";
            public const string Operations = "db.couchbase.operations";
            public const string OperationCounts = "db.couchbase.operations.count";
            public const string OperationStatus = "db.couchbase.operations.status";
            public const string Orphans = "db.couchbase.orphans";
            public const string Retries = "db.couchbase.retries";
            public const string SendQueueFullErrors = "db.couchbase.sendqueue.fullerrors";
            public const string SendQueueLength = "db.couchbase.sendqueue.length";
            public const string Timeouts = "db.couchbase.timeouts";

            // Modern metric names (OTel semantic conventions)
            public const string ModernOperations = "db.client.operation.duration";

            // ReSharper restore MemberHidesStaticFromOuterClass
        }

        #region Legacy Meter and Instruments

        private static readonly Meter LegacyMeter = new(MeterName, "1.0.0");

        private static readonly Histogram<long> LegacyOperations =
            LegacyMeter.CreateHistogram<long>(name: Names.Operations,
                unit: "us",
                description: "Duration of operations, excluding retries");

        private static readonly Counter<long> LegacyOperationCounts =
            LegacyMeter.CreateCounter<long>(name: Names.OperationCounts,
                unit: "{operations}",
                description: "Number of operations executed");

        private static readonly Counter<long> LegacyResponseStatus =
            LegacyMeter.CreateCounter<long>(name: Names.OperationStatus,
                unit: "{operations}",
                description: "KVResponse");

        private static readonly Counter<long> LegacyOrphans =
            LegacyMeter.CreateCounter<long>(name: Names.Orphans,
                unit: "{operations}",
                description: "Number of operations sent which did not receive a response");

        private static readonly Counter<long> LegacyRetries =
            LegacyMeter.CreateCounter<long>(name: Names.Retries,
                unit: "{operations}",
                description: "Number of operations retried");

        private static readonly Counter<long> LegacySendQueueFullErrors =
            LegacyMeter.CreateCounter<long>(name: Names.SendQueueFullErrors,
                unit: "{operations}",
                description: "Number operations rejected due to a full send queue");

        private static readonly Counter<long> LegacyTimeouts =
            LegacyMeter.CreateCounter<long>(name: Names.Timeouts,
                unit: "{operations}",
                description: "Number of operations timed out");

        #endregion

        #region Modern Meter and Instruments

        private static readonly Meter ModernMeter = new(ModernMeterName, "1.0.1");

        private static readonly Histogram<double> ModernOperations =
            ModernMeter.CreateHistogram<double>(name: Names.ModernOperations,
                unit: "s",
                description: "Duration of database client operations");

        // Note: The following counters are intentionally omitted from the modern meter
        // as they are redundant with the histogram data:
        // - OperationCounts: redundant with histogram count
        // - OperationStatus: included in outcome tag on histogram
        // - Timeouts: included in outcome tag on histogram

        private static readonly Counter<long> ModernOrphans =
            ModernMeter.CreateCounter<long>(name: Names.Orphans,
                unit: "{operations}",
                description: "Number of operations sent which did not receive a response");

        private static readonly Counter<long> ModernRetries =
            ModernMeter.CreateCounter<long>(name: Names.Retries,
                unit: "{operations}",
                description: "Number of operations retried");

        private static readonly Counter<long> ModernSendQueueFullErrors =
            ModernMeter.CreateCounter<long>(name: Names.SendQueueFullErrors,
                unit: "{operations}",
                description: "Number operations rejected due to a full send queue");

        #endregion

        static MetricTracker()
        {
            // Due to lazy initialization, we should initialize Observable metrics here rather than static fields

            // Legacy observable gauges
            LegacyMeter.CreateObservableGauge(name: Names.Connections,
                unit: "{connections}",
                observeValue: () => new Measurement<int>(MultiplexingConnection.GetConnectionCount(),
                    new KeyValuePair<string, object?>(OuterRequestSpans.Attributes.Service, OuterRequestSpans.ServiceSpan.Kv.Name)),
                description: "Number of active connections");

            LegacyMeter.CreateObservableGauge(name: Names.SendQueueLength,
                unit: "{operations}",
                observeValue: () => new Measurement<int>(ConnectionPoolBase.GetSendQueueLength(),
                    new KeyValuePair<string, object?>(OuterRequestSpans.Attributes.Service, OuterRequestSpans.ServiceSpan.Kv.Name)),
                description: "Number of operations queued to be sent");

            // Modern observable gauges use the same data with different tag names
            ModernMeter.CreateObservableGauge(name: Names.Connections,
                unit: "{connections}",
                observeValue: () => new Measurement<int>(MultiplexingConnection.GetConnectionCount(),
                    new KeyValuePair<string, object?>(ModernAttributes.Service, OuterRequestSpans.ServiceSpan.Kv.Name)),
                description: "Number of active connections");

            ModernMeter.CreateObservableGauge(name: Names.SendQueueLength,
                unit: "{operations}",
                observeValue: () => new Measurement<int>(ConnectionPoolBase.GetSendQueueLength(),
                    new KeyValuePair<string, object?>(ModernAttributes.Service, OuterRequestSpans.ServiceSpan.Kv.Name)),
                description: "Number of operations queued to be sent");
        }

        /// <summary>
        /// Modern attribute names following OTel semantic conventions.
        /// </summary>
        private static class ModernAttributes
        {
            public const string SystemName = "db.system.name";
            public const string SystemValue = "couchbase";
            public const string Service = "couchbase.service";
            public const string Operation = "db.operation.name";
            public const string Namespace = "db.namespace";
            public const string ScopeName = "couchbase.scope.name";
            public const string CollectionName = "couchbase.collection.name";
            public const string Outcome = "error.type";
            public const string ClusterName = "couchbase.cluster.name";
            public const string ClusterUuid = "couchbase.cluster.uuid";
        }

        public static class KeyValue
        {
            /// <summary>
            /// Tracks the first attempt of an operation.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void TrackOperation(OperationBase operation, TimeSpan duration, Type? errorType) =>
                TrackOperation(operation.OpCode, operation.BucketName, operation.SName, operation.CName,
                    operation.Span, duration, errorType);

            /// <summary>
            /// Tracks a request the server sent on a KV connection, such as a config push. It has no bucket, scope
            /// or collection tag and no duration.
            /// </summary>
            public static void TrackServerRequest(OpCode opCode) =>
                TrackOperation(opCode, bucketName: null, scopeName: null, collectionName: null, span: null,
                    TimeSpan.Zero, errorType: null);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static void TrackOperation(OpCode opCode, string? bucketName, string? scopeName,
                string? collectionName, IRequestSpan? span, TimeSpan duration, Type? errorType)
            {
                // Legacy metrics
                var legacyTags = new TagList
                {
                    { OuterRequestSpans.Attributes.Service, OuterRequestSpans.ServiceSpan.Kv.Name },
                    { OuterRequestSpans.Attributes.Operation, opCode.ToMetricTag() },
                    { OuterRequestSpans.Attributes.BucketName, bucketName },
                    { OuterRequestSpans.Attributes.ScopeName, scopeName },
                    { OuterRequestSpans.Attributes.CollectionName, collectionName },
                    { OuterRequestSpans.Attributes.Outcome, GetOutcome(errorType) },
                };

                legacyTags.AddClusterLabelsIfProvided(span);

                LegacyOperations.Record(duration.ToMicroseconds(), legacyTags);
                LegacyOperationCounts.Add(1, legacyTags);

                // Modern metrics
                var modernTags = new TagList
                {
                    { ModernAttributes.SystemName, ModernAttributes.SystemValue },
                    { ModernAttributes.Service, OuterRequestSpans.ServiceSpan.Kv.Name },
                    { ModernAttributes.Operation, opCode.ToMetricTag() },
                    { ModernAttributes.Namespace, bucketName },
                    { ModernAttributes.ScopeName, scopeName },
                    { ModernAttributes.CollectionName, collectionName },
                    { ModernAttributes.Outcome, GetOutcome(errorType) },
                };

                AddModernClusterLabels(ref modernTags, span);

                ModernOperations.Record(duration.TotalSeconds, modernTags);
            }

            /// <summary>
            /// Tracks the response status for each response from the server.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void TrackResponseStatus(OpCode opCode, ResponseStatus status)
            {
                LegacyResponseStatus.Add(1,
                    new(OuterRequestSpans.Attributes.Service, OuterRequestSpans.ServiceSpan.Kv.Name),
                    new(OuterRequestSpans.Attributes.Operation, opCode.ToMetricTag()),
                    new(OuterRequestSpans.Attributes.ResponseStatus, status));
            }

            /// <summary>
            /// Tracks an operation retry.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void TrackRetry(OpCode opCode)
            {
                LegacyRetries.Add(1,
                    new(OuterRequestSpans.Attributes.Service, OuterRequestSpans.ServiceSpan.Kv.Name),
                    new(OuterRequestSpans.Attributes.Operation, opCode.ToMetricTag()));

                ModernRetries.Add(1,
                    new(ModernAttributes.Service, OuterRequestSpans.ServiceSpan.Kv.Name),
                    new(ModernAttributes.Operation, opCode.ToMetricTag()));
            }

            /// <summary>
            /// Track an orphaned operation.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void TrackOrphaned()
            {
                LegacyOrphans.Add(1,
                    new KeyValuePair<string, object?>(OuterRequestSpans.Attributes.Service,
                        OuterRequestSpans.ServiceSpan.Kv.Name));

                ModernOrphans.Add(1,
                    new KeyValuePair<string, object?>(ModernAttributes.Service,
                        OuterRequestSpans.ServiceSpan.Kv.Name));
            }

            /// <summary>
            /// Tracks an operation rejected due to a full connection pool send queue.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void TrackSendQueueFull()
            {
                LegacySendQueueFullErrors.Add(1,
                    new KeyValuePair<string, object?>(OuterRequestSpans.Attributes.Service,
                        OuterRequestSpans.ServiceSpan.Kv.Name));

                ModernSendQueueFullErrors.Add(1,
                    new KeyValuePair<string, object?>(ModernAttributes.Service,
                        OuterRequestSpans.ServiceSpan.Kv.Name));
            }

            /// <summary>
            /// Tracks an operation which has failed due to a timeout.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void TrackTimeout(OpCode opCode)
            {
                LegacyTimeouts.Add(1,
                    new(OuterRequestSpans.Attributes.Service, OuterRequestSpans.ServiceSpan.Kv.Name),
                    new(OuterRequestSpans.Attributes.Operation, opCode.ToMetricTag()));
            }
        }

        public static class N1Ql
        {
            /// <summary>
            /// Tracks the first attempt of an operation.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void TrackOperation(QueryRequest queryRequest, TimeSpan duration, Type? errorType)
            {
                // Legacy metrics
                var legacyTags = new TagList
                {
                    new(OuterRequestSpans.Attributes.Service, OuterRequestSpans.ServiceSpan.N1QLQuery),
                    new(OuterRequestSpans.Attributes.Operation, OuterRequestSpans.ServiceSpan.N1QLQuery),
                    new(OuterRequestSpans.Attributes.BucketName, queryRequest.Options?.BucketName),
                    new(OuterRequestSpans.Attributes.ScopeName, queryRequest.Options?.ScopeName),
                    new(OuterRequestSpans.Attributes.Outcome, GetOutcome(errorType))
                };

                legacyTags.AddClusterLabelsIfProvided(queryRequest.Options?.RequestSpanValue);
                LegacyOperations.Record(duration.ToMicroseconds(), legacyTags);

                // Modern metrics
                var modernTags = new TagList
                {
                    new(ModernAttributes.SystemName, ModernAttributes.SystemValue),
                    new(ModernAttributes.Service, OuterRequestSpans.ServiceSpan.N1QLQuery),
                    new(ModernAttributes.Operation, OuterRequestSpans.ServiceSpan.N1QLQuery),
                    new(ModernAttributes.Namespace, queryRequest.Options?.BucketName),
                    new(ModernAttributes.ScopeName, queryRequest.Options?.ScopeName),
                    new(ModernAttributes.Outcome, GetOutcome(errorType))
                };

                AddModernClusterLabels(ref modernTags, queryRequest.Options?.RequestSpanValue);
                ModernOperations.Record(duration.TotalSeconds, modernTags);
            }
        }

        public static class Analytics
        {
            /// <summary>
            /// Tracks the first attempt of an operation.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void TrackOperation(AnalyticsRequest analyticsRequest, TimeSpan duration, Type? errorType)
            {
                // Legacy metrics
                var legacyTags = new TagList
                {
                    new(OuterRequestSpans.Attributes.Service, OuterRequestSpans.ServiceSpan.AnalyticsQuery),
                    new(OuterRequestSpans.Attributes.BucketName, analyticsRequest.Options?.BucketName),
                    new(OuterRequestSpans.Attributes.ScopeName, analyticsRequest.Options?.ScopeName),
                    new(OuterRequestSpans.Attributes.Outcome, GetOutcome(errorType))
                };

                legacyTags.AddClusterLabelsIfProvided(analyticsRequest.Options?.RequestSpanValue);
                LegacyOperations.Record(duration.ToMicroseconds(), legacyTags);

                // Modern metrics
                var modernTags = new TagList
                {
                    new(ModernAttributes.SystemName, ModernAttributes.SystemValue),
                    new(ModernAttributes.Service, OuterRequestSpans.ServiceSpan.AnalyticsQuery),
                    new(ModernAttributes.Namespace, analyticsRequest.Options?.BucketName),
                    new(ModernAttributes.ScopeName, analyticsRequest.Options?.ScopeName),
                    new(ModernAttributes.Outcome, GetOutcome(errorType))
                };

                AddModernClusterLabels(ref modernTags, analyticsRequest.Options?.RequestSpanValue);
                ModernOperations.Record(duration.TotalSeconds, modernTags);
            }
        }

        public static class Search
        {
            /// <summary>
            /// Tracks the first attempt of an operation.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void TrackOperation(FtsSearchRequest searchRequest, TimeSpan duration, Type? errorType)
            {
                // Legacy metrics
                var legacyTags = new TagList
                {
                    new(OuterRequestSpans.Attributes.Service, OuterRequestSpans.ServiceSpan.SearchQuery),
                    new(OuterRequestSpans.Attributes.ScopeName, searchRequest.Options?.ScopeName),
                    new(OuterRequestSpans.Attributes.Outcome, GetOutcome(errorType))
                };

                legacyTags.AddClusterLabelsIfProvided(searchRequest.Options?.RequestSpanValue);
                LegacyOperations.Record(duration.ToMicroseconds(), legacyTags);

                // Modern metrics
                var modernTags = new TagList
                {
                    new(ModernAttributes.SystemName, ModernAttributes.SystemValue),
                    new(ModernAttributes.Service, OuterRequestSpans.ServiceSpan.SearchQuery),
                    new(ModernAttributes.ScopeName, searchRequest.Options?.ScopeName),
                    new(ModernAttributes.Outcome, GetOutcome(errorType))
                };

                AddModernClusterLabels(ref modernTags, searchRequest.Options?.RequestSpanValue);
                ModernOperations.Record(duration.TotalSeconds, modernTags);
            }
        }

        public static class AppTelemetry
        {
#pragma warning disable CS0649 // Field is assigned via Volatile.Write
            private static IAppTelemetryCollector? _collector;
#pragma warning restore CS0649

            /// <summary>
            /// Register an AppTelemetryCollector to receive direct metric calls.
            /// </summary>
            internal static void Register(IAppTelemetryCollector collector)
                => Volatile.Write(ref _collector, collector);

            /// <summary>
            /// Unregister the current AppTelemetryCollector.
            /// </summary>
            internal static void Unregister()
                => Volatile.Write(ref _collector, null);

            /// <summary>
            /// Unregister <paramref name="collector"/>, if it is still the current AppTelemetryCollector. A collector
            /// that ends late does not remove one registered after it.
            /// </summary>
            internal static void Unregister(IAppTelemetryCollector collector)
                => Interlocked.CompareExchange(ref _collector, null, collector);

            /// <summary>
            /// Tracks an operation for AppTelemetry reporting.
            /// Calls directly through to the registered collector with typed values,
            /// avoiding TagList allocations and enum serialization overhead.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void TrackOperation(
                TimeSpan? duration,
                string? node,
                string? altNode,
                string? nodeUuid,
                AppTelemetryServiceType serviceType,
                AppTelemetryCounterType counterType,
                AppTelemetryRequestType? requestType = null,
                string? bucket = null)
            {
                Volatile.Read(ref _collector)?.IncrementMetrics(duration, node, altNode, nodeUuid,
                    serviceType, counterType, requestType, bucket);
            }

            /// <summary>
            /// Records a latency in the histogram only, with no counter. Used for a KV response that arrives after
            /// its attempt timed out, which was already counted.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void TrackLatency(
                TimeSpan latency,
                string? node,
                string? altNode,
                string? nodeUuid,
                AppTelemetryRequestType requestType,
                string? bucket)
            {
                Volatile.Read(ref _collector)?.RecordLatency(latency, node, altNode, nodeUuid, requestType, bucket);
            }

            /// <summary>
            /// Helper for Management/Eventing services to track errors as appropriate AppTelemetry counter types.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void TrackError(
                AppTelemetryServiceType serviceType,
                Exception ex,
                TimeSpan timeout,
                TimeSpan? elapsed,
                string node,
                string? altNode,
                string? nodeGuid)
            {
                if (ex is OperationCanceledException)
                {
                    if (elapsed?.CompareTo(timeout) >= 0)
                    {
                        TrackOperation(elapsed, node, altNode, nodeGuid, serviceType,
                            AppTelemetryCounterType.TimedOut);
                    }
                    else
                    {
                        TrackOperation(elapsed, node, altNode, nodeGuid, serviceType,
                            AppTelemetryCounterType.Canceled);
                    }
                }
            }
        }

        public static class Views
        {
            /// <summary>
            /// Tracks the first attempt of an operation.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            [Obsolete("The View service has been deprecated use the Query service instead.")]
            public static void TrackOperation(ViewQuery viewQuery, TimeSpan duration, Type? errorType)
            {
                // Legacy metrics
                var legacyTags = new TagList
                {
                    new(OuterRequestSpans.Attributes.Service, OuterRequestSpans.ServiceSpan.ViewQuery),
                    new(OuterRequestSpans.Attributes.BucketName, viewQuery.BucketName),
                    new(OuterRequestSpans.Attributes.Outcome, GetOutcome(errorType))
                };

                legacyTags.AddClusterLabelsIfProvided(((IViewQuery)viewQuery).RequestSpanValue);
                LegacyOperations.Record(duration.ToMicroseconds(), legacyTags);

                // Modern metrics
                var modernTags = new TagList
                {
                    new(ModernAttributes.SystemName, ModernAttributes.SystemValue),
                    new(ModernAttributes.Service, OuterRequestSpans.ServiceSpan.ViewQuery),
                    new(ModernAttributes.Namespace, viewQuery.BucketName),
                    new(ModernAttributes.Outcome, GetOutcome(errorType))
                };

                AddModernClusterLabels(ref modernTags, ((IViewQuery)viewQuery).RequestSpanValue);
                ModernOperations.Record(duration.TotalSeconds, modernTags);
            }
        }

        public static class Management
        {
            /// <summary>
            /// Starts tracking a management operation. Dispose to record the metric.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static OperationTracker StartOperation(
                string operationName,
                IRequestSpan? span,
                string? bucketName = null,
                string? scopeName = null,
                string? collectionName = null)
            {
                return new OperationTracker(operationName, span, bucketName, scopeName, collectionName);
            }

            /// <summary>
            /// A disposable tracker for management operations. Records metrics on dispose.
            /// </summary>
            public struct OperationTracker : IDisposable
            {
                private readonly string _operationName;
                private readonly IRequestSpan? _span;
                private readonly string? _bucketName;
                private readonly string? _scopeName;
                private readonly string? _collectionName;
                private readonly LightweightStopwatch _stopwatch;
                private Type? _errorType;

                internal OperationTracker(
                    string operationName,
                    IRequestSpan? span,
                    string? bucketName,
                    string? scopeName,
                    string? collectionName)
                {
                    _operationName = operationName;
                    _span = span;
                    _bucketName = bucketName;
                    _scopeName = scopeName;
                    _collectionName = collectionName;
                    _stopwatch = LightweightStopwatch.StartNew();
                    _errorType = null;
                }

                /// <summary>
                /// Records an error type for the operation.
                /// </summary>
                public void SetError(Exception e) => _errorType = e.GetType();

                /// <summary>
                /// Records the operation metrics.
                /// </summary>
                public void Dispose()
                {
                    TrackOperation(
                        _operationName,
                        _stopwatch.Elapsed,
                        _errorType,
                        _bucketName,
                        _scopeName,
                        _collectionName,
                        _span);
                }
            }

            /// <summary>
            /// Tracks the first attempt of an operation.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void TrackOperation(
                string operationName,
                TimeSpan duration,
                Type? errorType,
                string? bucketName = null,
                string? scopeName = null,
                string? collectionName = null,
                IRequestSpan? span = null)
            {
                // Legacy metrics
                var legacyTags = new TagList
                {
                    new(OuterRequestSpans.Attributes.Service, OuterRequestSpans.ServiceSpan.Management),
                    new(OuterRequestSpans.Attributes.Operation, operationName),
                    new(OuterRequestSpans.Attributes.Outcome, GetOutcome(errorType))
                };
                // Add these tags conditionally to prevent increasing cardinality unnecessarily
                if (bucketName is not null) legacyTags.Add(OuterRequestSpans.Attributes.BucketName, bucketName);
                if (scopeName is not null) legacyTags.Add(OuterRequestSpans.Attributes.ScopeName, scopeName);
                if (collectionName is not null) legacyTags.Add(OuterRequestSpans.Attributes.CollectionName, collectionName);

                legacyTags.AddClusterLabelsIfProvided(span);
                LegacyOperations.Record(duration.ToMicroseconds(), legacyTags);

                // Modern metrics
                var modernTags = new TagList
                {
                    new(ModernAttributes.SystemName, ModernAttributes.SystemValue),
                    new(ModernAttributes.Service, OuterRequestSpans.ServiceSpan.Management),
                    new(ModernAttributes.Operation, operationName),
                    new(ModernAttributes.Outcome, GetOutcome(errorType))
                };
                // Add these tags conditionally
                if (bucketName is not null) modernTags.Add(ModernAttributes.Namespace, bucketName);
                if (scopeName is not null) modernTags.Add(ModernAttributes.ScopeName, scopeName);
                if (collectionName is not null) modernTags.Add(ModernAttributes.CollectionName, collectionName);

                AddModernClusterLabels(ref modernTags, span);
                ModernOperations.Record(duration.TotalSeconds, modernTags);
            }
        }

        /// <summary>
        /// Metrics for Stellar (Protostellar / CNG) operations that flow through
        /// <see cref="Couchbase.Stellar.Core.Retry.StellarRetryHandler"/>.
        /// Mirrors the tag schema of <see cref="KeyValue"/> and <see cref="Management"/>
        /// so that the same OTel dashboards work across both paths.
        /// </summary>
        public static class Stellar
        {
            /// <summary>
            /// Tracks a completed Stellar operation (success or failure).
            /// Called from <c>StellarRequest.StopRecording</c>.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void TrackOperation(
                string serviceName,
                string operationName,
                TimeSpan duration,
                Type? errorType,
                string? bucketName = null,
                string? scopeName = null,
                string? collectionName = null,
                IRequestSpan? span = null)
            {
                // Legacy metrics
                var legacyTags = new TagList
                {
                    new(OuterRequestSpans.Attributes.Service, serviceName),
                    new(OuterRequestSpans.Attributes.Operation, operationName),
                    new(OuterRequestSpans.Attributes.Outcome, GetOutcome(errorType))
                };
                if (bucketName is not null) legacyTags.Add(OuterRequestSpans.Attributes.BucketName, bucketName);
                if (scopeName is not null) legacyTags.Add(OuterRequestSpans.Attributes.ScopeName, scopeName);
                if (collectionName is not null) legacyTags.Add(OuterRequestSpans.Attributes.CollectionName, collectionName);

                legacyTags.AddClusterLabelsIfProvided(span);
                LegacyOperations.Record(duration.ToMicroseconds(), legacyTags);

                // Modern metrics
                var modernTags = new TagList
                {
                    new(ModernAttributes.SystemName, ModernAttributes.SystemValue),
                    new(ModernAttributes.Service, serviceName),
                    new(ModernAttributes.Operation, operationName),
                    new(ModernAttributes.Outcome, GetOutcome(errorType))
                };
                if (bucketName is not null) modernTags.Add(ModernAttributes.Namespace, bucketName);
                if (scopeName is not null) modernTags.Add(ModernAttributes.ScopeName, scopeName);
                if (collectionName is not null) modernTags.Add(ModernAttributes.CollectionName, collectionName);

                AddModernClusterLabels(ref modernTags, span);
                ModernOperations.Record(duration.TotalSeconds, modernTags);
            }
        }

        private static void AddModernClusterLabels(ref TagList tagList, IRequestSpan? span)
        {
            if (span is RequestSpanWrapper wrapper)
            {
                var labels = wrapper.ClusterLabels;
                if (labels is not null)
                {
                    var clusterName = labels.ClusterName;
                    if (clusterName is not null)
                    {
                        tagList.Add(ModernAttributes.ClusterName, clusterName);
                    }

                    var clusterUuid = labels.ClusterUuid;
                    if (clusterUuid is not null)
                    {
                        tagList.Add(ModernAttributes.ClusterUuid, clusterUuid);
                    }
                }
            }
        }

        // internal for unit testing
        internal static string GetOutcome(Type? errorType)
        {
            if (errorType is null)
            {
                return "Success";
            }

            if (errorType == typeof(DocumentNotFoundException))
            {
                // Fast path for this common error type
                return "DocumentNotFound";
            }

            var couchbaseException = typeof(CouchbaseException);
            if (errorType == couchbaseException || !couchbaseException.IsAssignableFrom(errorType))
            {
                // In the case where this is not an inherited exception, say "Error" not "Couchbase".

                // Also returns "Error" for non-Couchbase exceptions so metric cardinality is not increased
                // for every possible .NET exception type. This can be revised in the future if necessary.

                return "Error";
            }

            const string ExceptionSuffix = "Exception";

            var outcome = errorType.Name;
#if NET6_0_OR_GREATER
            if (outcome.AsSpan().EndsWith(ExceptionSuffix)) // Faster comparison for .NET 6 and later
#else
            if (outcome.EndsWith(ExceptionSuffix, StringComparison.Ordinal))
#endif
            {
                // Strip "Exception" from the end of the type name, matches the behavior of the Java SDK
                outcome = outcome.Substring(0, outcome.Length - ExceptionSuffix.Length);
            }
            return outcome;
        }
    }
}
