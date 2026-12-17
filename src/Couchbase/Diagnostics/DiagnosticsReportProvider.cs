using System;
using Couchbase.Core.Diagnostics.PeriodicStats;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.View;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.HTTP;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.RateLimiting;
using Couchbase.Views;

#nullable enable

namespace Couchbase.Diagnostics
{
    internal static class DiagnosticsReportProvider
    {
        internal const string UnknownEndpointValue = "Unknown";
        private const long TicksPerMicrosecond = 10;

        // Health endpoints of the HTTP services, same paths the other SDKs ping.
        internal const string AdminPingPath = "/admin/ping";
        internal const string SearchPingPath = "/api/ping";

        private static readonly ServiceType[] AllServiceTypes =
        {
            ServiceType.KeyValue,
            ServiceType.Views,
            ServiceType.Query,
            ServiceType.Search,
            ServiceType.Config,
            ServiceType.Analytics
        };

        /// <param name="context">The cluster context.</param>
        /// <param name="config">The config of the bucket or of the cluster, for the revision.</param>
        /// <param name="bucketName">The name of the bucket, or null for the cluster.</param>
        /// <param name="options">The ping options.</param>
        internal static async Task<IPingReport> CreatePingReportAsync(ClusterContext context, ConfigBase? config,
            string? bucketName, PingOptions options)
        {
            var bucketNodes = context.GetNodes(NodesName(config, bucketName));
            var endpoints =
                await GetEndpointDiagnosticsAsync(context, bucketNodes, context.Nodes, true, options.ServiceTypesValue,
                   options.Token).ConfigureAwait(false);
            return new PingReport(options.ReportIdValue ?? Guid.NewGuid().ToString(), config?.Rev ?? 0, endpoints);
        }

        /// <summary>
        /// The name to read the KV nodes of. A bucket with no config yet reads every node of the client.
        /// </summary>
        internal static string? NodesName(ConfigBase? config, string? bucketName) =>
            config is null ? null : bucketName;

        internal static async Task<IDiagnosticsReport> CreateDiagnosticsReportAsync(ClusterContext context, string reportId)
        {
            var endpoints =
                await GetEndpointDiagnosticsAsync(context, context.GetAllNodes(), context.Nodes, false, AllServiceTypes,
                    CancellationToken.None).ConfigureAwait(false);
            return new DiagnosticsReport(reportId, endpoints);
        }

