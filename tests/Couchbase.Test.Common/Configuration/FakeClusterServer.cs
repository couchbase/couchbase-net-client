#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Diagnostics;
using Couchbase.Utils;

namespace Couchbase.Test.Common.Configuration
{
    /// <summary>
    /// The server release that a <see cref="FakeClusterServer"/> plays. It sets what HELLO grants and how the server
    /// pushes and answers config requests.
    /// </summary>
    public enum ServerRelease
    {
        /// <summary>
        /// Server 7.6 and later. HELLO grants the brief push and drops the full push when both are asked.
        /// </summary>
        Current,

        /// <summary>
        /// A server before 7.6, like 7.2. HELLO grants Duplex and the full push, and drops the brief push, the config
        /// fetch with a known version, the not-my-vbucket dedupe and Snappy everywhere. Each push carries the map. A config
        /// fetch ignores the known version and returns the map, and each not-my-vbucket reply carries the map.
        /// </summary>
        Before76
    }

    /// <summary>
    /// Plays the data service of a cluster for <see cref="ConfigHarness"/>, with no network.
    /// Each node answers connection setup, serves the cluster map set for it and pushes cluster map changes.
    /// </summary>
    /// <remarks>
    /// A host is a node name, the hostname of the node in nodesExt. Every method that takes a host takes that name.
    /// The server finds the node of a connection from the endpoint the SDK connects to. Read <see cref="NodeAt"/>.
    /// HELLO grants what the <see cref="Release"/> grants. Read <see cref="Hellos"/>. A connection serves the map of the
    /// bucket it selected, or the global map when it selected none. <see cref="Serve(string, ServedMap, bool)"/> pushes a
    /// map change like a server, so a cluster map change also reaches the bucket connections.
    /// </remarks>
    internal sealed partial class FakeClusterServer
    {
        private static readonly byte[] ErrorMap = Encoding.UTF8.GetBytes("""{"version":2,"revision":1,"errors":{}}""");
        private static readonly byte[] SaslMechanisms = Encoding.UTF8.GetBytes("SCRAM-SHA512 SCRAM-SHA256");
        private static readonly byte[] Manifest = Encoding.UTF8.GetBytes(
            """{"uid":"0","scopes":[{"name":"_default","uid":"0","collections":[{"name":"_default","uid":"0"}]}]}""");

        private readonly object _lock = new();
        private readonly Dictionary<string, BucketMaps> _maps = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _answersLeft = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Queue<byte[]>> _notMyVBucket = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HostState> _hosts = new(StringComparer.Ordinal);
        private readonly List<ConfigFetch> _fetches = new();
        private readonly List<ServerRequest> _received = new();
        private readonly List<HelloRequest> _hellos = new();
        private readonly List<Session> _sessions = new();

        // The nodes that left the cluster, with their reply to SELECT_BUCKET.
        private readonly Dictionary<string, ResponseStatus> _left = new(StringComparer.Ordinal);

        // The buckets that every node refuses to select, with the reply to SELECT_BUCKET.
        private readonly Dictionary<string, ResponseStatus> _refusedBuckets = new(StringComparer.Ordinal);

        // The buckets that one node refuses to select, with the reply to SELECT_BUCKET.
        private readonly Dictionary<(string Host, string Bucket), ResponseStatus> _refusedOnHost = new();

        // A brief push that the node sends right after its next HELLO reply, before the SDK ends the connection setup.
        private readonly Dictionary<string, (string Key, ConfigVersion Version)> _pushAfterHello = new(StringComparer.Ordinal);

        // The buckets whose config fetches every node fails.
        private readonly HashSet<string> _failedBucketFetches = new(StringComparer.Ordinal);

        // The node name at each alternate address endpoint, from every map set so far. So a node keeps its endpoint
        // after it leaves the maps, and the last map to name an endpoint wins.
        private readonly Dictionary<(string Host, int Port), string> _plainEndpoints = new();
        private readonly Dictionary<(string Host, int Port), string> _tlsEndpoints = new();
        private readonly HashSet<string> _alternateHosts = new(StringComparer.Ordinal);
        private readonly HashSet<(string Map, ConfigVersion Version)> _indexed = new();
        private long _requests;

        /// <summary>
        /// A server that answers inside each send, for <see cref="ConnectionMode.Fake"/>.
        /// </summary>
        public FakeClusterServer()
        {
        }

        /// <summary>
        /// A server that the SDK reaches over in-memory streams, for <see cref="ConnectionMode.Real"/>.
        /// </summary>
        public FakeClusterServer(NetworkOptions network)
        {
            _network = network ?? throw new ArgumentNullException(nameof(network));
        }

        /// <summary>
        /// The release the server plays. Set it before the SDK connects.
        /// </summary>
        public ServerRelease Release { get; set; }

        /// <summary>
        /// True when the SDK connects to the TLS ports. An alternate address endpoint then matches a node by its kvSSL
        /// port, else by its kv port.
        /// </summary>
        public bool Tls { get; set; }

        /// <summary>
        /// The node that takes each connection to an endpoint that matches no node, like the Private Link seed on 11207.
        /// A real endpoint load balancer picks a node that the client cannot see. When null, it is the first node by name
        /// of the latest cluster map the server serves, among the nodes that did not <see cref="Leave"/>.
        /// </summary>
        public string? SeedNode { get; set; }

        /// <summary>
        /// How many requests the nodes answered, of any kind.
        /// </summary>
        public long RequestCount => Interlocked.Read(ref _requests);

        /// <summary>
        /// The name of the node at the endpoint, or null when the endpoint matches no node, like the Private Link seed.
        /// </summary>
        /// <remarks>
        /// An endpoint on an alternate address host matches the node with that host and port in a map the server was
        /// given. The port is the kv port, or the kvSSL port with <see cref="Tls"/>. Any other host is a node name, so on
        /// the default network the endpoint host is the name.
        /// </remarks>
        public string? NodeAt(HostEndpointWithPort endPoint)
        {
            lock (_lock)
            {
                var endpoints = Tls ? _tlsEndpoints : _plainEndpoints;
                if (endpoints.TryGetValue((endPoint.Host, endPoint.Port), out var name)) return name;
                return _alternateHosts.Contains(endPoint.Host) ? null : endPoint.Host;
            }
        }

        /// <summary>
        /// The node that takes a connection to the endpoint. It is <see cref="SeedNode"/> for an endpoint that matches no node.
        /// </summary>
        /// <exception cref="InvalidOperationException">The endpoint matches no node and the server serves no cluster map.</exception>
        internal (string Host, bool Seed) Route(HostEndpointWithPort endPoint)
        {
            if (NodeAt(endPoint) is { } name) return (name, false);

            lock (_lock)
            {
                return (SeedNode ?? FirstNodeOfLatestClusterMap()
                    ?? throw new InvalidOperationException($"{endPoint} matches no node, and no node serves a cluster map to pick a seed node from."), true);
            }
        }

