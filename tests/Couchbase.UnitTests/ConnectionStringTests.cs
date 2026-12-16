using System;
using Xunit;

namespace Couchbase.UnitTests
{
    public class ConnectionStringTests
    {
        [Theory]
        [InlineData("couchbase://,localhost")]
        [InlineData("couchbase://localhost,")]
        [InlineData("couchbase://localhost1,,localhost")]
        [InlineData("couchbase2://localhost,")]
        [InlineData("couchbase2://,localhost")]
        [InlineData("couchbase2//localhost1,,localhost")]
        public void Empty_Host_Throws_ArgumentNullException(string connectionString)
        {
            Assert.Throws<ArgumentNullException>(() => ConnectionString.Parse(connectionString));
        }
        #region IsValidDnsSrv

        [Theory]
        [InlineData("couchbase://localhost", true)]
        [InlineData("couchbases://localhost", true)]
        [InlineData("http://localhost", false)]
        // multiple hosts not allowed
        [InlineData("couchbase://localhost,localhost2", false)]
        [InlineData("couchbases://localhost,localhost2", false)]
        [InlineData("http://localhost,localhost2", false)]
        // specified port not allowed
        [InlineData("couchbase://localhost:10012", false)]
        [InlineData("couchbases://localhost:10012", false)]
        [InlineData("http://localhost:10012", false)]

        //protostellar
        [InlineData("couchbase2://localhost", true)]
        // multiple hosts not allowed
        [InlineData("couchbase2://localhost,localhost2", false)]
        // specified port not allowed
        [InlineData("couchbase2://localhost:10012", false)]
        public void IsValidDnsSrv_IsExpectedResult(string connStr, bool expected)
        {
            var connectionString = ConnectionString.Parse(connStr);

            Assert.Equal(expected, connectionString.IsValidDnsSrv());
        }

        #endregion

        #region ToString

        [Theory]
        [InlineData("couchbase://localhost")]
        [InlineData("couchbase://localhost?param=value")]
        [InlineData("couchbases://localhost")]
        [InlineData("http://localhost")]
        [InlineData("couchbase://localhost,localhost2")]
        [InlineData("couchbases://localhost,localhost2")]
        [InlineData("http://localhost,localhost2")]
        [InlineData("couchbase://localhost:10012")]
        [InlineData("couchbases://localhost:10012")]
        [InlineData("http://localhost:10012")]
        [InlineData("couchbase://username@localhost?param=value")]
        //Protostellar schema
        [InlineData("couchbase2://localhost")]
        [InlineData("couchbase2://localhost?param=value")]
        [InlineData("couchbase2://localhost,localhost2")]
        [InlineData("couchbase2://localhost:10012")]
        [InlineData("couchbase2://username@localhost?param=value")]
        public void ToString_ExpectedResult(string input)
        {
            // Arrange

            var connectionString = ConnectionString.Parse(input);

            // Act

            var result = connectionString.ToString();

            // Assert

            Assert.Equal(input, result);
        }

        #endregion