        /// <remarks>
        /// KV and Views read <paramref name="bucketNodes"/>, the nodes of the bucket or every node of the client. The
        /// other services read the cluster nodes, as a node without KV never joins a bucket. A node disposed while the
        /// report is built is skipped.
        /// </remarks>
        private static async ValueTask<ConcurrentDictionary<string, IEnumerable<IEndpointDiagnostics>>> GetEndpointDiagnosticsAsync(ClusterContext context,
           IEnumerable<IClusterNode> bucketNodes, IEnumerable<IClusterNode> clusterNodes, bool ping,
           ICollection<ServiceType> serviceTypes, CancellationToken token)
        {
            var endpoints = new ConcurrentDictionary<string, IEnumerable<IEndpointDiagnostics>>();

            IOperationConfigurator? operationConfigurator = ping
                ? context.ServiceProvider.GetRequiredService<IOperationConfigurator>()
                : null;

            ICouchbaseHttpClientFactory? httpClientFactory = ping
                ? context.ServiceProvider.GetRequiredService<ICouchbaseHttpClientFactory>()
                : null;

            var pingTasks = new List<Task>();

            foreach (var clusterNode in bucketNodes)
            {
                if (serviceTypes.Contains(ServiceType.KeyValue) && clusterNode.HasKv)
                {
                    if (!clusterNode.ConnectionPool.TryGetConnections(out var connections))
                    {
                        continue;
                    }

                    // Only created once there is a connection, an empty entry would report a service that has nothing behind it.
                    List<IEndpointDiagnostics>? kvEndpoints = null;

                    foreach (var connection in connections)
                    {
                        kvEndpoints ??= (List<IEndpointDiagnostics>) endpoints.GetOrAdd("kv", new List<IEndpointDiagnostics>());

                        var endPointDiagnostics =
                            CreateEndpointHealth(clusterNode.Owner?.Name, DateTime.UtcNow, connection, ping);

                        if (ping)
                        {
                            pingTasks.Add(RecordLatencyAsync(endPointDiagnostics, async () =>
                            {
                                using var op = new Noop();
                                try
                                {
                                    Debug.Assert(operationConfigurator is not null,
                                        $"{nameof(operationConfigurator)} should not be null when {nameof(ping)} is true.");
                                    operationConfigurator!.Configure(op);

                                    using var ctp = token == CancellationToken.None
                                        ? CancellationTokenPairSource.FromTimeout(context.ClusterOptions.KvTimeout)
                                        : CancellationTokenPairSource.FromExternalToken(token);
                                    await clusterNode.ExecuteOp(connection, op, ctp.TokenPair).ConfigureAwait(false);
                                }
                                catch (ObjectDisposedException)
                                {
                                    //Ignore as the ping is on a timer is a race condition when the connection is closed
                                }
                                catch (Exception e)
                                {
                                    // The ping does not go through the RetryOrchestrator, which counts the other errors.
                                    context.PeriodicStats?.RecordError(StatsService.Kv, PingErrorType(e, token));
                                    throw;
                                }
                                finally
                                {
                                    op.StopRecording();
                                }
                            }, token));
                        }

                        kvEndpoints.Add(endPointDiagnostics);
                    }
                }

                if (serviceTypes.Contains(ServiceType.Views) && clusterNode.HasViews)
                {
#pragma warning disable CS0618 // Type or member is obsolete
                    if (clusterNode.Owner is CouchbaseBucket bucket && context.ServiceProvider.IsService<IViewClient>())
#pragma warning restore CS0618 // Type or member is obsolete
                    {
                        var kvEndpoints = (List<IEndpointDiagnostics>) endpoints.GetOrAdd("view", new List<IEndpointDiagnostics>());
                        var endPointDiagnostics = CreateEndpointHealth(bucket.Name, ServiceType.Views, DateTime.UtcNow, clusterNode.LastViewActivity, clusterNode.EndPoint, ping);

                        if (ping)
                        {
                            pingTasks.Add(RecordLatencyAsync(endPointDiagnostics,
#pragma warning disable CS0618 // Type or member is obsolete
                                () => bucket.ViewQueryAsync<object, object>("p", "p"), token));
#pragma warning restore CS0618 // Type or member is obsolete
                        }

                        kvEndpoints.Add(endPointDiagnostics);
                    }
                }
            }

            foreach (var host in NewestPerNode(clusterNodes))
            {
                if (serviceTypes.Contains(ServiceType.Query) && host.Node.HasQuery)
                {
                    AddHttpServiceEndpoint(endpoints, pingTasks, httpClientFactory, "n1ql", ServiceType.Query,
                        host.Node, host.LastQueryActivity, AdminPingPath, context.ClusterOptions.QueryTimeout, ping, token);
                }

                if (serviceTypes.Contains(ServiceType.Analytics) && host.Node.HasAnalytics)
                {
                    AddHttpServiceEndpoint(endpoints, pingTasks, httpClientFactory, "cbas", ServiceType.Analytics,
                        host.Node, host.LastAnalyticsActivity, AdminPingPath, context.ClusterOptions.AnalyticsTimeout, ping, token);
                }

                if (serviceTypes.Contains(ServiceType.Search) && host.Node.HasSearch)
                {
                    AddHttpServiceEndpoint(endpoints, pingTasks, httpClientFactory, "fts", ServiceType.Search,
                        host.Node, host.LastSearchActivity, SearchPingPath, context.ClusterOptions.SearchTimeout, ping, token);
                }
            }

            // Await all the pings, if any
            if (pingTasks.Count > 0)
            {
                await Task.WhenAll(pingTasks).ConfigureAwait(false);
            }

            return endpoints;
        }

        /// <summary>
        /// One entry per node. When the list has several copies of a node, the copy with the newest config decides
        /// which HTTP services the node has, and the latest activity across all copies is kept.
        /// </summary>
        /// <remarks>
        /// Nodes with no K/V service can share an endpoint when they share a host, so the node id tells them apart.
        /// </remarks>
        internal static IEnumerable<HostServices> NewestPerNode(IEnumerable<IClusterNode> clusterNodes)
        {
            var hosts = new Dictionary<(HostEndpointWithPort EndPoint, HostEndpointWithPort? NodeId), HostServices>();
            foreach (var clusterNode in clusterNodes)
            {
                var key = (clusterNode.EndPoint, clusterNode.NodesAdapter?.NodeId);
                if (!hosts.TryGetValue(key, out var host))
                {
                    host = new HostServices(clusterNode);
                    hosts[key] = host;
                }

                host.Merge(clusterNode);
            }

            return hosts.Values;
        }