        private string? FirstNodeOfLatestClusterMap()
        {
            if (!_maps.TryGetValue(BucketConfig.GlobalBucketName, out var maps)) return null;

            var latest = maps.Nodes.Values.Select(n => n.Map).Prepend(maps.Default)
                .Where(m => m is not null)
                .OrderByDescending(m => m!.Version)
                .FirstOrDefault();
            return latest?.Nodes.Select(n => n.Name).Where(n => !_left.ContainsKey(n)).OrderBy(n => n, StringComparer.Ordinal).FirstOrDefault();
        }

        /// <summary>
        /// Every request the nodes received, in order. In real mode a request counts once the node has read all of it.
        /// </summary>
        public IReadOnlyList<ServerRequest> Received
        {
            get
            {
                lock (_lock) return _received.ToList();
            }
        }

        public int ReceivedCount(string host, OpCode opCode)
        {
            lock (_lock) return _received.Count(r => r.Host == host && r.OpCode == opCode);
        }

        /// <summary>
        /// What happened on the connections to the host so far.
        /// </summary>
        public HostCounters Counters(string host)
        {
            var state = HostFor(host);
            lock (state.Lock)
            {
                return new HostCounters(state, state.Sessions.Where(s => !s.IsClosed).ToList());
            }
        }

        /// <summary>
        /// Every HELLO the nodes answered, in order. <see cref="ClearFetches"/> keeps them.
        /// </summary>
        public IReadOnlyList<HelloRequest> Hellos
        {
            get
            {
                lock (_lock) return _hellos.ToList();
            }
        }

        /// <summary>
        /// Every config fetch the nodes answered, in order.
        /// </summary>
        public IReadOnlyList<ConfigFetch> Fetches
        {
            get
            {
                lock (_lock) return _fetches.ToList();
            }
        }

        public int FetchCount(string host)
        {
            lock (_lock) return _fetches.Count(f => f.Host == host);
        }

        /// <summary>
        /// Forgets the config fetches and the received requests recorded so far. The counters keep counting.
        /// </summary>
        public void ClearFetches()
        {
            lock (_lock)
            {
                _fetches.Clear();
                _received.Clear();
            }
        }

        /// <summary>
        /// Every node serves the map. This drops what the other SetMap calls set for maps of that name.
        /// </summary>
        public void SetMap(ClusterMapBuilder map) => SetMap(Prepare(map));

        /// <summary>
        /// Serializes the map ahead of time, so <see cref="SetMap(ServedMap)"/> does no serialization. Benchmarks use it.
        /// </summary>
        public static ServedMap Prepare(ClusterMapBuilder map) => ServedMap.From(map);

        /// <summary>
        /// Every node serves the prepared map, like <see cref="SetMap(ClusterMapBuilder)"/>.
        /// </summary>
        public void SetMap(ServedMap map)
        {
            lock (_lock)
            {
                var maps = MapsFor(map.Name);
                maps.Default = map;
                maps.Nodes.Clear();
                Index(map);
                if (_left.Count > 0) Rejoin(map, _left.Keys.ToList());
            }
        }

        /// <summary>
        /// Only these nodes serve the map, so the other nodes lag.
        /// </summary>
        public void SetMap(ClusterMapBuilder map, params string[] hosts) => SetMap(map.Name, ServedMap.From(map), hosts);

        /// <summary>
        /// These nodes serve their current map for <paramref name="fetches"/> more fetches, then this map.
        /// </summary>
        public void SetMapAfter(int fetches, ClusterMapBuilder map, params string[] hosts)
        {
            var served = ServedMap.From(map);
            lock (_lock)
            {
                var maps = MapsFor(map.Name);
                Index(served);
                foreach (var host in hosts)
                {
                    if (!maps.Nodes.TryGetValue(host, out var node))
                    {
                        node = new NodeMap(maps.Default ?? throw new InvalidOperationException($"No node serves {map.Name} yet."));
                        maps.Nodes[host] = node;
                    }
                    node.Next = served;
                    node.FetchesBeforeNext = fetches;
                }
            }
        }

        /// <summary>
        /// These nodes answer <paramref name="fetches"/> more config fetches, then fail every one with a temporary failure.
        /// </summary>
        public void FailFetchesAfter(int fetches, params string[] hosts)
        {
            lock (_lock)
            {
                foreach (var host in hosts)
                {
                    _answersLeft[host] = fetches;
                }
            }
        }

        /// <summary>
        /// These nodes answer every config fetch again, after <see cref="FailFetchesAfter"/>.
        /// </summary>
        public void AnswerFetches(params string[] hosts)
        {
            lock (_lock)
            {
                foreach (var host in hosts)
                {
                    _answersLeft.Remove(host);
                }
            }
        }

        /// <summary>
        /// The next data operation on the node gets not-my-vbucket, with the map as the body.
        /// </summary>
        public void NotMyVBucket(string host, ClusterMapBuilder map) => EnqueueNotMyVBucket(host, map.ToUtf8Bytes());

        /// <summary>
        /// The next data operation on the node gets not-my-vbucket with no body, like most replies of a server
        /// during a rebalance.
        /// </summary>
        public void NotMyVBucket(string host) => EnqueueNotMyVBucket(host, []);

        private void EnqueueNotMyVBucket(string host, byte[] body)
        {
            lock (_lock)
            {
                if (!_notMyVBucket.TryGetValue(host, out var bodies))
                {
                    bodies = new Queue<byte[]>();
                    _notMyVBucket[host] = bodies;
                }
                bodies.Enqueue(body);
            }
        }

        /// <summary>
        /// The node serves the map from now on and pushes it in full to its connections for that map.
        /// </summary>
        public void PushFull(string host, ClusterMapBuilder map)
        {
            var served = ServedMap.From(map);
            SetMap(map.Name, served, [host]);
            var bucket = map.Name == BucketConfig.GlobalBucketName ? null : map.Name;
            foreach (var connection in ConnectionsOn(host))
            {
                if (connection.Bucket != bucket || !connection.Has(ServerFeatures.ClustermapChangeNotification)) continue;

                Notify(connection, Notification(served.Version, bucket, DataType.Json, served.Json));
            }
        }