        #region Parameters
        [Theory]
        [InlineData(NetworkResolution.External)]
        [InlineData(NetworkResolution.Auto)]
        [InlineData(NetworkResolution.Default)]
        public void Test_Parameters(string networkResolution)
        {
            var cstring = "couchbase://localhost?kv_connect_timeout=1000&kv_timeout=1001&kv_durable_timeout=1002" +
                          "&view_timeout=1003&query_timeout=1004&analytics_timeout=1005&search_timeout=1006" +
                          "&management_timeout=1007&enable_tls=true&enable_mutation_tokens=true&tcp_keepalive_time=1000" +
                          "&enable_tcp_keepalives=true&force_ipv4=true&config_poll_interval=1008&config_poll_floor_interval=1000" +
                          "&config_idle_redial_timeout=1009&num_kv_connections=10&max_kv_connections=20&max_http_connections=5"+
                          "&idle_http_connection_timeout=1000&enable_config_polling=true&compression=off&compression_min_size=512" +
                          $"&compression_min_ratio=0.50&network={networkResolution}&bucket=default" +
                          "&app_telemetry_endpoint=ws://localhost:9090/app_telemetry&app_telemetry_backoff=5000" +
                          "&app_telemetry_ping_interval=12300&app_telemetry_ping_timeout=12300&http_connect_timeout=2500";

            var options = new ClusterOptions
            {
                ConnectionString = cstring
            };

            Assert.Equal(TimeSpan.FromMilliseconds(1000), options.KvConnectTimeout);
            Assert.Equal(TimeSpan.FromMilliseconds(1001), options.KvTimeout);
            Assert.Equal(TimeSpan.FromMilliseconds(1002), options.KvDurabilityTimeout);
            Assert.Equal(TimeSpan.FromMilliseconds(1003), options.ViewTimeout);
            Assert.Equal(TimeSpan.FromMilliseconds(1004), options.QueryTimeout);
            Assert.Equal(TimeSpan.FromMilliseconds(1005), options.AnalyticsTimeout);
            Assert.Equal(TimeSpan.FromMilliseconds(1006), options.SearchTimeout);
            Assert.Equal(TimeSpan.FromMilliseconds(1007), options.ManagementTimeout);
            Assert.Equal(true, options.EnableTls);
            Assert.True(options.EnableMutationTokens);
            Assert.Equal(TimeSpan.FromMilliseconds(1000), options.TcpKeepAliveTime);
            Assert.Equal(TimeSpan.FromMilliseconds(1000), options.TcpKeepAliveInterval);
            Assert.True(options.EnableTcpKeepAlives);
            Assert.True(options.ForceIPv4);
            Assert.Equal(TimeSpan.FromMilliseconds(1008), options.ConfigPollInterval);
            Assert.Equal(TimeSpan.FromMilliseconds(1000), options.ConfigPollFloorInterval);
            Assert.Equal(TimeSpan.FromMilliseconds(1009), options.ConfigIdleRedialTimeout);
            Assert.Equal(10, options.NumKvConnections);
            Assert.Equal(20, options.MaxKvConnections);
            Assert.Equal(5, options.MaxHttpConnections);
            Assert.Equal(TimeSpan.FromMilliseconds(2500), options.HttpConnectTimeout);
            Assert.True(options.EnableConfigPolling);
            Assert.False(options.Compression);
            Assert.Equal(512, options.CompressionMinSize);
            Assert.Equal(0.50f, options.CompressionMinRatio);
            Assert.Equal(networkResolution, options.NetworkResolution);
            Assert.Equal(new Uri("ws://localhost:9090/app_telemetry"), options.AppTelemetry.Endpoint);
            Assert.Equal(TimeSpan.FromMilliseconds(5000), options.AppTelemetry.Backoff);
            Assert.Equal(TimeSpan.FromMilliseconds(12300), options.AppTelemetry.PingInterval);
            Assert.Equal(TimeSpan.FromMilliseconds(12300), options.AppTelemetry.PingTimeout);
            Assert.True(options.TryGetRawParameter("bucket", out var bucket));
            Assert.Equal("default", bucket!.ToString());
        }

        [Fact]
        public void Test_HttpConnectTimeout_Default_Without_Parameter()
        {
            var options = new ClusterOptions
            {
                ConnectionString = "couchbase://localhost?kv_connect_timeout=1000"
            };

            Assert.Equal(TimeSpan.FromSeconds(10), options.HttpConnectTimeout);
        }
        #endregion

        #region EnableTls

        [Theory]
        [InlineData("couchbases://localhost")]
        public void Test_Couchbases_Enables_Tls(string cstring)
        {
            var options = new ClusterOptions
            {
                ConnectionString = cstring
            };

            Assert.Equal(true, options.EnableTls);
        }

        #endregion

        #region NullHostsInConnectionString

        [Theory]
        [InlineData("")]
        [InlineData("couchbase://")]
        [InlineData("couchbases://")]
        //Protostellar
        [InlineData("couchbase2://")]
        public void Test_Null_Hosts_in_Connection_String(string cstring)
        {
            Assert.Throws<ArgumentException>(() => ConnectionString.Parse(cstring));
        }

        #endregion
    }
}
