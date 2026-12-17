#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Bootstrapping;
using Couchbase.Core.Logging;
using Couchbase.UnitTests.Utils;
using Couchbase.Utils;
using DnsClient;
using DnsClient.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core.Bootstrapping
{
    // NCBC-4460. RFC 0087 "DNS SRV".
    public class DnsSrvLookupTests
    {
        private const ushort NxDomain = 3;
        private const ushort ServerFailure = 2;

        #region Record name

        [Theory]
        [InlineData("couchbase://cb.example.com", "_couchbase._tcp.cb.example.com")]
        [InlineData("couchbases://cb.example.com", "_couchbases._tcp.cb.example.com")]
        [InlineData("couchbase://_couchbase._tcp.cb.example.com", "_couchbase._tcp.cb.example.com")]
        [InlineData("couchbases://_couchbases._tcp.cb.example.com", "_couchbases._tcp.cb.example.com")]
        [InlineData("couchbases://_couchbase._tcp.cb.example.com", "_couchbase._tcp.cb.example.com")]
        [InlineData("couchbase://_couchbases._tcp.cb.example.com", "_couchbases._tcp.cb.example.com")]
        public void RecordName_AddsThePrefixOnlyWhenTheHostHasNone(string uri, string expected)
        {
            Assert.Equal(expected, DnsSrvLookup.RecordName(new Uri(uri)));
        }

        #endregion

        #region Outcomes from the SDK's resolver

        [Fact]
        public async Task Lookup_Records_IsFound()
        {
            var resolver = Resolver(Response(records: new[] { Srv("node1.example.com.", 11207), Srv("node2.example.com.", 11207) }));

            var result = await resolver.LookupDnsSrvAsync(new Uri("couchbases://cb.example.com"), CancellationToken.None);

            Assert.Equal(DnsSrvOutcome.Found, result!.Outcome);
            Assert.Equal(new[] { "node1.example.com:11207", "node2.example.com:11207" },
                result.Targets.Select(t => t.ToString()));
        }

        [Fact]
        public async Task Lookup_NxDomain_IsNoRecord()
        {
            var resolver = Resolver(Response(responseCode: NxDomain));

            var result = await resolver.LookupDnsSrvAsync(new Uri("couchbase://db.example.com"), CancellationToken.None);

            Assert.Equal(DnsSrvOutcome.NoRecord, result!.Outcome);
            Assert.Equal("NXDOMAIN", result.Detail);
        }

        [Fact]
        public async Task Lookup_NoSrvRecords_IsNoRecord()
        {
            var resolver = Resolver(Response());

            var result = await resolver.LookupDnsSrvAsync(new Uri("couchbase://db.example.com"), CancellationToken.None);

            Assert.Equal(DnsSrvOutcome.NoRecord, result!.Outcome);
        }

        [Fact]
        public async Task Lookup_ServerFailure_IsError()
        {
            var resolver = Resolver(Response(responseCode: ServerFailure, errorMessage: "Server Failure"));

            var result = await resolver.LookupDnsSrvAsync(new Uri("couchbase://db.example.com"), CancellationToken.None);

            Assert.Equal(DnsSrvOutcome.Error, result!.Outcome);
            Assert.Equal("Server Failure", result.Detail);
        }

        [Fact]
        public async Task Lookup_NoNameserverAnswers_IsTimeout()
        {
            var lookupClient = new Mock<ILookupClient>();
            lookupClient
                .Setup(x => x.QueryAsync(It.IsAny<string>(), QueryType.SRV, QueryClass.IN, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new DnsResponseException(DnsResponseCode.ConnectionTimeout, "No connection could be established"));
            var resolver = Resolver(lookupClient);

            var result = await resolver.LookupDnsSrvAsync(new Uri("couchbase://db.example.com"), CancellationToken.None);

            Assert.Equal(DnsSrvOutcome.Timeout, result!.Outcome);
        }

        [Fact]
        public async Task Lookup_Disabled_DoesNoLookup()
        {
            var lookupClient = new Mock<ILookupClient>(MockBehavior.Strict);
            var resolver = Resolver(lookupClient);
            resolver.EnableDnsSrvResolution = false;

            Assert.Null(await resolver.LookupDnsSrvAsync(new Uri("couchbase://db.example.com"), CancellationToken.None));
        }

        [Fact]
        public async Task Lookup_CallerCancels_Throws()
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var lookupClient = new Mock<ILookupClient>();
            lookupClient
                .Setup(x => x.QueryAsync(It.IsAny<string>(), QueryType.SRV, QueryClass.IN, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new OperationCanceledException(cts.Token));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Resolver(lookupClient).LookupDnsSrvAsync(new Uri("couchbase://db.example.com"), cts.Token));
        }

        #endregion

        #region Outcomes from an application's resolver

        [Fact]
        public async Task ApplicationResolver_NoRecords_IsNoRecord()
        {
            var resolver = new Mock<IDnsResolver>();
            resolver.Setup(r => r.GetDnsSrvEntriesAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Enumerable.Empty<HostEndpoint>());

            var result = await DnsSrvLookup.LookupAsync(resolver.Object, new Uri("couchbase://db.example.com"),
                CancellationToken.None);

            Assert.Equal(DnsSrvOutcome.NoRecord, result!.Outcome);
            Assert.Equal("_couchbase._tcp.db.example.com", result.RecordName);
        }

        [Fact]
        public async Task ApplicationResolver_Throws_IsError()
        {
            var resolver = new Mock<IDnsResolver>();
            resolver.Setup(r => r.GetDnsSrvEntriesAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("no nameserver"));

            var result = await DnsSrvLookup.LookupAsync(resolver.Object, new Uri("couchbase://db.example.com"),
                CancellationToken.None);

            Assert.Equal(DnsSrvOutcome.Error, result!.Outcome);
            Assert.Contains("no nameserver", result.Detail);
        }

        [Theory]
        [InlineData(typeof(TimeoutException))]
        [InlineData(typeof(OperationCanceledException))]
        public async Task ApplicationResolver_TimesOut_IsTimeout(Type exception)
        {
            var resolver = new Mock<IDnsResolver>();
            resolver.Setup(r => r.GetDnsSrvEntriesAsync(It.IsAny<Uri>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync((Exception)Activator.CreateInstance(exception)!);

            var result = await DnsSrvLookup.LookupAsync(resolver.Object, new Uri("couchbase://db.example.com"),
                CancellationToken.None);

            Assert.Equal(DnsSrvOutcome.Timeout, result!.Outcome);
        }

        #endregion

        #region Log line

        [Fact]
        public void Log_Found()
        {
            var (level, message) = LogOne("cb.example.com", Found("node1.example.com", "node2.example.com"));

            Assert.Equal(LogLevel.Information, level);
            Assert.Equal("DNS SRV lookup for cb.example.com (_couchbases._tcp.cb.example.com) found 2 records in 12ms: node1.example.com:11207, node2.example.com:11207", message);
        }

        [Fact]
        public void Log_NoRecord_ReadsAsNormalOperation()
        {
            var (level, message) = LogOne("db.example.com",
                Result(DnsSrvOutcome.NoRecord, "_couchbase._tcp.db.example.com", "NXDOMAIN"));

            Assert.Equal(LogLevel.Information, level);
            Assert.Equal("No DNS SRV record for db.example.com (_couchbase._tcp.db.example.com, NO_RECORD: NXDOMAIN, 12ms), so treating it as a regular hostname", message);
        }

        [Fact]
        public void Log_Timeout_ReadsAsNormalOperation()
        {
            var (level, message) = LogOne("db.example.com", Result(DnsSrvOutcome.Timeout, "_couchbases._tcp.db.example.com"));

            Assert.Equal(LogLevel.Information, level);
            Assert.Equal("Treating db.example.com as a regular hostname, as its DNS SRV lookup did not complete in time (_couchbases._tcp.db.example.com, TIMEOUT, 12ms)", message);
        }

        // RFC 0087: an INFO line avoids "failed", "error" and stack traces. The outcome name is the only exception.
        [Theory]
        [InlineData((int)DnsSrvOutcome.NoRecord)]
        [InlineData((int)DnsSrvOutcome.Timeout)]
        [InlineData((int)DnsSrvOutcome.Error)]
        public void Log_WithoutEvidence_IsInfoWithNoErrorWording(int outcomeValue)
        {
            var outcome = (DnsSrvOutcome)outcomeValue;
            var logger = new CapturingLoggerFactory();
            DnsSrvLog.Log(logger.CreateLogger("test"), new Redactor(RedactionLevel.None), "db.example.com",
                Result(outcome, "_couchbase._tcp.db.example.com", "Server Failure"), isReResolution: false,
                currentSeeds: null);

            var entry = Assert.Single(logger.Entries);
            Assert.Equal(LogLevel.Information, entry.Level);
            Assert.DoesNotContain("fail", entry.Message.Replace("Server Failure", ""), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("error", entry.Message.Replace("ERROR", ""), StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Log_CapellaHost_IsAWarningWithTheEvidence()
        {
            var (level, message) = LogOne("cb.abc123.cloud.couchbase.com",
                Result(DnsSrvOutcome.Timeout, "_couchbases._tcp.cb.abc123.cloud.couchbase.com"));

            Assert.Equal(LogLevel.Warning, level);
            Assert.Equal("DNS SRV lookup for cb.abc123.cloud.couchbase.com (_couchbases._tcp.cb.abc123.cloud.couchbase.com): TIMEOUT after 12ms, so treating it as a regular hostname. This is a Capella hostname, which requires DNS SRV, so bootstrap will likely fail. Check DNS resolution from this machine.", message);
        }

        [Fact]
        public void Log_HostIsTheRecordName_IsAWarning()
        {
            var (level, message) = LogOne("_couchbase._tcp.cb.example.com",
                Result(DnsSrvOutcome.NoRecord, "_couchbase._tcp.cb.example.com", "NXDOMAIN"));

            Assert.Equal(LogLevel.Warning, level);
            Assert.Contains("NO_RECORD (NXDOMAIN)", message);
            Assert.Contains("gives the DNS SRV record name", message);
        }

        // The records are used as given, so their ports do not fit the TLS setting.
        [Theory]
        [InlineData("_couchbase._tcp.cb.example.com", true, "TLS is enabled, but the connection string gives the DNS SRV record name _couchbase._tcp.cb.example.com, whose ports are for connections without TLS, so bootstrap will likely fail. Give the hostname without the _couchbase._tcp. or _couchbases._tcp. prefix.")]
        [InlineData("_couchbases._tcp.cb.example.com", false, "TLS is disabled, but the connection string gives the DNS SRV record name _couchbases._tcp.cb.example.com, whose ports are for connections with TLS, so bootstrap will likely fail. Give the hostname without the _couchbase._tcp. or _couchbases._tcp. prefix.")]
        [InlineData("_couchbase._tcp.cb.example.com", false, null)]
        [InlineData("_couchbases._tcp.cb.example.com", true, null)]
        [InlineData("cb.example.com", true, null)]
        public void WarnIfOtherService_OnlyWhenTheRecordDoesNotFitTheTlsSetting(string host, bool usesTls, string? expected)
        {
            var logger = new CapturingLoggerFactory();

            DnsSrvLog.WarnIfOtherService(logger.CreateLogger("test"), new Redactor(RedactionLevel.None), host,
                Found("node1.example.com"), usesTls);

            Assert.Equal(expected is null ? [] : [(LogLevel.Warning, expected)],
                logger.Entries.Select(e => (e.Level, e.Message)));
        }

        // RFC 0087: a couchbases:// scheme is not evidence.
        [Fact]
        public void Log_TlsSchemeAlone_IsNotEvidence()
        {
            var (level, _) = LogOne("db.example.com", Result(DnsSrvOutcome.NoRecord, "_couchbases._tcp.db.example.com"));

            Assert.Equal(LogLevel.Information, level);
        }

        [Fact]
        public void Log_ReResolutionAfterFound_FailsAtWarnAndKeepsTheSeeds()
        {
            var (level, message) = LogOne("cb.example.com",
                Result(DnsSrvOutcome.Error, "_couchbases._tcp.cb.example.com", "Server Failure"),
                isReResolution: true, currentSeeds: Seeds("node1.example.com"));

            Assert.Equal(LogLevel.Warning, level);
            Assert.Equal("DNS SRV re-resolution for cb.example.com (_couchbases._tcp.cb.example.com): ERROR (Server Failure) after 12ms, keeping the current seed nodes. An earlier lookup found records, so DNS SRV is in use.", message);
        }

        [Theory]
        [InlineData(new[] { "node1.example.com" }, "match")]
        [InlineData(new[] { "node4.example.com" }, "differ from")]
        public void Log_ReResolutionFound_ComparesWithTheSeeds(string[] found, string compared)
        {
            var (level, message) = LogOne("cb.example.com", Found(found), isReResolution: true,
                currentSeeds: Seeds("node1.example.com"));

            Assert.Equal(LogLevel.Information, level);
            Assert.StartsWith("DNS SRV re-resolution for cb.example.com (_couchbases._tcp.cb.example.com) found 1 records in 12ms, which " + compared + " the current seed nodes: ", message);
        }

        [Fact]
        public void Log_RedactsTheNamesAsSystemData()
        {
            var logger = new CapturingLoggerFactory();
            DnsSrvLog.Log(logger.CreateLogger("test"), new Redactor(RedactionLevel.Full), "cb.example.com",
                Found("node1.example.com"), isReResolution: false, currentSeeds: null);

            Assert.Equal("DNS SRV lookup for <sd>cb.example.com</sd> (<sd>_couchbases._tcp.cb.example.com</sd>) found 1 records in 12ms: <sd>node1.example.com:11207</sd>",
                Assert.Single(logger.Entries).Message);
        }

        #endregion

        #region Helpers

        private static (LogLevel Level, string Message) LogOne(string host, DnsSrvLookupResult result,
            bool isReResolution = false, IReadOnlyCollection<HostEndpoint>? currentSeeds = null)
        {
            var logger = new CapturingLoggerFactory();
            DnsSrvLog.Log(logger.CreateLogger("test"), new Redactor(RedactionLevel.None), host, result,
                isReResolution, currentSeeds);
            var entry = Assert.Single(logger.Entries);
            return (entry.Level, entry.Message);
        }

        private static DnsSrvLookupResult Result(DnsSrvOutcome outcome, string recordName, string? detail = null) =>
            new(outcome, recordName, Array.Empty<HostEndpoint>(), detail, TimeSpan.FromMilliseconds(12));

        private static DnsSrvLookupResult Found(params string[] hosts) =>
            new(DnsSrvOutcome.Found, "_couchbases._tcp.cb.example.com", Seeds(hosts), null,
                TimeSpan.FromMilliseconds(12));

        private static List<HostEndpoint> Seeds(params string[] hosts) =>
            hosts.Select(h => new HostEndpoint(h, 11207)).ToList();

        private static SrvRecord Srv(string target, ushort port) =>
            new(new ResourceRecordInfo("_couchbases._tcp.cb.example.com.", ResourceRecordType.SRV, QueryClass.IN, 60, 0),
                priority: 0, weight: 0, port, DnsString.Parse(target));

        private static IDnsQueryResponse Response(ushort responseCode = 0, string? errorMessage = null,
            IEnumerable<SrvRecord>? records = null)
        {
            var response = new Mock<IDnsQueryResponse>();
            response.Setup(r => r.HasError).Returns(responseCode != 0);
            response.Setup(r => r.ErrorMessage).Returns(errorMessage ?? string.Empty);
            response.Setup(r => r.Header).Returns(new DnsResponseHeader(1, responseCode, 1, 0, 0, 0));
            response.Setup(r => r.Answers).Returns((records ?? Enumerable.Empty<SrvRecord>()).ToList());
            return response.Object;
        }

        private static DnsClientDnsResolver Resolver(IDnsQueryResponse response)
        {
            var lookupClient = new Mock<ILookupClient>();
            lookupClient
                .Setup(x => x.QueryAsync(It.IsAny<string>(), QueryType.SRV, QueryClass.IN, It.IsAny<CancellationToken>()))
                .ReturnsAsync(response);
            return Resolver(lookupClient);
        }

        private static DnsClientDnsResolver Resolver(Mock<ILookupClient> lookupClient) =>
            new(lookupClient.Object, new Mock<IDotNetDnsClient>().Object, NullLogger<DnsClientDnsResolver>.Instance);

        #endregion
    }
}