        /// <summary>
        /// The node pushes only the version, to each connection that negotiated brief notifications.
        /// It does not change the map the node serves.
        /// </summary>
        /// <remarks>
        /// Each connection gets the key of the map it uses, which is the bucket name or empty. So one call reaches the
        /// cluster refresher and each bucket refresher. A server does not push this way. Read
        /// <see cref="PushBrief(string, string, ulong, ulong)"/> for the server rule.
        /// </remarks>
        public void PushBrief(string host, ulong epoch, ulong rev)
        {
            foreach (var connection in ConnectionsOn(host))
            {
                if (!connection.Has(ServerFeatures.ClustermapChangeNotificationBrief)) continue;

                Notify(connection, Notification(new ConfigVersion(epoch, rev), connection.Bucket, DataType.None, []));
            }
        }

        /// <summary>
        /// The node pushes only the version with this key, like a server. An empty key is a cluster map push, and it goes
        /// to every connection that negotiated brief notifications, bucket connections included. A bucket name goes only
        /// to the connections that selected that bucket. It does not change the map the node serves.
        /// </summary>
        public void PushBrief(string host, string key, ulong epoch, ulong rev)
        {
            foreach (var connection in ConnectionsOn(host))
            {
                if (key.Length == 0 || connection.Bucket == key) PushBrief(connection, key, epoch, rev);
            }
        }

        /// <summary>
        /// Pushes only the version with this key on one connection, whatever bucket the connection selected. It sends
        /// nothing when the connection did not negotiate brief notifications.
        /// </summary>
        public void PushBrief(Session connection, string key, ulong epoch, ulong rev)
        {
            if (!connection.Has(ServerFeatures.ClustermapChangeNotificationBrief)) return;

            Notify(connection, Notification(new ConfigVersion(epoch, rev), key, DataType.None, []));
        }

        /// <summary>
        /// The next connection to the host that gets a HELLO reply also gets a brief push of the version with this key,
        /// right after the reply. So the push reaches the SDK before the connection setup ends. Only one connection gets it.
        /// </summary>
        public void PushAfterNextHello(string host, string key, ConfigVersion version)
        {
            lock (_lock) _pushAfterHello[host] = (key, version);
        }

        // Called once the HELLO reply is on its way, so the push follows it on the connection.
        private void OnHelloAnswered(Session session)
        {
            (string Key, ConfigVersion Version) push;
            lock (_lock)
            {
                if (!_pushAfterHello.TryGetValue(session.Host, out push)) return;
                _pushAfterHello.Remove(session.Host);
            }
            PushBrief(session, push.Key, push.Version.Epoch, push.Version.Revision);
        }

        /// <summary>
        /// The node serves the map from now on, then pushes it like a server. A global map change goes to every
        /// connection, whatever bucket it selected, with an empty key. A bucket map change goes to the connections that
        /// selected the bucket, with the bucket name as key, and skips a connection that already got this version or a
        /// newer one by a push or a fetch. A connection gets a brief notification when it negotiated brief ones, else a
        /// full one when it negotiated full ones, else none.
        /// </summary>
        public void Serve(string host, ClusterMapBuilder map) => Serve(host, ServedMap.From(map));

        /// <summary>
        /// Serves a prepared map, like <see cref="Serve(string, ClusterMapBuilder)"/>.
        /// </summary>
        /// <param name="notify">False to only set the map, so the connections learn of it on their next fetch.</param>
        public void Serve(string host, ServedMap map, bool notify = true)
        {
            SetMap(map.Name, map, [host]);
            if (!notify) return;

            var bucket = map.Name == BucketConfig.GlobalBucketName ? null : map.Name;
            foreach (var connection in ConnectionsOn(host))
            {
                if (!connection.Has(ServerFeatures.ClustermapChangeNotificationBrief)
                    && !connection.Has(ServerFeatures.ClustermapChangeNotification)) continue;
                if (bucket is not null && (connection.Bucket != bucket || !connection.TakeBucketVersion(map.Version))) continue;

                if (connection.Has(ServerFeatures.ClustermapChangeNotificationBrief))
                {
                    Notify(connection, Notification(map.Version, bucket, DataType.None, []));
                }
                else if (connection.Has(ServerFeatures.ClustermapChangeNotification))
                {
                    Notify(connection, Notification(map.Version, bucket, DataType.Json, map.Json));
                }
            }
        }

        /// <summary>
        /// The node leaves the cluster, like a node that a rebalance removed. It ends every connection to it, seed
        /// connections included, and it has no bucket from now on. It still accepts connections and answers HELLO, the
        /// error map and config fetches, but SELECT_BUCKET fails with <paramref name="selectBucketStatus"/>.
        /// <see cref="HostCounters.SelectBucketsFailed"/> counts these failures. The seed endpoint no longer picks the node.
        /// The node is back once it serves a bucket map that lists it in the vbucket server list, as when it joins again
        /// and a bucket adds it.
        /// </summary>
        /// <remarks>
        /// In fake mode the connections stay open, and only the connections that open later see the state. A fake node
        /// pool never replaces a closed connection, so the node would stay without connections for as long as the SDK
        /// keeps it. In real mode the SDK pool sees the close and reconnects, as with a real node.
        /// </remarks>
        public void Leave(string host, ResponseStatus selectBucketStatus)
        {
            if (selectBucketStatus == ResponseStatus.Success)
            {
                throw new ArgumentException("A node that left fails SELECT_BUCKET.", nameof(selectBucketStatus));
            }

            lock (_lock) _left[host] = selectBucketStatus;
            if (_network is not null) CloseStreams(HostFor(host));
        }

        /// <summary>
        /// Every node fails SELECT_BUCKET for this bucket with <paramref name="status"/>, like a bucket that does not
        /// exist or that the user cannot access. <see cref="HostCounters.SelectBucketsFailed"/> counts these failures.
        /// </summary>
        public void RefuseBucket(string bucket, ResponseStatus status)
        {
            if (status == ResponseStatus.Success)
            {
                throw new ArgumentException("A refused bucket fails SELECT_BUCKET.", nameof(status));
            }

            lock (_lock) _refusedBuckets[bucket] = status;
        }

        /// <summary>
        /// Every node selects the bucket again, after <see cref="RefuseBucket(string, ResponseStatus)"/>.
        /// </summary>
        public void AcceptBucket(string bucket)
        {
            lock (_lock) _refusedBuckets.Remove(bucket);
        }

