#nullable enable
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.IO;
using Couchbase.Core.IO.Connections;

namespace Couchbase.Test.Common.Configuration
{
    /// <summary>
    /// The connection setups in flight in <see cref="ConnectionMode.Real"/>. A setup is one connect attempt of an SDK
    /// pool, from the connect to its last step, which is select bucket for a pool with a bucket and initialize otherwise.
    /// </summary>
    /// <remarks>
    /// The SDK code of a setup shows nothing between two network signals, so <see cref="ConfigHarness.SettleAsync"/> reads
    /// this to know that the attempt still runs. The pool puts the KvConnectTimeout deadline of the attempt on the
    /// harness clock, and a settle that returned too early would let the next clock step fire that deadline.
    /// Each begin and end moves the network signal, which restarts the quiet rounds of a settle.
    /// </remarks>
    internal sealed class ConnectionSetups(FakeClusterServer server)
    {
        private readonly ConcurrentDictionary<Setup, bool> _setups = new();
        private readonly ConcurrentDictionary<IConnection, Setup> _byConnection = new();

        /// <summary>
        /// The setups in flight, held ones included.
        /// </summary>
        public int Count => _setups.Count;

        /// <summary>
        /// The setups in flight that the server does not hold.
        /// </summary>
        public IReadOnlyList<Setup> Running() => _setups.Keys.Where(s => !s.IsHeld).ToList();

        public bool AnyRunning => _setups.Keys.Any(s => !s.IsHeld);

        public Setup Begin(HostEndpointWithPort endPoint)
        {
            var setup = new Setup(endPoint);
            _setups.TryAdd(setup, true);
            server.Moved();
            return setup;
        }

        /// <summary>
        /// Links the connection that the connect returned to its setup, so the initializer steps can end it.
        /// </summary>
        public void Connected(Setup setup, FakeClusterServer.ClientStream stream, IConnection connection)
        {
            setup.Session = stream.Session;
            _byConnection[connection] = setup;
        }

        public void End(Setup setup)
        {
            if (_setups.TryRemove(setup, out _)) server.Moved();
        }

        public void End(IConnection connection)
        {
            if (_byConnection.TryRemove(connection, out var setup)) End(setup);
        }

        /// <summary>
        /// Wraps the initializer of a pool, so the last step of each attempt ends its setup.
        /// </summary>
        public IConnectionInitializer Track(IConnectionInitializer initializer, string? bucketName) =>
            new TrackingInitializer(this, initializer, bucketName);

        internal sealed class Setup(HostEndpointWithPort endPoint)
        {
            public volatile FakeClusterServer.StreamSession? Session;

            /// <summary>
            /// A setup with no session yet, or on a closed one, runs SDK code.
            /// </summary>
            public bool IsHeld => Session?.HoldsClient ?? false;

            public override string ToString() => Session?.ToString() ?? $"{endPoint} connecting";
        }

        private sealed class TrackingInitializer(ConnectionSetups setups, IConnectionInitializer inner, string? bucketName)
            : IConnectionInitializer
        {
            public HostEndpointWithPort EndPoint => inner.EndPoint;

            public async Task InitializeConnectionAsync(IConnection connection, KvConnectAttempt? connectAttempt,
                CancellationToken cancellationToken = default)
            {
                try
                {
                    await inner.InitializeConnectionAsync(connection, connectAttempt, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    setups.End(connection);
                    throw;
                }

                // A pool with a bucket selects it next, so the select ends the setup.
                if (bucketName is null) setups.End(connection);
            }

            public async Task SelectBucketAsync(IConnection connection, string name, CancellationToken cancellationToken = default)
            {
                try
                {
                    await inner.SelectBucketAsync(connection, name, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    setups.End(connection);
                }
            }
        }
    }
}
