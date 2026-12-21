#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Bootstrapping;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Configuration.Server.Streaming;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Metrics.AppTelemetry;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Authentication;
using Couchbase.Core.IO.Authentication.Authenticators;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Connections.Channels;
using Couchbase.Core.IO.Connections.DataFlow;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;
using Couchbase.Core.Sharding;
using Couchbase.Management.Buckets;
using Couchbase.Test.Common.Utils;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ObjectPool;
using Moq;

namespace Couchbase.Test.Common.Configuration
{
    /// <summary>
    /// How the cluster nodes of a <see cref="ConfigHarness"/> reach its <see cref="FakeClusterServer"/>.
    /// </summary>
    /// <remarks>
    /// The harness clock drives the config refresher loops and their retry delays, the circuit breakers, and
    /// the timeouts and retry delays of the operations a bucket sends through its retry orchestrator.
    /// Real time drives the operations a node sends itself, which are connection setup, select bucket, the manifest and
    /// the cluster map fetch. Each step of connection setup and select bucket times out after KvConnectTimeout. The
    /// manifest and the cluster map fetch time out after KvTimeout, except a config refresher fetch, which times out after
    /// the poll interval kept between 1 s and 5 s. In real mode real time also drives the 75 s cleanup of operations left in
    /// flight, the pool scale controller (every 30 s) and the grace a closing connection gives its operations. So a test
    /// that needs a timeout on a hung host runs on <see cref="TimeProvider.System"/> with a small KvTimeout and poll
    /// interval.
    /// In real mode the pool also limits each connect attempt as a whole to KvConnectTimeout, and that limit runs on the
    /// harness clock.
    /// A bucket open returns at the first connection of each pool, and the other connections finish their setup in the
    /// background. So a test that hangs a host and then counts its requests waits for full pools first.
    /// </remarks>
    public enum ConnectionMode
    {
        /// <summary>
        /// Each node has one fake connection, which answers each request before the send returns. The pool never
        /// reconnects, so a node that leaves keeps its connection. Read <see cref="FakeClusterServer.Leave"/>.
        /// </summary>
        Fake,

        /// <summary>
        /// Each node has the SDK connection pool, of real MultiplexingConnection objects. A bucket node has 2 connections by
        /// default, or 1 when a test sets 1. Each connection runs over an in-memory duplex stream that the
        /// server reads and answers, so connection setup, in-flight limits and the receive loop run as on a socket.
        /// The nodes skip SASL in both modes.
        /// </summary>
        Real
    }

    /// <summary>
    /// How a <see cref="ConfigHarness"/> creates the global nodes and opens buckets.
    /// </summary>
    public enum BootstrapMode
    {
        /// <summary>
        /// The harness creates one global node per node of the global map, with the map in place of the first fetch. It
        /// opens a bucket on the first bootstrap node of the map, like CreateAndBootStrapBucketAsync.
        /// </summary>
        Harness,

        /// <summary>
        /// The SDK bootstraps from the connection string with BootstrapGlobalAsync and opens each bucket with
        /// GetOrCreateBucketAsync. Unless Create asks for DNS SRV records, DNS SRV returns none and the SDK starts from the
        /// connection string hosts.
        /// </summary>
        Sdk
    }

    /// <summary>
    /// Runs the SDK config handling (config handler, cluster context, buckets, real cluster nodes) against
    /// <see cref="Server"/>, with no sockets. Each node sets up its connections like a real node.
    /// By default the SDK services run on a <see cref="SteppableClock"/>, so time moves only in <see cref="AdvanceAsync"/>.
    /// Read <see cref="ConnectionMode"/> for the parts that run on real time.
    /// </summary>
    internal sealed class ConfigHarness : IAsyncDisposable
    {
        private const string BarrierName = "config-harness-barrier";
        private const int QuietRounds = 3;
        private const int PoolHopsPerRound = 2;
        private static readonly TimeSpan MinQuietTime = TimeSpan.FromMilliseconds(1);
        private static readonly TimeSpan CompileGrace = TimeSpan.FromMilliseconds(50);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan PollStep = TimeSpan.FromMilliseconds(5);

        /// <summary>
        /// How long <see cref="AdvanceUntilAsync"/> waits for SDK code to set its next timer. It bounds a gap that is
        /// CPU work, so it is far above the worst gap seen under load, which was about 30 ms.
        /// </summary>
        internal static readonly TimeSpan LateTimerWait = TimeSpan.FromSeconds(2);

        private readonly NodeFactory _nodeFactory;
        private readonly FakeDns _dns;
        private readonly IConfigHandler _handler;
        private readonly bool _polling;
        private readonly HandlerSink _sink;
        private readonly ConcurrentDictionary<string, CouchbaseBucket> _buckets = new();
        private int _barrierCount;
        private volatile bool _handlerStarted;

        private ConfigHarness(ClusterContext context, FakeClusterServer server, ConnectionSetups setups, NodeFactory nodeFactory,
            IConfigHandler handler, HandlerSink sink, bool polling, TimeProvider clock, ConnectionMode mode, BootstrapMode bootstrap,
            FakeDns dns)
        {
            _dns = dns;
            _sink = sink;
            Context = context;
            Server = server;
            Setups = setups;
            _nodeFactory = nodeFactory;
            _handler = handler;
            _polling = polling;
            Clock = clock;
            Mode = mode;
            Bootstrap = bootstrap;
        }

        public ClusterContext Context { get; }

        public FakeClusterServer Server { get; }

        /// <summary>
        /// The connection setups in flight. Always empty in fake mode.
        /// </summary>
        internal ConnectionSetups Setups { get; }

        /// <summary>
        /// The clock of the SDK services.
        /// </summary>
        public TimeProvider Clock { get; }

        public ConnectionMode Mode { get; }

        public BootstrapMode Bootstrap { get; }

        public ClusterOptions Options => Context.ClusterOptions;

        /// <summary>
        /// Nodes the node factory created, including the bootstrap nodes.
        /// </summary>
        public int NodesCreated => _nodeFactory.Created;

        public ConfigVersion? GlobalVersion => Context.GlobalConfig?.ConfigVersion;

        /// <summary>
        /// The network that the SDK picked for the cluster, or null while it has made no pick.
        /// </summary>
        public string? PickedNetwork => Context.NetworkSelector.Selected;

        /// <summary>
        /// DNS SRV lookups so far. The bootstrap of a valid DNS SRV connection string makes one, and so does each
        /// rebootstrap that a failed config refresh starts.
        /// </summary>
        public int DnsSrvLookups => _dns.Lookups;

        /// <summary>
        /// The records that each DNS SRV lookup returns from now on, in order. Each host takes the default KV port.
        /// </summary>
        public void SetDnsSrvRecords(params string[] hosts) =>
            _dns.SetRecords(hosts.Select(h => new HostEndpoint(h, null)).ToList());

        /// <summary>
        /// The records that each DNS SRV lookup returns from now on, in order. A record can name a port, such as the KV
        /// port of an external address.
        /// </summary>
        public void SetDnsSrvRecords(IReadOnlyList<HostEndpoint> records) => _dns.SetRecords(records.ToList());

        /// <summary>
        /// The endpoint of each awaited node creation for the bucket so far, in order, failed ones included. These are the
        /// seed of a bucket open and the fetch nodes of a rebootstrap.
        /// </summary>
        public IReadOnlyList<HostEndpointWithPort> BucketNodeCreations(string bucketName) =>
            _nodeFactory.BucketCreations(bucketName);

        /// <summary>
        /// Every node of the context, sorted by node name (endpoint when the endpoint matches no node) then owner.
        /// </summary>
        public IReadOnlyList<NodeView> Nodes => Context.Nodes
            .Select(n => new NodeView(n, Options, Server))
            .OrderBy(n => n.Name ?? n.EndPoint.ToString(), StringComparer.Ordinal)
            .ThenBy(n => n.Owner, StringComparer.Ordinal)
            .ToList();