        internal sealed class HostServices
        {
            public IClusterNode Node { get; private set; }
            public DateTime? LastQueryActivity { get; private set; }
            public DateTime? LastAnalyticsActivity { get; private set; }
            public DateTime? LastSearchActivity { get; private set; }

            public HostServices(IClusterNode node)
            {
                Node = node;
            }

            public void Merge(IClusterNode copy)
            {
                if (copy.NodesAdapter?.ConfigVersion > Node.NodesAdapter?.ConfigVersion)
                {
                    Node = copy;
                }

                LastQueryActivity = Latest(LastQueryActivity, copy.LastQueryActivity);
                LastAnalyticsActivity = Latest(LastAnalyticsActivity, copy.LastAnalyticsActivity);
                LastSearchActivity = Latest(LastSearchActivity, copy.LastSearchActivity);
            }

            private static DateTime? Latest(DateTime? current, DateTime? candidate) =>
                candidate > current ? candidate : current ?? candidate;
        }

        /// <summary>
        /// Adds the entry for one HTTP service on one node and, when pinging, the ping of that node's own health endpoint.
        /// </summary>
        /// <remarks>
        /// The ping must go to the node being reported, a load balanced client would let several entries hit the same
        /// node and report the whole service as healthy.
        /// </remarks>
        private static void AddHttpServiceEndpoint(
            ConcurrentDictionary<string, IEnumerable<IEndpointDiagnostics>> endpoints, List<Task> pingTasks,
            ICouchbaseHttpClientFactory? httpClientFactory, string reportKey, ServiceType serviceType,
            IClusterNode clusterNode, DateTime? lastActivity, string pingPath, TimeSpan serviceTimeout, bool ping,
            CancellationToken token)
        {
            // Only a ping needs the service URI, so a diagnostics report leaves the activity alone.
            var pingUri = ping ? BuildPingUri(ServiceUri(clusterNode, serviceType), pingPath) : null;

            var serviceEndpoints = (List<IEndpointDiagnostics>) endpoints.GetOrAdd(reportKey, new List<IEndpointDiagnostics>());
            // The report shows host and port, not the ping URL, to match the other SDKs and the RFC examples.
            var endPointDiagnostics = CreateEndpointHealth("Cluster", serviceType, DateTime.UtcNow, lastActivity,
                pingUri?.Authority ?? clusterNode.EndPoint.ToString(), ping);

            // Without a URI there is nothing to ping, the entry is still reported so it counts as not Ok.
            if (ping && pingUri is not null)
            {
                Debug.Assert(httpClientFactory is not null,
                    $"{nameof(httpClientFactory)} should not be null when {nameof(ping)} is true.");

                pingTasks.Add(RecordLatencyAsync(endPointDiagnostics,
                    () => PingHttpServiceAsync(httpClientFactory!, pingUri, serviceTimeout, token, StatsServiceOf(serviceType)),
                    token));
            }

            serviceEndpoints.Add(endPointDiagnostics);
        }

        /// <remarks>
        /// Each of these getters stamps the matching last activity, so only read one when it is needed.
        /// </remarks>
        private static Uri? ServiceUri(IClusterNode clusterNode, ServiceType serviceType) => serviceType switch
        {
            ServiceType.Query => clusterNode.QueryUri,
            ServiceType.Analytics => clusterNode.AnalyticsUri,
            ServiceType.Search => clusterNode.SearchUri,
            _ => null
        };

        /// <summary>
        /// The node's own service URI with the health endpoint path.
        /// </summary>
        // RFC 0087: pings count in the periodic stats, under the service pinged.
        internal static StatsService? StatsServiceOf(ServiceType serviceType) => serviceType switch
        {
            ServiceType.Query => StatsService.Query,
            ServiceType.Analytics => StatsService.Analytics,
            ServiceType.Search => StatsService.Search,
            ServiceType.Views => StatsService.Views,
            ServiceType.Management => StatsService.Management,
            ServiceType.Eventing => StatsService.Eventing,
            _ => null,
        };