        /// <summary>
        /// The node fails SELECT_BUCKET for this bucket with <paramref name="status"/> until
        /// <see cref="AcceptBucket(string, string)"/>,
        /// like a new node that the bucket map lists before the node serves the bucket. Open connections keep their
        /// bucket. <see cref="HostCounters.SelectBucketsFailed"/> counts these failures.
        /// </summary>
        public void RefuseBucket(string host, string bucket, ResponseStatus status)
        {
            if (status == ResponseStatus.Success)
            {
                throw new ArgumentException("A refused bucket fails SELECT_BUCKET.", nameof(status));
            }

            lock (_lock) _refusedOnHost[(host, bucket)] = status;
        }

        /// <summary>
        /// The node selects the bucket again, after <see cref="RefuseBucket(string, string, ResponseStatus)"/>.
        /// </summary>
        public void AcceptBucket(string host, string bucket)
        {
            lock (_lock) _refusedOnHost.Remove((host, bucket));
        }

        /// <summary>
        /// While on, every node fails each config fetch on a connection that selected the bucket with a temporary
        /// failure. Fetches of the cluster map and of other buckets work.
        /// </summary>
        public void FailBucketFetches(string bucket, bool fail)
        {
            lock (_lock)
            {
                if (fail) _failedBucketFetches.Add(bucket);
                else _failedBucketFetches.Remove(bucket);
            }
        }

        /// <summary>
        /// True from <see cref="Leave"/> until the node serves a bucket map that lists it as a bucket node.
        /// </summary>
        public bool HasLeft(string host)
        {
            lock (_lock) return _left.ContainsKey(host);
        }

        private void Notify(Session connection, SlicedMemoryOwner<byte> frame)
        {
            Interlocked.Increment(ref HostFor(connection.Host).PushesSent);
            connection.Push(frame);
        }

        internal Connection Connect(HostEndpointWithPort endPoint)
        {
            if (_network is not null)
            {
                throw new InvalidOperationException("This server takes stream connections. Call ConnectStream.");
            }

            var (host, seed) = Route(endPoint);
            var connection = new Connection(this, endPoint, host, seed);
            var state = HostFor(host);
            lock (state.Lock) state.Sessions.Add(connection);
            lock (_lock) _sessions.Add(connection);
            Interlocked.Increment(ref state.ConnectionsOpened);
            return connection;
        }

        private void Disconnect(Session session)
        {
            var state = HostFor(session.Host);
            lock (state.Lock) state.Sessions.Remove(session);
            lock (_lock) _sessions.Remove(session);
            Interlocked.Increment(ref state.ConnectionsClosed);
        }

        /// <summary>
        /// The open connections to every host, in the order they opened.
        /// </summary>
        public IReadOnlyList<Session> OpenConnections()
        {
            lock (_lock) return _sessions.Where(c => !c.IsClosed).ToList();
        }

        /// <summary>
        /// The open connections to the host, in the order they opened.
        /// </summary>
        public IReadOnlyList<Session> ConnectionsOn(string host)
        {
            lock (_lock) return _sessions.Where(c => c.Host == host && !c.IsClosed).ToList();
        }

        private HostState HostFor(string host)
        {
            lock (_lock)
            {
                if (!_hosts.TryGetValue(host, out var state))
                {
                    state = new HostState(host);
                    _hosts[host] = state;
                }
                return state;
            }
        }

        private void SetMap(string name, ServedMap served, string[] hosts)
        {
            lock (_lock)
            {
                var maps = MapsFor(name);
                Index(served);
                foreach (var host in hosts)
                {
                    maps.Nodes[host] = new NodeMap(served);
                }
                Rejoin(served, hosts);
            }
        }

        // The caller holds the lock. A node that left is back once it serves a map that lists it as a bucket node.
        private void Rejoin(ServedMap map, IReadOnlyCollection<string> hosts)
        {
            if (_left.Count == 0 || map.Name == BucketConfig.GlobalBucketName) return;

            foreach (var host in hosts)
            {
                if (_left.ContainsKey(host) && map.BucketNodes.Contains(host)) _left.Remove(host);
            }
        }

        // The caller holds the lock. Every node serves the same nodes for one version of a map, so one body per version is read.
        private void Index(ServedMap map)
        {
            if (!map.HasAlternateAddresses || !_indexed.Add((map.Name, map.Version))) return;

            foreach (var node in map.Nodes)
            {
                foreach (var alternate in node.Alternates)
                {
                    _alternateHosts.Add(alternate.Host);
                    if (alternate.Kv > 0) _plainEndpoints[(alternate.Host, alternate.Kv)] = node.Name;
                    if (alternate.KvSsl > 0) _tlsEndpoints[(alternate.Host, alternate.KvSsl)] = node.Name;
                }
            }
        }

        private BucketMaps MapsFor(string name)
        {
            if (!_maps.TryGetValue(name, out var maps))
            {
                maps = new BucketMaps();
                _maps[name] = maps;
            }
            return maps;
        }

        /// <summary>
        /// Records a request the node has read. Call <see cref="Answer"/> for it next, now or once the host stops hanging.
        /// </summary>
        private void Receive(Session session, ReadOnlySpan<byte> packet)
        {
            var request = new Request(packet);
            var record = new ServerRequest(session.Host, session.Id, request.OpCode, session.Bucket,
                request.OpCode == OpCode.GetClusterConfig ? KnownVersion(request) : null, session.IsSeed);
            lock (_lock) _received.Add(record);
            Interlocked.Increment(ref HostFor(session.Host).RequestsReceived);
        }

        private SlicedMemoryOwner<byte> Answer(Session session, ReadOnlySpan<byte> packet)
        {
            Interlocked.Increment(ref _requests);
            Interlocked.Increment(ref HostFor(session.Host).RequestsAnswered);
            var request = new Request(packet);
            switch (request.OpCode)
            {
                case OpCode.Helo:
                    var asked = ReadFeatures(request.Value);
                    var granted = Grant(asked);
                    lock (_lock) _hellos.Add(new HelloRequest(session.Host, session.Id, asked, granted ?? []));
                    if (granted is null) return Response(request, ResponseStatus.InvalidArguments);
                    session.Negotiate(granted);
                    return Response(request, ResponseStatus.Success, DataType.None, WriteFeatures(granted));
                case OpCode.GetErrorMap:
                    return Response(request, ResponseStatus.Success, DataType.Json, ErrorMap);
                case OpCode.SaslList:
                    return Response(request, ResponseStatus.Success, DataType.None, SaslMechanisms);
                case OpCode.SelectBucket:
                    var bucket = Encoding.UTF8.GetString(request.Key.ToArray());
                    if (SelectBucketStatus(session.Host, bucket) is { } refused)
                    {
                        Interlocked.Increment(ref HostFor(session.Host).SelectBucketsFailed);
                        return Response(request, refused);
                    }
                    session.Bucket = bucket;
                    return Response(request, ResponseStatus.Success);
                case OpCode.GetCollectionsManifest:
                    return Response(request, ResponseStatus.Success, DataType.Json, Manifest);
                case OpCode.GetClusterConfig:
                    return ClusterConfig(session, request);
                default:
                    return DataOperation(session, request);
            }
        }