        /// <summary>
        /// Bootstraps the SDK on the global map. Every node serves the map.
        /// </summary>
        /// <remarks>
        /// With <see cref="BootstrapMode.Harness"/> the harness does what BootstrapGlobalAsync does, with the map in place of
        /// the CCCP fetch. With <see cref="BootstrapMode.Sdk"/> the SDK runs BootstrapGlobalAsync and fetches the map from
        /// the connection string hosts. The connection string is the first node of the map unless
        /// <paramref name="configure"/> sets one.
        /// </remarks>
        /// <param name="pollInterval">
        /// Turns config polling on. The handler then starts in <see cref="StartPollingAsync"/>, so the test sets the server state first.
        /// </param>
        /// <param name="clock">
        /// The clock of the SDK services. A new <see cref="SteppableClock"/> when null. Pass <see cref="TimeProvider.System"/> for real time.
        /// </param>
        /// <param name="mode">How the nodes reach <see cref="Server"/>.</param>
        /// <param name="network">The network of <see cref="ConnectionMode.Real"/>. The defaults when null.</param>
        /// <param name="bootstrap">Who creates the global nodes and opens the buckets.</param>
        /// <param name="prepare">Sets up the server before the bootstrap, for example a fault on a host.</param>
        /// <param name="dnsSrv">
        /// DNS SRV returns the connection string hosts as records, so the connection string is a DNS SRV one. Else DNS
        /// SRV returns no record. <see cref="DnsSrvLookups"/> counts the lookups in both cases.
        /// </param>
        /// <param name="release">The server release that <see cref="Server"/> plays.</param>
        /// <param name="dnsSrvRecords">
        /// The records that DNS SRV returns, in place of the connection string hosts. A record can have a port, which a
        /// connection string for DNS SRV cannot. It needs <paramref name="dnsSrv"/>.
        /// </param>
        public static ConfigHarness Create(ClusterMapBuilder globalMap, Action<ClusterOptions>? configure = null,
            TimeSpan? pollInterval = null, TimeProvider? clock = null, ConnectionMode mode = ConnectionMode.Fake,
            NetworkOptions? network = null, BootstrapMode bootstrap = BootstrapMode.Harness,
            Action<FakeClusterServer>? prepare = null, bool dnsSrv = false, ServerRelease release = ServerRelease.Current,
            IReadOnlyList<HostEndpoint>? dnsSrvRecords = null)
        {
            if (dnsSrvRecords is not null && !dnsSrv)
            {
                throw new ArgumentException($"DNS SRV records need {nameof(dnsSrv)}.", nameof(dnsSrvRecords));
            }

            if (network is not null && mode != ConnectionMode.Real)
            {
                throw new ArgumentException($"Network options need {nameof(ConnectionMode)}.{nameof(ConnectionMode.Real)}.", nameof(network));
            }

            var config = globalMap.BuildCluster();

            var options = new ClusterOptions
            {
                EnableConfigPolling = pollInterval is not null,
                NetworkResolution = NetworkResolution.Default
            }.WithPasswordAuthentication("username", "password");
            if (pollInterval is not null) options.ConfigPollInterval = pollInterval.Value;
            options.AppTelemetry.Enabled = false;
            options.LoggingMeterOptions.Enabled(false);
            configure?.Invoke(options);
            // The SDK bootstrap reads it, and so does polling after a pass where no node returned a config.
            options.ConnectionString ??= $"couchbase://{config.GetNodes()[0].Hostname}";
            clock ??= new SteppableClock();
            options.AddClusterService<TimeProvider, TimeProvider>(clock);
            var dns = new FakeDns(dnsSrv ? dnsSrvRecords ?? options.ConnectionStringValue!.Hosts.ToList() : []);
            options.AddClusterService<IDnsResolver, FakeDns>(dns);
            var sink = new HandlerSink();
            options.AddClusterService<IAppTelemetryCollector, ClusterConfigTap>(new ClusterConfigTap(sink));

            var server = mode == ConnectionMode.Real ? new FakeClusterServer(network ?? new NetworkOptions()) : new FakeClusterServer();
            server.Tls = options.EffectiveEnableTls;
            server.Release = release;
            server.SetMap(globalMap);
            prepare?.Invoke(server);
            var setups = new ConnectionSetups(server);
            var nodeFactory = new NodeFactory(server, setups, mode);
            options.AddClusterService<IClusterNodeFactory, NodeFactory>(nodeFactory);
            // The config handler of the SDK behind a gate for unsubscribes, and HTTP streaming listeners that stay off
            // the network.
            options.AddClusterService<IHttpStreamingConfigListenerFactory, RecordingListenerFactory>(sp =>
                new RecordingListenerFactory(options, sp.GetRequiredService<ClusterContext>(),
                    sp.GetRequiredService<ILogger<HttpStreamingConfigListener>>()));
            options.AddClusterService<IConfigHandler, HarnessConfigHandler>(sp =>
                new HarnessConfigHandler(new ConfigHandler(sp.GetRequiredService<ClusterContext>(),
                    sp.GetRequiredService<IHttpStreamingConfigListenerFactory>(), sp.GetRequiredService<ILogger<ConfigHandler>>())));
            if (mode == ConnectionMode.Real)
            {
                // The SDK pool factory then builds its pools on these connections.
                options.AddClusterService<IConnectionFactory, StreamConnectionFactory>(sp =>
                    new StreamConnectionFactory(server, setups, options, sp.GetRequiredService<ILogger<MultiplexingConnection>>()));
            }
            // A scope reads the cluster for its search index manager.
            var context = new ClusterContext(Mock.Of<ICluster>(), new CancellationTokenSource(), options);
            var handler = context.ServiceProvider.GetRequiredService<IConfigHandler>();
            try
            {
                nodeFactory.Attach(context);

                if (bootstrap == BootstrapMode.Sdk)
                {
                    // It subscribes the context to the handler, even when it fails. A setup request times out after
                    // KvTimeout of real time.
                    context.BootstrapGlobalAsync().GetAwaiter().GetResult();
                }
                else
                {
                    // What BootstrapGlobalAsync does after the CCCP fetch, with the first KV node of the map as the seed.
                    if (MapNetwork(context.NetworkSelector, config) is null)
                    {
                        throw new InvalidOperationException("The network selector ignored the first global map.");
                    }
                    var seedAdapter = config.GetClusterNodes().First(n => n.IsKvNode);
                    var seed = nodeFactory.Create(HostEndpointWithPort.Create(seedAdapter, options), null);
                    context.Topology.GlobalConfig = config;
                    context.Topology.UpdateClusterCapsConfig(config, replace: true);
                    context.Topology.UpdateClusterLabels(config, replace: true);
                    context.Topology.UpdateClusterNodesConfig(config, replace: true);
                    context.Topology.AddBootstrapNodesAsync(seed, CancellationToken.None).GetAwaiter().GetResult();
                    handler.SubscribeCluster();
                    // The other nodes connect in the background. Tests start from a cluster where each is connected.
                    WaitForClusterConnections(context);
                }
            }
            catch
            {
                if (server.HasNetwork) server.ShutDownNetwork();
                context.Dispose();
                throw;
            }

            var polling = pollInterval is not null;
            var harness = new ConfigHarness(context, server, setups, nodeFactory, handler, sink, polling, clock, mode, bootstrap, dns);
            handler.Subscribe(sink);
            if (!polling)
            {
                harness.StartConfigUpdates();
                harness.WaitForClusterRefresherToSleep();
            }
            return harness;
        }

        private static void WaitForClusterConnections(ClusterContext context)
        {
            var elapsed = Stopwatch.StartNew();
            while (context.Nodes.Any(n => n.HasKv && n.IsAwaitingFirstConnection))
            {
                if (elapsed.Elapsed > SettleLimit)
                {
                    throw new TimeoutException($"The cluster nodes did not connect in {SettleLimit.TotalSeconds} s.");
                }

                Thread.Sleep(PollStep);
            }
        }

