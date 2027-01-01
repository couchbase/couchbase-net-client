#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using Couchbase.Core;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.Diagnostics.Metrics;
using Couchbase.Core.Logging;
using Xunit;

namespace Couchbase.UnitTests
{
    /// <summary>
    /// NCBC-4332 (CBSE-23842): one <see cref="ClusterOptions"/> instance can be used for more than one cluster,
    /// e.g. to retry <see cref="Cluster.ConnectAsync(ClusterOptions)"/> after it failed. Each cluster gets its own
    /// SDK-created services. No server is needed: these constructors do not open sockets.
    /// </summary>
    public class ClusterOptionsReuseTests
    {
        private static ClusterOptions CreateOptions() =>
            new ClusterOptions()
                .WithConnectionString("couchbase://localhost")
                .WithPasswordAuthentication("user", "password");

        [Fact]
        public void ClusterContext_ReusedOptions_GetsItsOwnConfigHandler()
        {
            var options = CreateOptions();

            var context1 = new ClusterContext(new CancellationTokenSource(), options);
            var handler1 = context1.ServiceProvider.GetRequiredService<IConfigHandler>();
            context1.Dispose();

            var context2 = new ClusterContext(new CancellationTokenSource(), options);
            var handler2 = context2.ServiceProvider.GetRequiredService<IConfigHandler>();

            Assert.NotSame(handler1, handler2);
            var ex = Record.Exception(() => context2.Start());
            Assert.Null(ex);

            context2.Dispose();
        }

        [Fact]
        public void ClusterContext_ReusedOptions_GetsItsOwnClusterNodeFactory()
        {
            var options = CreateOptions();

            var context1 = new ClusterContext(new CancellationTokenSource(), options);
            var factory1 = context1.ServiceProvider.GetRequiredService<IClusterNodeFactory>();
            context1.Dispose();

            var context2 = new ClusterContext(new CancellationTokenSource(), options);
            var factory2 = context2.ServiceProvider.GetRequiredService<IClusterNodeFactory>();

            Assert.NotSame(factory1, factory2);

            context2.Dispose();
        }

        [Fact]
        public void Cluster_ReusedOptionsAfterDispose_CanBeConstructedAgain()
        {
            var options = CreateOptions();

            // Cluster.ConnectAsync disposes the cluster when bootstrap throws.
            new Cluster(options).Dispose();

            Cluster? second = null;
            var ex = Record.Exception(() => second = new Cluster(options));
            Assert.Null(ex);

            second?.Dispose();
        }

        [Fact]
        public void Cluster_TwoLiveClustersFromOneOptions_BothStart()
        {
            var options = CreateOptions();

            using var first = new Cluster(options);
            Cluster? second = null;
            var ex = Record.Exception(() => second = new Cluster(options));
            Assert.Null(ex);

            second?.Dispose();
        }

        [Fact]
        public void BuildServiceProvider_RegisteredInstance_IsShared()
        {
            var registered = new RegisteredService();
            var options = CreateOptions().AddClusterService<IRegisteredService, RegisteredService>(registered);

            var provider1 = options.BuildServiceProvider();
            var provider2 = options.BuildServiceProvider();

            Assert.Same(registered, provider1.GetRequiredService<IRegisteredService>());
            Assert.Same(registered, provider2.GetRequiredService<IRegisteredService>());
        }

        [Fact]
        public void BuildServiceProvider_DefaultLoggingMeter_IsNotShared()
        {
            var options = CreateOptions().WithLoggingMeterOptions(o => o.Enabled(true));

            var meter1 = options.BuildServiceProvider().GetRequiredService<IMeter>();
            var meter2 = options.BuildServiceProvider().GetRequiredService<IMeter>();

            Assert.IsType<LoggingMeter>(meter1);
            Assert.IsType<LoggingMeter>(meter2);
            Assert.NotSame(meter1, meter2);
        }

        [Fact]
        public void BuildServiceProvider_FactoryRegisteredUnderTwoTypes_StillGivesOneInstance()
        {
            var provider = CreateOptions().BuildServiceProvider();

            Assert.Same(provider.GetRequiredService<Redactor>(), provider.GetRequiredService<IRedactor>());
        }

        [Fact]
        public void BuildServiceProvider_TransientService_ResolvesFromItsOwnProvider()
        {
            var options = CreateOptions().AddTransientService<TransientService, TransientService>();

            var provider1 = options.BuildServiceProvider();
            var provider2 = options.BuildServiceProvider();

            // Before NCBC-4332 the shared transient factory was bound to the last provider built.
            Assert.Same(provider1, provider1.GetRequiredService<TransientService>().ServiceProvider);
            Assert.Same(provider2, provider2.GetRequiredService<TransientService>().ServiceProvider);
        }

        [Fact]
        public void ClusterContext_RegisteredMeterInstance_IsNotDisposedWithTheCluster()
        {
            // Cluster.ConnectAsync disposes the cluster when the connect fails; a retry with the same options
            // must still get a working meter.
            var meter = new DisposableMeter();
            var options = CreateOptions().AddClusterService<IMeter, DisposableMeter>(meter);

            new ClusterContext(new CancellationTokenSource(), options).Dispose();

            Assert.False(meter.IsDisposed);

            var context2 = new ClusterContext(new CancellationTokenSource(), options);
            Assert.Same(meter, context2.ServiceProvider.GetRequiredService<IMeter>());
            context2.Dispose();

            Assert.False(meter.IsDisposed);
        }

        [Fact]
        public void ClusterContext_MeterRegisteredByType_IsDisposedWithTheCluster()
        {
            // The provider creates this meter, so the cluster owns it.
            var options = CreateOptions().AddClusterService<IMeter, DisposableMeter>();

            var context = new ClusterContext(new CancellationTokenSource(), options);
            var meter = Assert.IsType<DisposableMeter>(context.ServiceProvider.GetRequiredService<IMeter>());
            context.Dispose();

            Assert.True(meter.IsDisposed);
        }

        public interface IRegisteredService
        {
        }

        public sealed class RegisteredService : IRegisteredService
        {
        }

        public sealed class DisposableMeter : IMeter
        {
            public bool IsDisposed { get; private set; }

            public IValueRecorder ValueRecorder(string name, IDictionary<string, string>? tags = null) =>
                NoopMeter.Instance.ValueRecorder(name, tags);

            public void Dispose() => IsDisposed = true;
        }

        public sealed class TransientService
        {
            public TransientService(IServiceProvider serviceProvider) => ServiceProvider = serviceProvider;

            public IServiceProvider ServiceProvider { get; }
        }
    }
}