        private static List<ServerFeatures> ReadFeatures(ReadOnlySpan<byte> value)
        {
            var features = new List<ServerFeatures>();
            for (var i = 0; i + 1 < value.Length; i += 2)
            {
                features.Add((ServerFeatures)BinaryPrimitives.ReadUInt16BigEndian(value.Slice(i)));
            }
            return features;
        }

        private static byte[] WriteFeatures(IReadOnlyList<ServerFeatures> features)
        {
            var value = new byte[features.Count * 2];
            for (var i = 0; i < features.Count; i++)
            {
                BinaryPrimitives.WriteUInt16BigEndian(value.AsSpan(i * 2), (ushort)features[i]);
            }
            return value;
        }

        // A push feature needs Duplex in the same HELLO or the HELLO fails. From 7.6 on the brief push takes the place of
        // the full one when both are asked. A server before 7.6 does not know the newer features and leaves them out of
        // its reply. Null means the HELLO fails.
        private List<ServerFeatures>? Grant(List<ServerFeatures> asked)
        {
            if (Release == ServerRelease.Before76)
            {
                asked = asked.Where(f => f is not (ServerFeatures.ClustermapChangeNotificationBrief
                    or ServerFeatures.GetClusterConfigWithKnownVersion or ServerFeatures.DedupeNotMyVbucketClustermap
                    or ServerFeatures.SnappyEverywhere)).ToList();
            }

            var brief = asked.Contains(ServerFeatures.ClustermapChangeNotificationBrief);
            if (!asked.Contains(ServerFeatures.Duplex) && (brief || asked.Contains(ServerFeatures.ClustermapChangeNotification)))
            {
                return null;
            }

            return asked.Distinct().Where(f => !(brief && f == ServerFeatures.ClustermapChangeNotification)).ToList();
        }

        private ResponseStatus? SelectBucketStatus(string host, string bucket)
        {
            lock (_lock)
            {
                if (_left.TryGetValue(host, out var status)) return status;
                if (_refusedOnHost.TryGetValue((host, bucket), out status)) return status;
                return _refusedBuckets.TryGetValue(bucket, out status) ? status : null;
            }
        }

        private static ConfigVersion? KnownVersion(Request request) =>
            request.Extras.Length == 16
                ? new ConfigVersion(BinaryPrimitives.ReadUInt64BigEndian(request.Extras),
                    BinaryPrimitives.ReadUInt64BigEndian(request.Extras.Slice(8)))
                : null;

        private SlicedMemoryOwner<byte> ClusterConfig(Session connection, Request request)
        {
            var known = KnownVersion(request);

            lock (_lock)
            {
                var name = connection.Bucket ?? BucketConfig.GlobalBucketName;
                if (known is not null && !connection.Has(ServerFeatures.GetClusterConfigWithKnownVersion)
                    && Release != ServerRelease.Before76)
                {
                    return Response(request, ResponseStatus.InvalidArguments);
                }

                if (connection.Bucket is { } fetched && _failedBucketFetches.Contains(fetched))
                {
                    _fetches.Add(new ConfigFetch(connection.Host, connection.Bucket, known, null, connection.IsSeed));
                    return Response(request, ResponseStatus.TemporaryFailure);
                }

                if (_answersLeft.TryGetValue(connection.Host, out var answersLeft))
                {
                    if (answersLeft == 0)
                    {
                        _fetches.Add(new ConfigFetch(connection.Host, connection.Bucket, known, null, connection.IsSeed));
                        return Response(request, ResponseStatus.TemporaryFailure);
                    }
                    _answersLeft[connection.Host] = answersLeft - 1;
                }

                var map = Serve(name, connection.Host)
                          ?? throw new InvalidOperationException($"No map of {name} is set for {connection.Host}.");

                // Like the server, answer with no map when the client already has this version or a newer one.
                var newer = known is null || Release == ServerRelease.Before76 || map.Version > known.Value;
                if (newer && connection.Bucket is not null) connection.TakeBucketVersion(map.Version);
                _fetches.Add(new ConfigFetch(connection.Host, connection.Bucket, known, newer ? map.Version : null, connection.IsSeed));
                return newer
                    ? Response(request, ResponseStatus.Success, DataType.Json, map.Json)
                    : Response(request, ResponseStatus.Success);
            }
        }

        private ServedMap? Serve(string name, string host)
        {
            if (!_maps.TryGetValue(name, out var maps)) return null;
            if (!maps.Nodes.TryGetValue(host, out var node)) return maps.Default;

            if (node.Next is not null && node.FetchesBeforeNext-- <= 0)
            {
                node.Map = node.Next;
                node.Next = null;
            }
            return node.Map;
        }

        // The map the node serves now, with no step towards a map set by SetMapAfter. The caller holds the lock.
        private ServedMap? Current(string name, string host) =>
            !_maps.TryGetValue(name, out var maps) ? null
            : maps.Nodes.TryGetValue(host, out var node) ? node.Map : maps.Default;

        private SlicedMemoryOwner<byte> DataOperation(Session connection, Request request)
        {
            byte[]? body = null;
            lock (_lock)
            {
                if (_notMyVBucket.TryGetValue(connection.Host, out var bodies) && bodies.Count > 0)
                {
                    body = bodies.Dequeue();
                    if (body.Length == 0 && Release == ServerRelease.Before76 && connection.Bucket is { } bucket)
                    {
                        body = Current(bucket, connection.Host)?.Json ?? body;
                    }
                }
            }

            if (body is not null)
            {
                return body.Length == 0
                    ? Response(request, ResponseStatus.VBucketBelongsToAnotherServer)
                    : Response(request, ResponseStatus.VBucketBelongsToAnotherServer, DataType.Json, body);
            }

            // The bucket holds no documents.
            return Response(request, request.OpCode == OpCode.NoOp ? ResponseStatus.Success : ResponseStatus.KeyNotFound);
        }

        private static SlicedMemoryOwner<byte> Response(Request request, ResponseStatus status,
            DataType dataType = DataType.None, ReadOnlySpan<byte> value = default) =>
            Frame(Magic.ClientResponse, (byte)request.OpCode, (short)status, request.Opaque, dataType, [], [], value);