        /// <summary>
        /// Starts the config handler and the cluster config refresher, which then polls. Each poll fetches the map from
        /// one random KV node that no bucket owns. Each bucket polls one of its nodes in the same way once it is open.
        /// </summary>
        /// <remarks>
        /// The refresher loop starts on the thread pool. On a <see cref="SteppableClock"/> the call returns once the loop
        /// sleeps until its first poll, so the next <see cref="AdvanceAsync"/> cannot move the clock before the poll is due.
        /// The wait counts the sleeps of one poll interval on the clock. So a bucket refresher that sleeps that long before
        /// this call also ends the wait.
        /// </remarks>
        public async Task StartPollingAsync()
        {
            if (!_polling) throw new InvalidOperationException("Create the harness with a poll interval to poll.");
            var firstSleep = (Clock as SteppableClock)?.WaitForSleepAsync(Options.ConfigPollInterval);
            StartConfigUpdates();
            if (firstSleep is not null)
            {
                await WaitOrThrowAsync(firstSleep, SettleLimit, "The cluster config refresher did not sleep until its first poll")
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// With polling off, the cluster refresher loop starts on the thread pool and then sleeps. A settle does not see
        /// the loop before that sleep, so Create waits for it. A test then reads a fixed set of pending timers.
        /// </summary>
        /// <remarks>
        /// The sleep has no due time, or is one poll interval while no cluster KV node has connected. A bootstrap can
        /// wake a loop that already sleeps with no due time, so the wait is for a sleep with no wake up pending, not for
        /// a count of sleeps. The clock does not move during Create, so the sleep is the timer due that far from now.
        /// </remarks>
        private void WaitForClusterRefresherToSleep()
        {
            var refresher = Context.GlobalConfigRefresher;
            if (Clock is not SteppableClock clock || !refresher.IsStarted) return;

            var interval = Options.ConfigPollInterval > TimeSpan.Zero
                ? Options.ConfigPollInterval
                : ClusterOptions.DefaultConfigPollInterval;
            bool Asleep()
            {
                var now = clock.GetUtcNow();
                return clock.PendingTimers.Any(t =>
                        t.DueTime == now + ConfigRefresher.MaxSleep || t.DueTime == now + interval)
                    && !refresher.HasPendingWakeUp;
            }

            var elapsed = Stopwatch.StartNew();
            while (!Asleep())
            {
                if (elapsed.Elapsed > SettleLimit)
                {
                    throw new TimeoutException("The cluster config refresher did not go to sleep.");
                }

                Thread.Sleep(PollStep);
            }
        }

        // Starts what ClusterContext.Start and BootstrapGlobalAsync start, without the tracing listeners.
        private void StartConfigUpdates()
        {
            _handler.Start();
            Context.GlobalConfigRefresher.Start();
            _handlerStarted = true;
        }

        /// <summary>
        /// Opens a bucket. Every node serves the map, and the bucket fetches it over CCCP from the first bootstrap node.
        /// With <see cref="BootstrapMode.Harness"/> the harness does what CreateAndBootStrapBucketAsync does. With
        /// <see cref="BootstrapMode.Sdk"/> the SDK opens it with GetOrCreateBucketAsync.
        /// </summary>
        public async Task<CouchbaseBucket> OpenBucketAsync(ClusterMapBuilder bucketMap)
        {
            Server.SetMap(bucketMap);
            var bucket = Bootstrap == BootstrapMode.Sdk
                ? await Context.GetOrCreateBucketAsync(bucketMap.Name).ConfigureAwait(false) as CouchbaseBucket
                  ?? throw new InvalidOperationException($"Bucket {bucketMap.Name} is not a Couchbase bucket.")
                : await OpenBucketByHandAsync(bucketMap).ConfigureAwait(false);
            _buckets[bucket.Name] = bucket;
            return bucket;
        }

        private async Task<CouchbaseBucket> OpenBucketByHandAsync(ClusterMapBuilder bucketMap)
        {
            var endpoint = Context.GlobalConfig.GetBootstrapEndpoints(Options.EnableTls).First();
            var name = bucketMap.Name ?? throw new ArgumentException("A bucket opens from a bucket map.", nameof(bucketMap));
            var node = await _nodeFactory.CreateAndConnectAsync(endpoint, null, name).ConfigureAwait(false);
            CouchbaseBucket bucket;
            try
            {
                var config = await node.GetBucketConfig().ConfigureAwait(false)
                             ?? throw new InvalidOperationException($"The network selector ignored the bucket map from {endpoint}.");
                node.NodesAdapter = config.GetNodes().Find(x => HostEndpointWithPort.Create(x, Options) == endpoint)
                                    ?? throw new InvalidOperationException($"The bucket map has no node for {endpoint}.");
                bucket = (CouchbaseBucket)Context.ServiceProvider.GetRequiredService<IBucketFactory>()
                    .Create(name, BucketType.Couchbase, config);
            }
            catch
            {
                node.Dispose();
                throw;
            }

            node.Owner = bucket;
            bucket.Nodes.Add(node);
            try
            {
                await bucket.BootstrapAsync(node).ConfigureAwait(false);
            }
            catch
            {
                await bucket.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            Context.RegisterBucket(bucket);
            // The other nodes connect in the background. Tests start from a bucket where each is connected.
            await WaitForFirstConnectsAsync(bucket.Nodes, "bucket").ConfigureAwait(false);
            return bucket;
        }

        // A fake pool does not retry, so a node whose first connect failed is done too.
        private static async Task WaitForFirstConnectsAsync(IEnumerable<IClusterNode> nodes, string kind)
        {
            var elapsed = Stopwatch.StartNew();
            while (nodes.Any(n => n.HasKv && n.IsAwaitingFirstConnection && !n.HasFailedFirstConnect))
            {
                if (elapsed.Elapsed > SettleLimit)
                {
                    throw new TimeoutException($"The {kind} nodes did not connect in {SettleLimit.TotalSeconds} s.");
                }

                await Task.Delay(PollStep).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Publishes the map to the config handler, as a config source does after the parse.
        /// </summary>
        /// <returns>False when the network selector ignored the map, which is then not published.</returns>
        public bool Publish(ClusterMapBuilder map) => map.Name is null ? Publish(map.BuildCluster()) : Publish(map.Build());

        /// <inheritdoc cref="Publish(ClusterMapBuilder)"/>
        public bool Publish(ClusterConfig config)
        {
            if (MapNetwork(config) is null) return false;
            _handler.PublishClusterConfig(config);
            return true;
        }

        /// <inheritdoc cref="Publish(ClusterMapBuilder)"/>
        public bool Publish(BucketConfig config)
        {
            if (MapNetwork(config) is null) return false;
            Context.PublishConfig(config);
            return true;
        }

        /// <summary>
        /// Maps a config on the network of the cluster, as the config parser does for each config it reads.
        /// </summary>
        /// <returns>The config, or null when the network selector ignores it.</returns>
        public TConfig? MapNetwork<TConfig>(TConfig config) where TConfig : ConfigBase => MapNetwork(Context.NetworkSelector, config);

        private static TConfig? MapNetwork<TConfig>(NetworkSelector selector, TConfig config) where TConfig : ConfigBase
        {
            if (selector.Select(config) is not { } network) return null;
            config.ApplyNetwork(network);
            return config;
        }

        /// <summary>
        /// Waits until the handler is done with every config published before this call. Every subscriber has
        /// processed it, or the handler dropped it for a newer or equal config of the same name that was waiting.
        /// </summary>
        /// <remarks>
        /// The handler processes one config at a time, in the order the names first arrived, and awaits all
        /// subscribers. So a barrier config with a new name, that only the harness accepts, completes after every
        /// earlier config.
        /// </remarks>
        /// <param name="timeout">Only guards against a hang. <see cref="SettleLimit"/> when null.</param>
        /// <exception cref="TimeoutException">The handler did not drain in <paramref name="timeout"/>.</exception>
        public Task DrainAsync(TimeSpan? timeout = null)
        {
            var name = $"{BarrierName}-{Interlocked.Increment(ref _barrierCount)}";
            var processed = _sink.Expect(name, default);
            Context.PublishConfig(new BucketConfig { Name = name });
            return WaitOrThrowAsync(processed, timeout ?? SettleLimit, "The config handler did not drain",
                () => $"Dispatched: {_sink.Dispatched()}.");
        }

        /// <summary>
        /// Waits until the handler has dispatched the config since the harness was created or
        /// <see cref="ForgetDispatched"/> was last called. Call <see cref="DrainAsync"/> next to wait until every
        /// subscriber has processed it.
        /// </summary>
        /// <remarks>
        /// A config that a newer one replaces while it waits is never dispatched, so wait for the newest version.
        /// </remarks>
        /// <param name="timeout">Only guards against a hang.</param>
        public Task WaitForPublishedAsync(string bucket, ConfigVersion version, TimeSpan timeout) =>
            WaitForDispatchAsync(bucket, version, timeout);

        /// <summary>
        /// Waits until the handler has dispatched the cluster config, like <see cref="WaitForPublishedAsync"/> for a bucket.
        /// </summary>
        public Task WaitForClusterPublishedAsync(ConfigVersion version, TimeSpan timeout) =>
            WaitForDispatchAsync(null, version, timeout);

        private async Task WaitForDispatchAsync(string? bucket, ConfigVersion version, TimeSpan timeout)
        {
            var dispatched = _sink.Expect(bucket, version);
            await WaitOrThrowAsync(dispatched, timeout, $"The handler did not dispatch {bucket ?? "the cluster config"} {version}",
                () => $"Dispatched: {_sink.Dispatched()}.").ConfigureAwait(false);
        }

        private static async Task WaitOrThrowAsync(Task task, TimeSpan timeout, string what, Func<string>? detail = null)
        {
            if (!task.IsCompleted)
            {
                using var cts = new CancellationTokenSource();
                var completed = await Task.WhenAny(task, Task.Delay(timeout, cts.Token)).ConfigureAwait(false);
                cts.Cancel();
                if (completed != task)
                {
                    throw new TimeoutException($"{what} in {timeout.TotalSeconds} s. {detail?.Invoke()}".TrimEnd());
                }
            }
            await task.ConfigureAwait(false);
        }

        /// <summary>
        /// Returns once the pipeline has no work left that it can do without the clock moving.
        /// </summary>
        /// <remarks>
        /// Each round lets queued thread pool work run, drains the handler, and reads four signals. They are the configs
        /// dispatched (barriers left out), the requests the server answered, the timers created and the pending timers.
        /// In fake mode the server answers a request before the send returns, so a fetch counts as soon as it is sent.
        /// In real mode a fifth signal moves with every byte, request and connection on the network, and a round does not
        /// count as quiet while bytes or requests are on their way. Bytes that a stalled host does not read and the replies
        /// that a hung host holds do not count, so they do not keep the pipeline busy. A round is not quiet either while a
        /// connection setup runs, from the connect of a pool attempt to its last step (see <see cref="ConnectionSetups"/>).
        /// The pool puts the deadline of that attempt on the harness clock, so a settle that returned during the setup
        /// would let the next clock step time it out. A setup that waits on a hung or stalled host does not count, and
        /// each setup that begins or ends moves the fifth signal. A timeout on real time that has not fired yet is not work
        /// either, so the call can return before it.
        /// A round is not quiet either while a config refresher loop runs code (see
        /// <see cref="ConfigRefresher{TConfig}.IsLoopRunning"/>), and a sixth signal counts the times the loops woke up.
        /// A loop counts as idle only while it waits for a timer, a wake-up or a fetch reply. So the clock does not move
        /// while a refresher pass reads a fetched map or sets its next retry, and its retry delays start at the clock time
        /// at which the pass began.
        /// The pipeline is idle once the signals stay the same for <see cref="QuietRounds"/> rounds and <see cref="MinQuietTime"/>
        /// of real time, so each call takes at least that long.
        /// Other code that runs between two signals shows nothing, for example a connection retry between a failed connect and its next sleep.
        /// The first run of such code in the process can take milliseconds, mostly to compile it. So a round in which the runtime
        /// compiled methods restarts the quiet count, for up to <see cref="CompileGrace"/> after the last signal change.
        /// Work that shows nothing for longer is missed.
        /// It throws a <see cref="TimeoutException"/> after <see cref="SettleLimit"/> of real time, so a pipeline that does not
        /// go quiet, or a handler that waits on the clock, fails the test instead of hanging it.
        /// </remarks>
        /// <exception cref="InvalidOperationException">The harness does not run on a <see cref="SteppableClock"/>.</exception>
        public async Task SettleAsync()
        {
            var clock = SteppableClockFor(nameof(SettleAsync));
            var elapsed = Stopwatch.StartNew();
            using var limit = new CancellationTokenSource(SettleLimit);
            var limitReached = Task.Delay(Timeout.InfiniteTimeSpan, limit.Token);
            var last = ReadSignals(clock);
            var lastCompiled = CompiledMethodCount();
            var lastSignalChange = TimeSpan.Zero;
            var quietSince = TimeSpan.Zero;
            var quietRounds = 0;
            while (quietRounds < QuietRounds || elapsed.Elapsed - quietSince < MinQuietTime)
            {
                await YieldToThreadPoolAsync().ConfigureAwait(false);

                // Before StartPollingAsync the handler takes no configs, so there is nothing to drain.
                if (_handlerStarted)
                {
                    var drained = DrainAsync();
                    if (await Task.WhenAny(drained, limitReached).ConfigureAwait(false) != drained)
                    {
                        throw NotSettled("The config handler did not drain", clock);
                    }
                    await drained.ConfigureAwait(false);
                }

                var now = elapsed.Elapsed;
                var signals = ReadSignals(clock);
                var compiled = CompiledMethodCount();
                if (signals != last || Server.IsNetworkBusy || Setups.AnyRunning || AnyRefresherRunning())
                {
                    last = signals;
                    lastSignalChange = now;
                    quietSince = now;
                    quietRounds = 0;
                }
                else if (compiled != lastCompiled && now - lastSignalChange < CompileGrace)
                {
                    quietSince = now;
                    quietRounds = 0;
                }
                else
                {
                    quietRounds++;
                }
                lastCompiled = compiled;

                if (elapsed.Elapsed > SettleLimit)
                {
                    throw NotSettled("The config pipeline did not go quiet", clock);
                }
            }
        }

        /// <summary>
        /// Moves the clock forward by <paramref name="duration"/>, one due timer at a time, and settles after each step.
        /// </summary>
        /// <remarks>
        /// One big step would squash the timeline. The clock fires every timer due in one call, and a timer that the
        /// woken code creates is due relative to the time at which it is created.
        /// </remarks>
        /// <exception cref="InvalidOperationException">The harness does not run on a <see cref="SteppableClock"/>.</exception>
        public async Task AdvanceAsync(TimeSpan duration)
        {
            if (duration < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(duration), duration, "Time cannot go back.");

            var clock = SteppableClockFor(nameof(AdvanceAsync));
            var end = clock.GetUtcNow() + duration;
            await SettleAsync().ConfigureAwait(false);
            while (clock.NextDueTime is { } due && due <= end)
            {
                clock.Advance(NotNegative(due - clock.GetUtcNow()));
                await SettleAsync().ConfigureAwait(false);
            }

            clock.Advance(NotNegative(end - clock.GetUtcNow()));
            await SettleAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Moves the clock forward one due timer at a time, and settles after each step, until <paramref name="done"/>
        /// holds or the clock has moved by <paramref name="limit"/>. Returns whether <paramref name="done"/> holds.
        /// </summary>
        /// <remarks>
        /// SDK code that shows no signal can outlast a settle, for example a retry loop between a failed connect and its
        /// next sleep. <see cref="AdvanceAsync"/> then sees no due timer and moves the clock to its end, and the late
        /// timer is due relative to that time. This call moves the clock only to the due time of a timer that exists.
        /// When no timer is due by the limit and <paramref name="done"/> does not hold, it waits up to
        /// <see cref="LateTimerWait"/> of real time for a new due timer or for <paramref name="done"/>. So only a call
        /// whose condition never holds pays that wait.
        /// The clock stops at the first due time at which <paramref name="done"/> holds, so a test can assert that time.
        /// A limit of zero waits for <paramref name="done"/> and does not move the clock.
        /// A timer that comes late while another timer is due still fires, but the clock has moved on, so its due time
        /// shifts by the time of that step. Give the limit some slack over the schedule the test expects.
        /// A test that asserts that nothing happens in a time span cannot use the condition, so it stays exposed to late work.
        /// </remarks>
        /// <exception cref="InvalidOperationException">The harness does not run on a <see cref="SteppableClock"/>.</exception>
        public async Task<bool> AdvanceUntilAsync(Func<bool> done, TimeSpan limit)
        {
            if (limit < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(limit), limit, "Time cannot go back.");

            var clock = SteppableClockFor(nameof(AdvanceUntilAsync));
            var end = clock.GetUtcNow() + limit;
            await SettleAsync().ConfigureAwait(false);
            while (!done())
            {
                if (clock.NextDueTime is { } due && due <= end)
                {
                    clock.Advance(NotNegative(due - clock.GetUtcNow()));
                }
                else if (!await WaitForDueTimerAsync(clock, done, end).ConfigureAwait(false))
                {
                    clock.Advance(NotNegative(end - clock.GetUtcNow()));
                    await SettleAsync().ConfigureAwait(false);
                    return done();
                }
                await SettleAsync().ConfigureAwait(false);
            }

            return true;
        }

        // True once a timer is due by the end or the condition holds, false after LateTimerWait.
        private static async Task<bool> WaitForDueTimerAsync(SteppableClock clock, Func<bool> done, DateTimeOffset end)
        {
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < LateTimerWait)
            {
                await Task.Delay(PollStep).ConfigureAwait(false);
                if (done() || clock.NextDueTime <= end) return true;
            }

            return false;
        }

        /// <summary>
        /// Holds the next unsubscribe of the bucket named <paramref name="bucketName"/> from the config handler, until the
        /// hold is released or disposed. A bucket that closes leaves the open buckets first and unsubscribes after, so a
        /// test can run work between the two steps.
        /// </summary>
        public UnsubscribeHold HoldNextUnsubscribe(string bucketName) =>
            ((HarnessConfigHandler)_handler).HoldNextUnsubscribe(bucketName);

        /// <summary>
        /// Starts the HTTP streaming listener of the bucket named <paramref name="bucketName"/>, as the bucket refresher
        /// does when no KV node serves the config.
        /// </summary>
        public void StartHttpStreaming(string bucketName) => _handler.StartHttpStreaming(bucketName);

        /// <summary>
        /// Whether the HTTP streaming listener that the handler made for <paramref name="bucket"/> has started. A listener
        /// stays off the network, so a started one waits on its first request.
        /// </summary>
        public bool IsHttpStreaming(BucketBase bucket) =>
            ((RecordingListenerFactory)Context.ServiceProvider.GetRequiredService<IHttpStreamingConfigListenerFactory>())
            .For(bucket)?.Started == true;

        /// <summary>
        /// True when the handler has dispatched the config since the harness was created or <see cref="ForgetDispatched"/>
        /// was last called.
        /// </summary>
        public bool HasDispatched(string bucket, ConfigVersion version) => _sink.Has(bucket, version);

        /// <summary>
        /// Forgets the configs dispatched so far. A benchmark calls it between runs, because each wait scans the record.
        /// </summary>
        public void ForgetDispatched() => _sink.Forget();

        /// <summary>
        /// Does what the handler does for a cluster config, outside the handler queue.
        /// </summary>
        public Task ApplyGlobalAsync(ClusterConfig config)
        {
            // The handler only sees configs that the parser mapped and did not ignore.
            if (MapNetwork(config) is null) return Task.CompletedTask;
            Context.UpdateAppTelemetryClusterConfig(config);
            return Context.ClusterConfigUpdatedAsync(config);
        }

        /// <summary>
        /// Does what the handler does for a bucket config, outside the handler queue, for one open bucket.
        /// </summary>
        public Task ApplyBucketAsync(string bucketName, BucketConfig config)
        {
            if (MapNetwork(config) is null) return Task.CompletedTask;
            Context.UpdateAppTelemetryBucketConfig(config);
            Context.BucketConfigUpdated(config);
            return _buckets[bucketName].ConfigUpdatedAsync(config);
        }

        /// <summary>
        /// Reloads the config of an open bucket from the KV nodes of the newest cluster config, as a DNS SRV rebootstrap
        /// does for each bucket.
        /// </summary>
        public Task ReloadBucketAsync(string bucketName)
        {
            var config = Context.Topology.ClusterNodesConfig ?? Context.GlobalConfig;
            var hosts = (config != null
                ? config.GetBootstrapEndpoints(Options.EnableTls)
                : Options.ConnectionStringValue!.GetBootstrapEndpoints(Options.EnableTls)).ToList();
            return Context.Rebootstrapper.ReloadAsync(_buckets[bucketName], hosts);
        }

        public BucketView Bucket(string name) => new(_buckets[name], Server);

        /// <summary>
        /// The nodes of an open bucket, sorted by node name (endpoint when the endpoint matches no node).
        /// </summary>
        public IReadOnlyList<NodeView> BucketNodes(string bucketName) => _buckets[bucketName].Nodes
            .Select(n => new NodeView(n, Options, Server))
            .OrderBy(n => n.Name ?? n.EndPoint.ToString(), StringComparer.Ordinal)
            .ToList();

        /// <summary>
        /// The server nodes with an open connection that selected the bucket, sorted by name.
        /// </summary>
        public IReadOnlyList<string> HostsWithBucketConnection(string bucketName) => Server.OpenConnections()
            .Where(c => c.Bucket == bucketName)
            .Select(c => c.Host)
            .Distinct()
            .OrderBy(h => h, StringComparer.Ordinal)
            .ToList();

        /// <summary>
        /// Makes node creation throw for the endpoints of this node until <see cref="AllowNodeCreation"/> is called.
        /// An endpoint that matches no node goes by its host. It covers the awaited creations, which are the seeds of the
        /// cluster bootstrap and of a bucket open. A node of a config apply joins at once and connects in the background,
        /// so it is never failed here.
        /// </summary>
        public void FailNodeCreation(string host) => _nodeFactory.SetFailing(host, failing: true);

        public void AllowNodeCreation(string host) => _nodeFactory.SetFailing(host, failing: false);

        /// <summary>
        /// Makes node creation wait for the endpoints of this node until <see cref="ReleaseNodeCreation"/> is called.
        /// The attempt counts in <see cref="NodeCreationAttempts"/> before it waits. Once released, it reads
        /// <see cref="FailNodeCreation"/>, so a test can end a held attempt with a failure. Goes by host like
        /// <see cref="FailNodeCreation"/>.
        /// </summary>
        public void HoldNodeCreation(string host) => _nodeFactory.Hold(host);

        /// <summary>
        /// Completes once a node creation for this node waits on <see cref="HoldNodeCreation"/>.
        /// </summary>
        /// <exception cref="InvalidOperationException">Node creation for this node is not held.</exception>
        public Task NodeCreationHeldAsync(string host) => _nodeFactory.Held(host);

        public void ReleaseNodeCreation(string host) => _nodeFactory.Release(host);

        /// <summary>
        /// Awaited node creation attempts for the endpoints of this node, failed ones included. Goes by host like
        /// <see cref="FailNodeCreation"/>, and counts no node of a config apply.
        /// </summary>
        public int NodeCreationAttempts(string host) => _nodeFactory.Attempts(host);

        private SteppableClock SteppableClockFor(string caller) =>
            Clock as SteppableClock ?? throw new InvalidOperationException(
                $"{caller} needs a harness on a {nameof(SteppableClock)}, but this one runs on {Clock.GetType().Name}.");

        /// <summary>
        /// Checks the condition every few milliseconds of real time until it holds. For tests on real time, where
        /// <see cref="SettleAsync"/> does not apply.
        /// </summary>
        /// <exception cref="TimeoutException">The condition does not hold after <paramref name="timeout"/>.</exception>
        public async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string what)
        {
            var elapsed = Stopwatch.StartNew();
            while (!condition())
            {
                if (elapsed.Elapsed > timeout)
                {
                    throw new TimeoutException($"{what} did not happen in {timeout.TotalSeconds} s.");
                }
                await Task.Delay(PollStep).ConfigureAwait(false);
            }
        }

        private (long Dispatched, long Requests, long TimersCreated, int PendingTimers, long Network, long RefresherWakeUps)
            ReadSignals(SteppableClock clock) =>
            (_sink.DispatchedCount, Server.RequestCount, clock.TimersCreated, clock.PendingTimers.Count, Server.NetworkActivity,
                RefresherWakeUps());

        // The cluster refresher and the refresher of each bucket the harness opened.
        private IEnumerable<BucketConfigRefresher?> BucketRefreshers() => _buckets.Values.Select(b => b.Refresher);

        private bool AnyRefresherRunning() =>
            Context.GlobalConfigRefresher.IsLoopRunning || BucketRefreshers().Any(r => r?.IsLoopRunning == true);

        private long RefresherWakeUps() =>
            Context.GlobalConfigRefresher.LoopWakeUps + BucketRefreshers().Sum(r => r?.LoopWakeUps ?? 0);

        private TimeoutException NotSettled(string reason, SteppableClock clock)
        {
            var now = clock.GetUtcNow();
            var pending = string.Join(", ", clock.PendingTimers.Select(t => $"due in {(t.DueTime - now).TotalMilliseconds} ms"));
            var (dispatched, requests, timersCreated, _, _, _) = ReadSignals(clock);
            var network = Server.HasNetwork
                ? $" Busy connections [{Server.BusyStreams()}]. Running setups [{string.Join(", ", Setups.Running())}]."
                : "";
            return new TimeoutException(
                $"{reason} in {SettleLimit.TotalSeconds} s of real time. Configs dispatched {dispatched} [{_sink.Dispatched()}], " +
                $"requests answered {requests}, timers created {timersCreated}, pending timers [{pending}].{network}" +
                (AnyRefresherRunning() ? " A config refresher loop is still running." : ""));
        }

        // The count covers the whole process, so other tests that compile code delay the quiet rounds too.
        // .NET Framework has no such count.
        private static long CompiledMethodCount() =>
#if NET6_0_OR_GREATER
            System.Runtime.JitInfo.GetCompiledMethodCount();
#else
            0;
#endif

        // A Task.Yield on a pool thread queues to the global queue, behind the work queued there before it.
        // The thread also runs its own local queue first, where Task.Run and most continuations go.
        private static Task YieldToThreadPoolAsync() => Task.Run(static async () =>
        {
            for (var i = 0; i < PoolHopsPerRound; i++)
            {
                await Task.Yield();
            }
        });

        private static TimeSpan NotNegative(TimeSpan duration) => duration < TimeSpan.Zero ? TimeSpan.Zero : duration;

        public async ValueTask DisposeAsync()
        {
            // In real mode the network stops first, so no SDK teardown waits on a host that hangs or stalls.
            // The SDK sees every connection end and any reconnect is refused.
            if (Server.HasNetwork) Server.ShutDownNetwork();

            foreach (var bucket in _buckets.Values)
            {
                await bucket.DisposeAsync().ConfigureAwait(false);
            }

            // Also disposes the config handler and every node.
            Context.Dispose();

            if (Server.HasNetwork) await Server.WhenNetworkStoppedAsync().ConfigureAwait(false);
        }

        internal sealed class NodeView
        {
            internal NodeView(IClusterNode node, ClusterOptions options, FakeClusterServer server)
            {
                var adapter = node.NodesAdapter;
                EndPoint = node.EndPoint;
                Hostname = node.EndPoint.Host;
                Name = server.NodeAt(node.EndPoint);
                NodeUuid = node.NodeUuid;
                Owner = node.Owner?.Name;
                Version = adapter?.ConfigVersion;
                // Built from the adapter because reading a service URI of ClusterNode stamps its last activity.
                QueryUri = adapter is { IsQueryNode: true } ? adapter.GetQueryUri(options) : null;
                SearchUri = adapter is { IsSearchNode: true } ? adapter.GetSearchUri(options) : null;
                AnalyticsUri = adapter is { IsAnalyticsNode: true } ? adapter.GetAnalyticsUri(options) : null;
            }

            /// <summary>
            /// The host the SDK connects to. It is the alternate address on an external network.
            /// </summary>
            public string Hostname { get; }

            public HostEndpointWithPort EndPoint { get; }

            /// <summary>
            /// The name of the server node at <see cref="EndPoint"/>, or null when the endpoint matches no node, like the
            /// Private Link seed.
            /// </summary>
            public string? Name { get; }

            public string NodeUuid { get; }

            /// <summary>
            /// The bucket that owns the node, or null for a global node.
            /// </summary>
            public string? Owner { get; }

            /// <summary>
            /// The version of the config the node adapter came from.
            /// </summary>
            public ConfigVersion? Version { get; }

            public Uri? QueryUri { get; }

            public Uri? SearchUri { get; }

            public Uri? AnalyticsUri { get; }

            public override string ToString() => $"{Name ?? $"{EndPoint} seed"} owner={Owner ?? "none"} rev={Version} query={QueryUri}";
        }

        internal sealed class BucketView
        {
            private readonly Lazy<IReadOnlyDictionary<string, string[]>> _serverGroups;
            private readonly IKeyMapper? _keyMapper;
            private readonly FakeClusterServer _server;

            internal BucketView(CouchbaseBucket bucket, FakeClusterServer server)
            {
                var config = bucket.CurrentConfig;
                _server = server;
                _keyMapper = bucket.KeyMapper;
                Version = config?.ConfigVersion;
                KeyMapperRev = _keyMapper?.Rev;
                Nodes = bucket.Nodes.Select(n => NameOf(n.EndPoint)).OrderBy(h => h, StringComparer.Ordinal).ToList();

                var servers = config?.VBucketServerMap.ServerList ?? [];
                _serverGroups = new Lazy<IReadOnlyDictionary<string, string[]>>(() =>
                    config?.ServerGroupNodeIndexes.ToDictionary(
                        g => g.Key,
                        g => g.Value.Select(i => servers[i]).OrderBy(s => s, StringComparer.Ordinal).ToArray())
                    ?? new Dictionary<string, string[]>());
            }

            /// <summary>
            /// The version of <see cref="BucketBase.CurrentConfig"/>.
            /// </summary>
            public ConfigVersion? Version { get; }

            public ulong? KeyMapperRev { get; }

            /// <summary>
            /// Each server group of the current config, with its vbucket server list entries (host:port).
            /// It is read on first use, because the SDK throws while nodesExt has a data node outside serverList.
            /// </summary>
            public IReadOnlyDictionary<string, string[]> ServerGroups => _serverGroups.Value;

            /// <summary>
            /// Names of the nodes the bucket sends operations to. An endpoint that matches no node shows as host:port.
            /// </summary>
            public IReadOnlyList<string> Nodes { get; }

            /// <summary>
            /// The name of the node that the key mapper sends the vbucket to, or null when it has none.
            /// </summary>
            /// <exception cref="InvalidOperationException">The bucket has no vbucket key mapper.</exception>
            public string? Active(int vbucket)
            {
                var keyMapper = _keyMapper as VBucketKeyMapper
                                ?? throw new InvalidOperationException($"The bucket has a {_keyMapper?.GetType().Name ?? "null"} key mapper.");
                return keyMapper[(short)vbucket].LocatePrimary() is { } endPoint ? NameOf(endPoint) : null;
            }

            private string NameOf(HostEndpointWithPort endPoint) => _server.NodeAt(endPoint) ?? endPoint.ToString();
        }

        /// <summary>
        /// Wraps the real node factory, so nodes are real <see cref="ClusterNode"/> objects. In fake mode each node has
        /// a pool of one fake connection, and in real mode the pool the SDK builds.
        /// </summary>
        private sealed class NodeFactory(FakeClusterServer server, ConnectionSetups setups, ConnectionMode mode) : IClusterNodeFactory
        {
            private readonly ConcurrentDictionary<string, bool> _failingHosts = new(StringComparer.Ordinal);
            private readonly ConcurrentDictionary<string, int> _attempts = new(StringComparer.Ordinal);
            private readonly ConcurrentDictionary<string, HeldCreation> _heldHosts = new(StringComparer.Ordinal);
            private readonly ConcurrentQueue<(HostEndpointWithPort EndPoint, string Bucket)> _bucketCreations = new();
            private ClusterNodeFactory? _inner;
            private int _created;

            public int Created => Volatile.Read(ref _created);

            public int Attempts(string host) => _attempts.TryGetValue(host, out var count) ? count : 0;

            public IReadOnlyList<HostEndpointWithPort> BucketCreations(string bucketName) =>
                _bucketCreations.Where(c => c.Bucket == bucketName).Select(c => c.EndPoint).ToList();

            public void Attach(ClusterContext context)
            {
                var services = context.ServiceProvider;
                var pools = mode == ConnectionMode.Real
                    ? (IConnectionPoolFactory)new ByNodeKindPoolFactory(setups, ClusterNodePools(context),
                        services.GetRequiredService<IConnectionPoolFactory>())
                    : new ServerPoolFactory(server);
                _inner = new ClusterNodeFactory(context, pools,
                    services.GetRequiredService<ILogger<ClusterNode>>(),
                    services.GetRequiredService<ILogger<KvConnectionInitializer>>(),
                    services.GetRequiredService<ObjectPool<OperationBuilder>>(),
                    new NoSaslMechanismFactory(),
                    services.GetRequiredService<Redactor>(),
                    services.GetRequiredService<IRequestTracer>(),
                    services.GetRequiredService<IOperationConfigurator>());
            }

            // The SDK pool factory that ClusterOptions picks, on connections that the server knows come from cluster nodes.
            private IConnectionPoolFactory ClusterNodePools(ClusterContext context)
            {
                var services = context.ServiceProvider;
                var options = context.ClusterOptions;
                var connections = new StreamConnectionFactory(server, setups, options,
                    services.GetRequiredService<ILogger<MultiplexingConnection>>(), clusterNodes: true);
                var scaleControllers = services.GetRequiredService<IConnectionPoolScaleControllerFactory>();
                var redactor = services.GetRequiredService<Redactor>();
#pragma warning disable CS0618 // The SDK reads the same flag to pick its pool factory.
                var channelPools = options.Experiments.ChannelConnectionPools;
#pragma warning restore CS0618
                return channelPools
                    ? new ChannelConnectionPoolFactory(connections, options, scaleControllers, redactor,
                        services.GetRequiredService<ILogger<ChannelConnectionPool>>(), services.GetRequiredService<TimeProvider>())
                    : new ConnectionPoolFactory(connections, options, scaleControllers, redactor,
                        services.GetRequiredService<ILogger<DataFlowConnectionPool>>(), services.GetRequiredService<TimeProvider>());
            }

            public void SetFailing(string host, bool failing)
            {
                if (failing) _failingHosts[host] = true;
                else _failingHosts.TryRemove(host, out _);
            }

            public void Hold(string host) => _heldHosts.TryAdd(host, new HeldCreation());

            public Task Held(string host) => _heldHosts.TryGetValue(host, out var hold)
                ? hold.Reached.Task
                : throw new InvalidOperationException($"Node creation for {host} is not held.");

            public void Release(string host)
            {
                if (_heldHosts.TryRemove(host, out var hold)) hold.Released.TrySetResult(true);
            }

            // Only the harness calls it, before a test can hang a host. In fake mode it completes at once, and in real
            // mode once each connection is set up. A setup request times out after KvTimeout of real time.
            public IClusterNode Create(HostEndpointWithPort endPoint, NodeAdapter? nodeAdapter) =>
                CreateAndConnectAsync(endPoint, nodeAdapter).GetAwaiter().GetResult();

            // The SDK creates the nodes of a config apply this way, and they connect in the background. Hold, Fail and
            // Attempts apply to the awaited creations only, which are the seeds.
            public IClusterNode CreateClusterNode(HostEndpointWithPort endPoint, NodeAdapter nodeAdapter)
            {
                var node = _inner!.CreateClusterNode(endPoint, nodeAdapter);
                Interlocked.Increment(ref _created);
                return node;
            }

            public IClusterNode CreateBucketNode(HostEndpointWithPort endPoint, NodeAdapter nodeAdapter, IBucket owner)
            {
                var node = _inner!.CreateBucketNode(endPoint, nodeAdapter, owner);
                Interlocked.Increment(ref _created);
                return node;
            }

            public Task<IClusterNode> CreateAndConnectAsync(HostEndpointWithPort endPoint, CancellationToken cancellationToken = default) =>
                CreateAndConnectAsync(endPoint, null, cancellationToken);

            public Task<IClusterNode> CreateAndConnectAsync(HostEndpointWithPort endPoint, NodeAdapter? nodeAdapter,
                CancellationToken cancellationToken = default) =>
                CreateAndConnectCoreAsync(endPoint, nodeAdapter, null, cancellationToken);

            public Task<IClusterNode> CreateAndConnectAsync(HostEndpointWithPort endPoint, NodeAdapter? nodeAdapter,
                string bucketName, CancellationToken cancellationToken = default) =>
                CreateAndConnectCoreAsync(endPoint, nodeAdapter, bucketName, cancellationToken);

            private async Task<IClusterNode> CreateAndConnectCoreAsync(HostEndpointWithPort endPoint, NodeAdapter? nodeAdapter,
                string? bucketName, CancellationToken cancellationToken)
            {
                var host = server.NodeAt(endPoint) ?? endPoint.Host;
                _attempts.AddOrUpdate(host, 1, static (_, count) => count + 1);
                if (bucketName is not null) _bucketCreations.Enqueue((endPoint, bucketName));
                if (_heldHosts.TryGetValue(host, out var hold))
                {
                    hold.Reached.TrySetResult(true);
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    await Task.WhenAny(hold.Released.Task, Task.Delay(Timeout.InfiniteTimeSpan, cts.Token)).ConfigureAwait(false);
                    cts.Cancel();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                if (_failingHosts.ContainsKey(host))
                {
                    throw new InvalidOperationException($"The harness fails node creation for {host}.");
                }

                var node = bucketName is null
                    ? await _inner!.CreateAndConnectAsync(endPoint, nodeAdapter, cancellationToken).ConfigureAwait(false)
                    : await _inner!.CreateAndConnectAsync(endPoint, nodeAdapter, bucketName, cancellationToken)
                        .ConfigureAwait(false);
                Interlocked.Increment(ref _created);
                return node;
            }

            private sealed class HeldCreation
            {
                public TaskCompletionSource<bool> Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

                public TaskCompletionSource<bool> Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        /// <summary>
        /// Gives cluster nodes and bucket nodes pools from different factories, so the server can tell their connections apart.
        /// Each pool gets an initializer that ends the connection setups it runs.
        /// </summary>
        private sealed class ByNodeKindPoolFactory(ConnectionSetups setups, IConnectionPoolFactory clusterNodes,
            IConnectionPoolFactory bucketNodes) : IConnectionPoolFactory
        {
            public IConnectionPool Create(IConnectionInitializer connectionInitializer, string? bucketName)
            {
                var tracked = setups.Track(connectionInitializer, bucketName);
                return bucketName is null
                    ? clusterNodes.Create(tracked, bucketName)
                    : bucketNodes.Create(tracked, bucketName);
            }
        }

        private sealed class ServerPoolFactory(FakeClusterServer server) : IConnectionPoolFactory
        {
            public IConnectionPool Create(IConnectionInitializer connectionInitializer, string? bucketName) =>
                new ServerPool(connectionInitializer, bucketName, server);
        }

        /// <summary>
        /// Takes the place of the SDK connection factory in real mode. It skips DNS, the socket and TLS, and returns the
        /// same <see cref="MultiplexingConnection"/> over a stream to the server.
        /// </summary>
        /// <param name="clusterNodes">True for the connections of cluster nodes, which select no bucket.</param>
        /// <remarks>
        /// Each connect begins a connection setup, and the pool initializer that <see cref="ByNodeKindPoolFactory"/>
        /// wraps ends it.
        /// </remarks>
        private sealed class StreamConnectionFactory(FakeClusterServer server, ConnectionSetups setups, ClusterOptions options,
            ILogger<MultiplexingConnection> logger, bool clusterNodes = false) : IConnectionFactory
        {
            public Task<IConnection> CreateAndConnectAsync(HostEndpointWithPort hostEndpoint,
                KvConnectAttempt? connectAttempt, CancellationToken cancellationToken = default)
            {
                var setup = setups.Begin(hostEndpoint);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var stream = server.ConnectStream(hostEndpoint, clusterNodes);
                    IConnection connection = new MultiplexingConnection(stream,
                        options.Tuning.MaximumInFlightOperationsPerConnection, stream.LocalEndPoint, stream.RemoteEndPoint,
                        logger, hostEndpoint.Host);
                    setups.Connected(setup, stream, connection);
                    return Task.FromResult(connection);
                }
                catch (Exception e)
                {
                    setups.End(setup);
                    return Task.FromException<IConnection>(e);
                }
            }
        }

        /// <summary>
        /// A pool with one connection to the fake server. Like a real pool, it lets the node set up the connection.
        /// </summary>
        private sealed class ServerPool(IConnectionInitializer initializer, string? fixedBucketName, FakeClusterServer server)
            : IConnectionPool, IAsyncDisposable
        {
            private FakeClusterServer.Connection? _connection;
            private volatile bool _failed;

            public HostEndpointWithPort EndPoint => initializer.EndPoint;
            public int Size => _connection is null ? 0 : 1;
            public int MinimumSize => 1;
            public int MaximumSize => 1;
            public int PendingSends => 0;
            public bool IsAwaitingFirstConnection => _connection is null;
            public bool HasFailedFirstConnect => _connection is null && _failed;

            // A refused bucket throws from the select, so the node gets no connection, as with the real pool.
            // It never tries again, so a node that joins after a refused bucket stays without a connection. Tests of
            // that retry run in real mode.
            public async Task InitializeAsync(CancellationToken cancellationToken = default)
            {
                var connection = server.Connect(initializer.EndPoint);
                try
                {
                    await initializer.InitializeConnectionAsync(connection, null, cancellationToken).ConfigureAwait(false);
                    if (fixedBucketName is { } bucketName)
                    {
                        await initializer.SelectBucketAsync(connection, bucketName, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                catch
                {
                    if (!cancellationToken.IsCancellationRequested) _failed = true;
                    connection.Dispose();
                    throw;
                }
                _connection = connection;
            }

            public Task SendAsync(IOperation op, CancellationToken cancellationToken = default)
            {
                if (_connection is null)
                {
                    // A node with no data service has no connection, like a real pool.
                    op.HandleOperationCompleted(AsyncStateBase.BuildErrorResponse(op.Opaque, ResponseStatus.TransportFailure));
                    return Task.CompletedTask;
                }
                return op.SendAsync(_connection, cancellationToken);
            }

            public async Task<bool> TrySendImmediatelyAsync(IOperation op, CancellationToken cancellationToken = default)
            {
                await SendAsync(op, cancellationToken).ConfigureAwait(false);
                return true;
            }

            public ValueTask<IAsyncDisposable> FreezePoolAsync(CancellationToken cancellationToken = default) => new(this);

            public IEnumerable<IConnection> GetConnections() => _connection is null ? [] : [_connection];

            public Task ScaleAsync(int delta) => Task.CompletedTask;

            public ValueTask DisposeAsync() => default;

            public void Dispose() => _connection?.Dispose();

            public void Dispose(KvConnectionEnding ending)
            {
                _connection?.SetEnding(ending);
                Dispose();
            }
        }

        // The fake server accepts every client, so the nodes skip SASL.
        private sealed class NoSaslMechanismFactory : ISaslMechanismFactory, ISaslMechanism
        {
            public MechanismType MechanismType => MechanismType.ScramSha512;

            public Task AuthenticateAsync(IConnection connection, CancellationToken cancellationToken = default)
            {
                connection.IsAuthenticated = true;
                return Task.CompletedTask;
            }

            public ISaslMechanism CreatePasswordMechanism(MechanismType mechanismType, string username, string password) => this;

            public ISaslMechanism CreatePasswordMechanism(IConnection connection, string username, string password) => this;

            public ISaslMechanism CreateOAuthBearerMechanism(string token) => this;

            public ISaslMechanism CreateLdapCompatibleMechanism(IConnection connection, string username, string password) => this;
        }

        private sealed class FakeDns(IReadOnlyList<HostEndpoint> records) : IDnsResolver
        {
            private IReadOnlyList<HostEndpoint> _records = records;
            private int _lookups;

            public int Lookups => Volatile.Read(ref _lookups);

            public void SetRecords(IReadOnlyList<HostEndpoint> records) => Volatile.Write(ref _records, records);

            public Task<IPAddress?> GetIpAddressAsync(string hostName, CancellationToken cancellationToken = default) =>
                Task.FromResult<IPAddress?>(null);

            public Task<IEnumerable<HostEndpoint>> GetDnsSrvEntriesAsync(Uri bootstrapUri, CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref _lookups);
                return Task.FromResult<IEnumerable<HostEndpoint>>(Volatile.Read(ref _records));
            }
        }

        /// <summary>
        /// Records every config the handler dispatches, so a test can wait for one. Barrier configs are not recorded.
        /// A bucket config comes as a subscriber call, and a cluster config through <see cref="ClusterConfigTap"/>.
        /// The bucket is null for the cluster config.
        /// </summary>
        private sealed class HandlerSink : IConfigUpdateEventSink
        {
            private readonly object _lock = new();
            private readonly List<(string? Bucket, ConfigVersion Version)> _dispatched = new();
            private readonly List<Waiter> _waiters = new();
            private long _dispatchedCount;

            public string Name => BarrierName;

            /// <summary>
            /// How many configs the handler dispatched. <see cref="Forget"/> does not reset it.
            /// </summary>
            public long DispatchedCount => Interlocked.Read(ref _dispatchedCount);

            public IEnumerable<IClusterNode> ClusterNodes => [];

            public Task Expect(string? bucket, ConfigVersion version)
            {
                lock (_lock)
                {
                    if (_dispatched.Any(d => d.Bucket == bucket && d.Version.Equals(version))) return Task.CompletedTask;

                    var waiter = new Waiter(bucket, version);
                    _waiters.Add(waiter);
                    return waiter.Done.Task;
                }
            }

            public bool Has(string? bucket, ConfigVersion version)
            {
                lock (_lock) return _dispatched.Any(d => d.Bucket == bucket && d.Version.Equals(version));
            }

            public void Forget()
            {
                lock (_lock) _dispatched.Clear();
            }

            public string Dispatched()
            {
                lock (_lock)
                {
                    return string.Join(", ", _dispatched.Select(d => $"{d.Bucket ?? "cluster"} {d.Version}"));
                }
            }

            public Task ConfigUpdatedAsync(BucketConfig newConfig)
            {
                var barrier = newConfig.Name.StartsWith(BarrierName, StringComparison.Ordinal);
                Record(newConfig.Name, newConfig.ConfigVersion, barrier);
                return Task.CompletedTask;
            }

            public void ClusterConfigDispatched(ClusterConfig config) => Record(null, config.ConfigVersion, barrier: false);

            private void Record(string? bucket, ConfigVersion version, bool barrier)
            {
                lock (_lock)
                {
                    if (!barrier)
                    {
                        _dispatched.Add((bucket, version));
                        Interlocked.Increment(ref _dispatchedCount);
                    }

                    foreach (var waiter in _waiters.Where(w => w.Bucket == bucket && w.Version.Equals(version)).ToList())
                    {
                        _waiters.Remove(waiter);
                        waiter.Done.TrySetResult(true);
                    }
                }
            }

            private sealed class Waiter(string? bucket, ConfigVersion version)
            {
                public string? Bucket { get; } = bucket;

                public ConfigVersion Version { get; } = version;

                public TaskCompletionSource<bool> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        /// <summary>
        /// Takes the place of the App Telemetry collector, which the harness turns off. The handler gives it each cluster
        /// config it dispatches, and it passes the config on to the sink. The SDK bootstrap gives it its first config too.
        /// </summary>
        private sealed class ClusterConfigTap(HandlerSink sink) : IAppTelemetryCollector
        {
            public ClusterContext? ClusterContext { get; set; }

            public TimeSpan Backoff { get; set; }

            public TimeSpan PingInterval { get; set; }

            public TimeSpan PingTimeout { get; set; }

            public IAuthenticator? Authenticator { get; set; }

            public Uri? OverrideEndpoint => null;

            public void OnClusterConfigUpdated(ClusterConfig config) => sink.ClusterConfigDispatched(config);

            public void OnBucketConfigUpdated(BucketConfig config)
            {
            }

            public void OnConfigRemoved(string configName)
            {
            }

            public void IncrementMetrics(TimeSpan? operationLatency, string? node, string? alternateNode, string? nodeUuid,
                AppTelemetryServiceType serviceType, AppTelemetryCounterType counterType,
                AppTelemetryRequestType? requestType = null, string? bucket = null)
            {
            }

            public void RecordLatency(TimeSpan latency, string? node, string? alternateNode, string? nodeUuid,
                AppTelemetryRequestType requestType, string? bucket)
            {
            }

            public void Initialize()
            {
            }

            public void Disable()
            {
            }

            public void Enable()
            {
            }

            public bool TryExportMetricsAndReset(out string metricsString)
            {
                metricsString = string.Empty;
                return false;
            }

            public void Dispose()
            {
            }
        }
    }
}

/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2026 Couchbase, Inc.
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