        internal static Uri? BuildPingUri(Uri? serviceUri, string pingPath) =>
            serviceUri is null
                ? null
                : new UriBuilder(serviceUri) { Path = pingPath, Query = string.Empty }.Uri;

        /// <summary>
        /// Pings a single HTTP service endpoint, anything but a success status code is a failure.
        /// </summary>
        /// <remarks>
        /// The service timeout applies even when the caller supplies a token, one hung node must not stall the whole pass.
        /// </remarks>
        internal static async Task PingHttpServiceAsync(ICouchbaseHttpClientFactory httpClientFactory, Uri pingUri,
            TimeSpan serviceTimeout, CancellationToken token, StatsService? service = null)
        {
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutSource.CancelAfter(serviceTimeout);

            using var httpClient = service is { } counted ? httpClientFactory.Create(counted) : httpClientFactory.Create();
            httpClient.Timeout = Timeout.InfiniteTimeSpan;
            try
            {
                using var response = await httpClient.GetAsync(pingUri, timeoutSource.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
            }
            catch (Exception e) when (service is not null)
            {
                httpClientFactory.RecordError(service.Value, PingErrorType(e, token));
                throw;
            }
        }

        // RFC 0087: the error the stats count for a failed ping. A cancel that the caller did not ask for is the
        // timeout of the service, and a ping changes nothing, so it is unambiguous.
        private static Type PingErrorType(Exception error, CancellationToken callerToken) =>
            error is OperationCanceledException && !callerToken.IsCancellationRequested
                ? typeof(UnambiguousTimeoutException)
                : error.GetType();

        internal static EndpointDiagnostics CreateEndpointHealth(string? bucketName, DateTime createdAt, IConnection connection, bool ping)
        {
            return new EndpointDiagnostics
            {
                // The ID sent to the server in HELLO and used in the logs, so a report entry matches both.
                Id = connection.ContextId,
                Type = ServiceType.KeyValue,
                LastActivity = ping ? null : CalculateLastActivity(createdAt, DateTime.UtcNow - connection.IdleTime),
                Remote = connection.EndPoint.ToString() ?? UnknownEndpointValue,
                Local = connection.LocalEndPoint?.ToString() ?? UnknownEndpointValue,
                EndpointState = connection.EndpointState,
                Scope = bucketName
            };
        }

       internal static EndpointDiagnostics CreateEndpointHealth(string? bucketName, ServiceType serviceType, DateTime createdAt, DateTime? lastActivity,
            HostEndpointWithPort? endPoint, bool ping) =>
            CreateEndpointHealth(bucketName, serviceType, createdAt, lastActivity, endPoint?.ToString(), ping);

        internal static EndpointDiagnostics CreateEndpointHealth(string? bucketName, ServiceType serviceType, DateTime createdAt, DateTime? lastActivity,
            string? remote, bool ping)
        {
            return new EndpointDiagnostics
            {
                Type = serviceType,
                LastActivity = ping ? null : CalculateLastActivity(createdAt, lastActivity),
                Remote = remote ?? UnknownEndpointValue,
                State = lastActivity.HasValue ? ServiceState.Active : ServiceState.New,
                Scope = bucketName
            };
        }

        internal static Task RecordLatencyAsync(EndpointDiagnostics endpoint, Func<Task> action, CancellationToken cancellationToken)
        {
            // Run the action via the global queue to avoid blocking on the synchronous part of the
            // operation, this improves paralellism when there are many pings to perform.
            return Task.Run(async () =>
            {
                var timer = Stopwatch.StartNew();
                try
                {
                    await action().ConfigureAwait(false);
                    endpoint.State = ServiceState.Ok;
                }
                catch (ViewNotFoundException)
                {
                    endpoint.State = ServiceState.Ok;
                }
                catch (RateLimitedException)
                {
                    throw;
                }
                catch (Exception)
                {
                    endpoint.State = ServiceState.Error;
                }

                endpoint.Latency = timer.ElapsedTicks / TicksPerMicrosecond;
            }, cancellationToken);
        }

        internal static long CalculateLastActivity(DateTime createdAt, DateTime? lastActivity)
        {
            if (!lastActivity.HasValue)
            {
                return 0;
            }

            return createdAt.Subtract(lastActivity.Value).Ticks / TicksPerMicrosecond;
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