        // A server uses the bucket name as key, and an empty key for the global map. The extras hold the epoch and the revision.
        private static SlicedMemoryOwner<byte> Notification(ConfigVersion version, string? key, DataType dataType,
            ReadOnlySpan<byte> value)
        {
            Span<byte> extras = stackalloc byte[16];
            BinaryPrimitives.WriteUInt64BigEndian(extras, version.Epoch);
            BinaryPrimitives.WriteUInt64BigEndian(extras.Slice(8), version.Revision);
            const byte clusterMapChangeNotification = 0x01;
            return Frame(Magic.ServerRequest, clusterMapChangeNotification, 0, 0, dataType, extras,
                Encoding.UTF8.GetBytes(key ?? string.Empty), value);
        }

        private static SlicedMemoryOwner<byte> Frame(Magic magic, byte opCode, short status, uint opaque, DataType dataType,
            ReadOnlySpan<byte> extras, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
        {
            var bodyLength = extras.Length + key.Length + value.Length;
            var frame = MemoryPool<byte>.Shared.RentAndSlice(OperationHeader.Length + bodyLength);
            var span = frame.Memory.Span;
            span.Slice(0, OperationHeader.Length).Clear();
            span[HeaderOffsets.Magic] = (byte)magic;
            span[HeaderOffsets.Opcode] = opCode;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(HeaderOffsets.KeyLength), (ushort)key.Length);
            span[HeaderOffsets.ExtrasLength] = (byte)extras.Length;
            span[HeaderOffsets.Datatype] = (byte)dataType;
            BinaryPrimitives.WriteInt16BigEndian(span.Slice(HeaderOffsets.Status), status);
            BinaryPrimitives.WriteInt32BigEndian(span.Slice(HeaderOffsets.BodyLength), bodyLength);
            // The SDK writes the opaque little endian and the server echoes the bytes.
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(HeaderOffsets.Opaque), opaque);

            var body = span.Slice(OperationHeader.Length);
            extras.CopyTo(body);
            key.CopyTo(body.Slice(extras.Length));
            value.CopyTo(body.Slice(extras.Length + key.Length));
            return frame;
        }

        private readonly ref struct Request
        {
            public Request(ReadOnlySpan<byte> packet)
            {
                OpCode = (OpCode)packet[HeaderOffsets.Opcode];
                var framingExtrasLength = 0;
                int keyLength;
                if (packet[HeaderOffsets.Magic] == (byte)Magic.AltRequest)
                {
                    framingExtrasLength = packet[HeaderOffsets.FramingExtras];
                    keyLength = packet[HeaderOffsets.AltKeyLength];
                }
                else
                {
                    keyLength = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(HeaderOffsets.KeyLength));
                }

                var extrasLength = packet[HeaderOffsets.ExtrasLength];
                var bodyLength = BinaryPrimitives.ReadInt32BigEndian(packet.Slice(HeaderOffsets.BodyLength));
                Opaque = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(HeaderOffsets.Opaque));

                var body = packet.Slice(OperationHeader.Length, bodyLength).Slice(framingExtrasLength);
                Extras = body.Slice(0, extrasLength);
                Key = body.Slice(extrasLength, keyLength);
                Value = body.Slice(extrasLength + keyLength);
            }

            public OpCode OpCode { get; }

            public uint Opaque { get; }

            public ReadOnlySpan<byte> Extras { get; }

            public ReadOnlySpan<byte> Key { get; }

            public ReadOnlySpan<byte> Value { get; }
        }

        /// <summary>
        /// A map in the form the nodes serve it.
        /// </summary>
        internal sealed class ServedMap(string name, byte[] json, ConfigVersion version)
        {
            private bool? _hasAlternateAddresses;
            private IReadOnlyList<ServedNode>? _nodes;
            private HashSet<string>? _bucketNodes;

            public string Name { get; } = name;

            public byte[] Json { get; } = json;

            public ConfigVersion Version { get; } = version;

            internal bool HasAlternateAddresses =>
                _hasAlternateAddresses ??= Json.AsSpan().IndexOf("\"alternateAddresses\""u8) >= 0;

            /// <summary>
            /// The nodesExt entries that have a hostname, read from the JSON on first use.
            /// </summary>
            internal IReadOnlyList<ServedNode> Nodes => _nodes ??= ServedNode.Read(Json);

            /// <summary>
            /// The node names of the vbucket server list, read from the JSON on first use. Empty for the global map.
            /// </summary>
            internal IReadOnlyCollection<string> BucketNodes => _bucketNodes ??= ReadServerList(Json);

            public static ServedMap From(ClusterMapBuilder map)
            {
                var json = map.ToUtf8Bytes();
                var config = JsonSerializer.Deserialize(json, InternalSerializationContext.Default.BucketConfig)!;
                return new ServedMap(map.Name, json, config.ConfigVersion);
            }

            private static HashSet<string> ReadServerList(byte[] json)
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.TryGetProperty("vBucketServerMap", out var map) && map.TryGetProperty("serverList", out var servers))
                {
                    foreach (var server in servers.EnumerateArray())
                    {
                        if (server.GetString() is not { } entry) continue;
                        var colon = entry.LastIndexOf(':');
                        names.Add(colon < 0 ? entry : entry.Substring(0, colon));
                    }
                }
                return names;
            }
        }

        /// <summary>
        /// The name of one nodesExt entry and the KV endpoints of its alternate addresses.
        /// </summary>
        internal sealed class ServedNode(string name, IReadOnlyList<(string Host, int Kv, int KvSsl)> alternates)
        {
            public string Name { get; } = name;

            public IReadOnlyList<(string Host, int Kv, int KvSsl)> Alternates { get; } = alternates;

            // Like the SDK, an alternate address with ports offers only those ports, and one without keeps the node ports.
            public static IReadOnlyList<ServedNode> Read(byte[] json)
            {
                // Only nodesExt is parsed, as the vbucket maps are most of the body.
                var reader = new Utf8JsonReader(json);
                reader.Read();
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    var isNodesExt = reader.ValueTextEquals("nodesExt"u8);
                    reader.Read();
                    if (!isNodesExt)
                    {
                        reader.Skip();
                        continue;
                    }

                    using var nodesExt = JsonDocument.ParseValue(ref reader);
                    return Read(nodesExt.RootElement);
                }
                return [];
            }

            private static List<ServedNode> Read(JsonElement nodesExt)
            {
                var nodes = new List<ServedNode>();
                foreach (var node in nodesExt.EnumerateArray())
                {
                    if (!node.TryGetProperty("hostname", out var hostname) || hostname.GetString() is not { } name) continue;

                    node.TryGetProperty("services", out var services);
                    var alternates = new List<(string, int, int)>();
                    if (node.TryGetProperty("alternateAddresses", out var networks))
                    {
                        foreach (var network in networks.EnumerateObject())
                        {
                            if (!network.Value.TryGetProperty("hostname", out var host) || host.GetString() is not { } alternateHost) continue;

                            var ports = network.Value.TryGetProperty("ports", out var alternatePorts) ? alternatePorts : services;
                            alternates.Add((alternateHost, Port(ports, "kv"), Port(ports, "kvSSL")));
                        }
                    }
                    nodes.Add(new ServedNode(name, alternates));
                }
                return nodes;
            }

            private static int Port(JsonElement ports, string key) =>
                ports.ValueKind == JsonValueKind.Object && ports.TryGetProperty(key, out var port) ? port.GetInt32() : 0;
        }

        private sealed class NodeMap(ServedMap map)
        {
            public ServedMap Map { get; set; } = map;

            public ServedMap? Next { get; set; }

            public int FetchesBeforeNext { get; set; }
        }

        private sealed class BucketMaps
        {
            public ServedMap? Default { get; set; }

            public Dictionary<string, NodeMap> Nodes { get; } = new(StringComparer.Ordinal);
        }

        /// <summary>
        /// What a node knows about one connection to it, in either mode.
        /// </summary>
        internal abstract class Session
        {
            private static int _lastId;

            private volatile HashSet<ServerFeatures> _features = new();
            private string? _bucket;
            private readonly object _versionLock = new();
            private ConfigVersion? _bucketVersion;

            protected Session(string host, HostEndpointWithPort address, bool isSeed)
            {
                Host = host;
                Address = address;
                IsSeed = isSeed;
                Id = Interlocked.Increment(ref _lastId);
            }

            /// <summary>
            /// The name of the node that serves the connection.
            /// </summary>
            public string Host { get; }

            /// <summary>
            /// The endpoint the SDK connected to. It is the alternate address on an external network.
            /// </summary>
            public HostEndpointWithPort Address { get; }

            /// <summary>
            /// True when <see cref="Address"/> matches no node, so the connection went to <see cref="SeedNode"/>.
            /// </summary>
            public bool IsSeed { get; }

            /// <summary>
            /// Tells the connections apart in <see cref="ServerRequest.Session"/>.
            /// </summary>
            public int Id { get; }

            /// <summary>
            /// The selected bucket, or null.
            /// </summary>
            public string? Bucket
            {
                get => Volatile.Read(ref _bucket);
                internal set => Volatile.Write(ref _bucket, value);
            }

            /// <summary>
            /// Requests the node read on this connection and holds unanswered, because the host hangs.
            /// </summary>
            public virtual int RepliesHeld => 0;

            /// <summary>
            /// Cluster map notifications the node holds for this connection, because the host hangs.
            /// </summary>
            public virtual int PushesHeld => 0;

            /// <summary>
            /// SDK writes on this connection that wait for room in the buffer to the node.
            /// </summary>
            public virtual int BlockedWrites => 0;

            public abstract bool IsClosed { get; }

            internal bool Has(ServerFeatures feature) => _features.Contains(feature);

            internal void Negotiate(IEnumerable<ServerFeatures> granted) => _features = new HashSet<ServerFeatures>(granted);

            /// <summary>
            /// Notes that the connection got this version of its bucket map. False when it already got it or a newer one.
            /// </summary>
            internal bool TakeBucketVersion(ConfigVersion version)
            {
                lock (_versionLock)
                {
                    if (_bucketVersion is { } sent && sent >= version) return false;
                    _bucketVersion = version;
                    return true;
                }
            }

            /// <summary>
            /// Sends a server request frame to the client. The session owns the frame from here.
            /// </summary>
            internal abstract void Push(SlicedMemoryOwner<byte> frame);

            public override string ToString() =>
                $"{Host}{(IsSeed ? $" seed {Address}" : "")} #{Id} bucket={Bucket ?? "none"} held={RepliesHeld}";
        }

        /// <summary>
        /// One KV connection from a <see cref="ClusterNode"/> to a node of the fake server.
        /// Requests are answered before <see cref="SendAsync"/> returns.
        /// </summary>
        internal sealed class Connection : Session, IConnection
        {
            private static long _lastConnectionId;

            private readonly FakeClusterServer _server;
            private readonly CancellationTokenSource _closed = new();
            private int _disposed;

            internal Connection(FakeClusterServer server, HostEndpointWithPort endPoint, string host, bool isSeed)
                : base(host, endPoint, isSeed)
            {
                _server = server;
                EndPoint = new IPEndPoint(IPAddress.Loopback, endPoint.Port);
                ConnectionId = (ulong)Interlocked.Increment(ref _lastConnectionId);
                ContextId = ConnectionId.ToString("x16");
            }

            public override bool IsClosed => IsDead;

            public string ContextId { get; }

            public ulong ConnectionId { get; }

            public bool IsAuthenticated { get; set; }

            public bool IsSecure => false;

            public bool IsConnected => !IsDead;

            public EndPoint EndPoint { get; }

            public EndPoint LocalEndPoint { get; } = new IPEndPoint(IPAddress.Loopback, 0);

            public EndpointState EndpointState { get; set; } = EndpointState.Connected;

            public bool IsDead => Volatile.Read(ref _disposed) == 1;

            public CancellationToken ClosedToken => _closed.Token;

            public TimeSpan IdleTime => TimeSpan.Zero;

            public ServerFeatureSet ServerFeatures { get; set; } = ServerFeatureSet.Empty;

            public string? SupportedSaslMechanisms { get; set; }

            public string RemoteHost => Address.Host;

            public string LocalHost => "127.0.0.1";

            public Action<SlicedMemoryOwner<byte>>? OnClusterMapChangeNotification { get; set; }

            public ValueTask SendAsync(ReadOnlyMemory<byte> buffer, IOperation operation,
                CancellationToken cancellationToken = default)
            {
                if (IsDead)
                {
                    throw new SocketNotAvailableException($"The connection to {Host} is closed.");
                }

                _server.Receive(this, buffer.Span);
                var helo = buffer.Span[HeaderOffsets.Opcode] == (byte)OpCode.Helo;
                operation.HandleOperationCompleted(_server.Answer(this, buffer.Span));
                if (helo) _server.OnHelloAnswered(this);
                return default;
            }

            public ValueTask CloseAsync(TimeSpan timeout)
            {
                Dispose();
                return default;
            }

            public void AddTags(IRequestSpan span)
            {
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

                _server.Disconnect(this);
                _closed.Cancel();
                _closed.Dispose();
            }

            // The receive loop of a real connection hands server requests to the same callback.
            internal override void Push(SlicedMemoryOwner<byte> frame)
            {
                var callback = OnClusterMapChangeNotification;
                if (callback is null)
                {
                    frame.Dispose();
                    return;
                }
                callback(frame);
            }
        }
    }

    /// <summary>
    /// One GetClusterConfig request a node answered.
    /// </summary>
    internal sealed class ConfigFetch(string host, string? bucket, ConfigVersion? knownVersion, ConfigVersion? served, bool seed)
    {
        public string Host { get; } = host;

        /// <summary>
        /// The <see cref="FakeClusterServer.Session.IsSeed"/> of the connection.
        /// </summary>
        public bool Seed { get; } = seed;

        /// <summary>
        /// The bucket selected on the connection, or null for the global map.
        /// </summary>
        public string? Bucket { get; } = bucket;

        /// <summary>
        /// The version the client sent in the extras, or null when it asked for the map whatever the version.
        /// </summary>
        public ConfigVersion? KnownVersion { get; } = knownVersion;

        /// <summary>
        /// The version of the map in the answer, or null when the answer had no map.
        /// </summary>
        public ConfigVersion? Served { get; } = served;

        public override string ToString() =>
            $"{Host}{(Seed ? " seed" : "")} bucket={Bucket ?? "none"} known={KnownVersion?.ToString() ?? "none"} served={Served?.ToString() ?? "none"}";
    }

    /// <summary>
    /// One HELLO a node answered.
    /// </summary>
    internal sealed class HelloRequest(string host, int session, IReadOnlyList<ServerFeatures> asked,
        IReadOnlyList<ServerFeatures> granted)
    {
        public string Host { get; } = host;

        /// <summary>
        /// The <see cref="FakeClusterServer.Session.Id"/> of the connection.
        /// </summary>
        public int Session { get; } = session;

        /// <summary>
        /// The features the SDK asked for, in its order.
        /// </summary>
        public IReadOnlyList<ServerFeatures> Asked { get; } = asked;

        /// <summary>
        /// The features the node granted. Empty when the HELLO failed.
        /// </summary>
        public IReadOnlyList<ServerFeatures> Granted { get; } = granted;

        public override string ToString() => $"{Host} #{Session} asked=[{string.Join(", ", Asked)}] granted=[{string.Join(", ", Granted)}]";
    }

    /// <summary>
    /// One request a node received, answered or not.
    /// </summary>
    internal sealed class ServerRequest(string host, int session, OpCode opCode, string? bucket, ConfigVersion? knownVersion, bool seed)
    {
        public string Host { get; } = host;

        /// <summary>
        /// The <see cref="FakeClusterServer.Session.IsSeed"/> of the connection.
        /// </summary>
        public bool Seed { get; } = seed;

        /// <summary>
        /// The <see cref="FakeClusterServer.Session.Id"/> of the connection.
        /// </summary>
        public int Session { get; } = session;

        public OpCode OpCode { get; } = opCode;

        /// <summary>
        /// The bucket selected on the connection when the request came, or null.
        /// </summary>
        public string? Bucket { get; } = bucket;

        /// <summary>
        /// For a GetClusterConfig, the version the client sent in the extras, or null.
        /// </summary>
        public ConfigVersion? KnownVersion { get; } = knownVersion;

        public override string ToString() =>
            $"{Host}{(Seed ? " seed" : "")} #{Session} {OpCode} bucket={Bucket ?? "none"} known={KnownVersion?.ToString() ?? "none"}";
    }

    /// <summary>
    /// What happened on the connections to one host, read at one point in time.
    /// </summary>
    internal sealed class HostCounters
    {
        internal HostCounters(FakeClusterServer.HostState state, IReadOnlyList<FakeClusterServer.Session> open)
        {
            RequestsReceived = Interlocked.Read(ref state.RequestsReceived);
            RequestsAnswered = Interlocked.Read(ref state.RequestsAnswered);
            ConnectionsOpened = Interlocked.Read(ref state.ConnectionsOpened);
            ConnectionsClosed = Interlocked.Read(ref state.ConnectionsClosed);
            ConnectionsRefused = Interlocked.Read(ref state.ConnectionsRefused);
            PartialReadsByServer = Interlocked.Read(ref state.PartialReadsByServer);
            PartialReadsBySdk = Interlocked.Read(ref state.PartialReadsBySdk);
            PushesSent = Interlocked.Read(ref state.PushesSent);
            SelectBucketsFailed = Interlocked.Read(ref state.SelectBucketsFailed);
            OpenConnections = open.Count;
            RepliesHeld = open.Sum(s => s.RepliesHeld);
            PushesHeld = open.Sum(s => s.PushesHeld);
            BlockedWrites = open.Sum(s => s.BlockedWrites);
        }

        public long RequestsReceived { get; }

        public long RequestsAnswered { get; }

        /// <summary>
        /// Requests the node read and holds unanswered, because the host hangs.
        /// </summary>
        public int RepliesHeld { get; }

        /// <summary>
        /// Cluster map notifications the node holds, because the host hangs.
        /// </summary>
        public int PushesHeld { get; }

        /// <summary>
        /// Cluster map notifications the node sent or holds, brief and full.
        /// </summary>
        public long PushesSent { get; }

        /// <summary>
        /// SELECT_BUCKET requests the node failed, because it left the cluster or refuses the bucket.
        /// </summary>
        public long SelectBucketsFailed { get; }

        public long ConnectionsOpened { get; }

        /// <summary>
        /// Connections that ended, closed by either side.
        /// </summary>
        public long ConnectionsClosed { get; }

        /// <summary>
        /// Connects that failed because the host refuses connections.
        /// </summary>
        public long ConnectionsRefused { get; }

        public int OpenConnections { get; }

        /// <summary>
        /// SDK writes that wait for room in the buffer to the node.
        /// </summary>
        public int BlockedWrites { get; }

        /// <summary>
        /// Reads by the node that ended inside a request frame.
        /// </summary>
        public long PartialReadsByServer { get; }

        /// <summary>
        /// Reads by the SDK that ended inside a reply or notification frame.
        /// </summary>
        public long PartialReadsBySdk { get; }

        public override string ToString() =>
            $"received={RequestsReceived} answered={RequestsAnswered} held={RepliesHeld} pushes={PushesSent} pushesHeld={PushesHeld} " +
            $"opened={ConnectionsOpened} closed={ConnectionsClosed} refused={ConnectionsRefused} open={OpenConnections} " +
            $"blockedWrites={BlockedWrites} selectBucketsFailed={SelectBucketsFailed}";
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
