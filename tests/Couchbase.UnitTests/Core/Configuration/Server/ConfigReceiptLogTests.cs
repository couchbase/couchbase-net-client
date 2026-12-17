#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.Logging;
using Couchbase.Core;
using Couchbase.UnitTests.Helpers;
using Couchbase.UnitTests.Utils;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Couchbase.UnitTests.Core.Configuration.Server
{
    // NCBC-4459. RFC 0087 "Topology changes" and "Ignored configs".
    public class ConfigReceiptLogTests
    {
        // Only a deadlock reaches this limit.
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

        private const string Bucket = "travel-sample";
        private static readonly ConfigSource Poll =
            new(new HostEndpointWithPort("10.0.0.12", 11210), ConfigSourceKind.KvFetch);
        private static readonly ConfigSource Push =
            new(new HostEndpointWithPort("10.0.0.13", 11210), ConfigSourceKind.NotMyVBucket);

        private readonly ListLogger<ConfigReceiptLog> _logger = new();

        #region Categories

        [Fact]
        public void SameJson_HasNoChange()
        {
            Assert.Equal(ConfigChanges.None, Changes(BucketJson(), BucketJson()));
        }

        // thisNode depends on the node that sent the config, so two nodes send the same config with different values.
        [Fact]
        public void ThisNodeDiffers_HasNoChange()
        {
            var other = BucketJson();
            other["nodesExt"]![0]!["thisNode"] = false;
            other["nodesExt"]![1]!["thisNode"] = true;

            Assert.Equal(ConfigChanges.None, Changes(BucketJson(), other));
        }

        [Theory]
        [InlineData("hostname")]
        [InlineData("port")]
        [InlineData("newService")]
        [InlineData("alternateAddress")]
        [InlineData("serverGroup")]
        [InlineData("nodeAdded")]
        public void NodeChange_IsNodes(string change)
        {
            var next = BucketJson();
            var node = next["nodesExt"]![1]!;
            switch (change)
            {
                case "hostname": node["hostname"] = "10.0.0.99"; break;
                case "port": node["services"]!["kv"] = 11299; break;
                case "newService": node["services"]!["backupAPI"] = 8097; break;
                case "alternateAddress": node["alternateAddresses"]!["external"]!["hostname"] = "203.0.113.9"; break;
                case "serverGroup": node["serverGroup"] = "Group 2"; break;
                case "nodeAdded": next["nodesExt"]!.AsArray().Add(Node("10.0.0.14", thisNode: false)); break;
            }

            Assert.Equal(ConfigChanges.Nodes, Changes(BucketJson(), next));
        }

        // RFC 0087: a field that a later server adds must not show as a change.
        [Fact]
        public void UnknownFields_HaveNoChange()
        {
            var next = BucketJson();
            next["nodesExt"]![0]!["nodeUUID"] = "4a3b2c1d";
            next["nodesExt"]![0]!["appTelemetryPath"] = "/_appTelemetry";
            next["someFutureField"] = new JsonObject { ["a"] = 1 };
            next["vBucketServerMap"]!["someFutureField"] = 2;

            Assert.Equal(ConfigChanges.None, Changes(BucketJson(), next));
        }

        [Fact]
        public void FieldOrderInANode_HasNoChange()
        {
            var reordered = BucketJson();
            var node = reordered["nodesExt"]![0]!.AsObject();
            var services = node["services"]!.DeepClone();
            node.Remove("services");
            node["services"] = services;

            Assert.Equal(ConfigChanges.None, Changes(BucketJson(), reordered));
        }

        [Theory]
        [InlineData("clusterCapabilities", (int)(ConfigChanges.ClusterCapabilities))]
        [InlineData("clusterUUID", (int)(ConfigChanges.ClusterIdentity))]
        [InlineData("clusterName", (int)(ConfigChanges.ClusterIdentity))]
        [InlineData("bucketCapabilities", (int)(ConfigChanges.BucketCapabilities))]
        [InlineData("nodeLocator", (int)(ConfigChanges.Locator))]
        [InlineData("bucketType", (int)(ConfigChanges.BucketType))]
        [InlineData("uuid", (int)(ConfigChanges.BucketUuid))]
        [InlineData("collectionsManifestUid", (int)(ConfigChanges.CollectionsManifest))]
        [InlineData("numReplicas", (int)(ConfigChanges.NumReplicas))]
        [InlineData("partitionMap", (int)(ConfigChanges.PartitionMap))]
        [InlineData("numPartitions", (int)(ConfigChanges.NumPartitions | ConfigChanges.PartitionMap))]
        [InlineData("forwardMapAdded", (int)(ConfigChanges.FastForwardMap))]
        public void FieldChange_IsItsCategory(string field, int expected)
        {
            var next = BucketJson();
            var map = next["vBucketServerMap"]!;
            switch (field)
            {
                case "clusterCapabilities": next["clusterCapabilities"]!["n1ql"]!.AsArray().Add("newCap"); break;
                case "bucketCapabilities": next["bucketCapabilities"]!.AsArray().Add("newCap"); break;
                case "numReplicas": map["numReplicas"] = 2; break;
                case "partitionMap": map["vBucketMap"]![0] = new JsonArray(1, 0); break;
                case "numPartitions": map["vBucketMap"]!.AsArray().Add(new JsonArray(0, 1)); break;
                case "forwardMapAdded": map["vBucketMapForward"] = VBucketMap(); break;
                default: next[field] = "changed"; break;
            }

            Assert.Equal((ConfigChanges)expected, Changes(BucketJson(), next));
        }

        // RFC 0087 gives NODES, CLUSTER_CAPABILITIES and CLUSTER_IDENTITY for a cluster-level config, and the other
        // categories for bucket configs only.
        [Fact]
        public void ClusterLevel_ComparesOnlyTheClusterCategories()
        {
            var next = BucketJson();
            next["uuid"] = "changed";
            next["vBucketServerMap"]!["numReplicas"] = 2;
            next["clusterName"] = "changed";

            Assert.Equal(ConfigChanges.ClusterIdentity, Changes(BucketJson(), next, isClusterLevel: true));
        }

        [Theory]
        [InlineData((int)(ConfigChanges.None), false)]
        [InlineData((int)(ConfigChanges.PartitionMap), false)]
        [InlineData((int)(ConfigChanges.CollectionsManifest), false)]
        [InlineData((int)(ConfigChanges.PartitionMap | ConfigChanges.CollectionsManifest), false)]
        [InlineData((int)(ConfigChanges.FastForwardMap | ConfigChanges.PartitionMap), true)]
        [InlineData((int)(ConfigChanges.Nodes), true)]
        public void IsMeaningful_FollowsTheRfcTable(int changes, bool expected)
        {
            Assert.Equal(expected, ((ConfigChanges)changes).IsMeaningful());
        }

        [Fact]
        public void CategoryList_UsesTheRfcNamesInTheRfcOrder()
        {
            var changes = ConfigChanges.PartitionMap | ConfigChanges.Nodes | ConfigChanges.FastForwardMap;

            Assert.Equal("NODES, FAST_FORWARD_MAP, PARTITION_MAP", changes.ToCategoryList());
        }

        #endregion

        #region Log lines

        [Fact]
        public void FirstBucketConfig_IsInfoWithTheRawJsonAndTheSource()
        {
            var json = BucketJson(rev: 4513).ToJsonString();

            Log().Received(Parse(json), Bytes(json), Poll);

            var entry = Assert.Single(_logger.Entries);
            Assert.Equal(LogLevel.Information, entry.Level);
            Assert.Equal(
                $"Saw config for bucket [{Bucket}] for the first time, at revision 1.4513, from 10.0.0.12:11210 (KV fetch): {json}",
                entry.Message);
        }

        [Fact]
        public void FirstClusterConfig_IsInfo()
        {
            var json = ClusterJson(rev: 4512).ToJsonString();

            Log().Received(Parse(json), Bytes(json), Poll);

            var entry = Assert.Single(_logger.Entries);
            Assert.Equal(LogLevel.Information, entry.Level);
            Assert.Equal(
                $"Saw cluster-level config for the first time, at revision 1.4512, from 10.0.0.12:11210 (KV fetch): {json}",
                entry.Message);
        }

        // The cluster-level config and each bucket config have their own latest config and their own first line.
        [Fact]
        public void EachConfigName_HasItsOwnFirstLine()
        {
            var log = Log();
            Receive(log, ClusterJson(rev: 10), Poll);
            Receive(log, BucketJson(rev: 11), Poll);
            Receive(log, BucketJson(rev: 11, name: "other"), Poll);

            Assert.Equal(3, _logger.Entries.Count(e => e.Message.StartsWith("Saw ")));
        }

        // The type of the config tells the cluster from a bucket, so a bucket can have the old name of the cluster.
        [Fact]
        public void BucketNamedCluster_IsLoggedAsABucketApartFromTheClusterConfig()
        {
            var log = Log();

            Receive(log, ClusterJson(4600), Poll);
            Receive(log, BucketJson(rev: 4513, name: "CLUSTER"), Poll);

            Assert.Collection(_logger.Entries,
                e => Assert.StartsWith("Saw cluster-level config for the first time, at revision 1.4600", e.Message),
                e => Assert.StartsWith("Saw config for bucket [CLUSTER] for the first time, at revision 1.4513", e.Message));
        }

        [Fact]
        public void SameRevision_IsNotLogged()
        {
            var log = Log();
            Receive(log, BucketJson(rev: 4520), Poll);
            _logger.Clear();

            Receive(log, BucketJson(rev: 4520), Push);

            Assert.Empty(_logger.Entries);
        }

        [Fact]
        public void OlderRevision_IsDebugWithBothRevisionsAndTheNode()
        {
            var log = Log();
            Receive(log, BucketJson(rev: 4520), Poll);
            _logger.Clear();

            Receive(log, BucketJson(rev: 4519), Push);

            var entry = Assert.Single(_logger.Entries);
            Assert.Equal(LogLevel.Debug, entry.Level);
            Assert.Equal(
                $"Ignored config for bucket [{Bucket}] from 10.0.0.13:11210 (not-my-vbucket): revision 1.4519 is older than current 1.4520",
                entry.Message);
        }

        // An older config does not replace the latest, so the next config is compared with the latest.
        [Fact]
        public void OlderRevision_DoesNotReplaceTheLatest()
        {
            var log = Log();
            Receive(log, BucketJson(rev: 4520), Poll);
            var older = BucketJson(rev: 4519);
            older["uuid"] = "older";
            Receive(log, older, Push);
            _logger.Clear();

            Receive(log, BucketJson(rev: 4521), Poll);

            var entry = Assert.Single(_logger.Entries);
            Assert.Contains("(revision 1.4520 -> 1.4521) []", entry.Message);
        }

        // A higher epoch is newer, whatever the revision.
        [Fact]
        public void HigherEpoch_IsNewer()
        {
            var log = Log();
            Receive(log, BucketJson(rev: 4520, epoch: 1), Poll);
            _logger.Clear();

            Receive(log, BucketJson(rev: 3, epoch: 2), Poll);

            Assert.Contains("(revision 1.4520 -> 2.3)", Assert.Single(_logger.Entries).Message);
        }

        [Fact]
        public void MeaningfulChange_IsInfoWithTheCategoriesAndTheRawJson()
        {
            var log = Log();
            Receive(log, BucketJson(rev: 4513), Poll);
            _logger.Clear();
            var next = BucketJson(rev: 4520);
            next["nodesExt"]!.AsArray().Add(Node("10.0.0.14", thisNode: false));
            next["vBucketServerMap"]!["vBucketMapForward"] = VBucketMap();
            var json = next.ToJsonString();

            log.Received(Parse(json), Bytes(json), Push);

            var entry = Assert.Single(_logger.Entries);
            Assert.Equal(LogLevel.Information, entry.Level);
            Assert.Equal(
                $"Change to config for bucket [{Bucket}] (revision 1.4513 -> 1.4520) [NODES, FAST_FORWARD_MAP] from 10.0.0.13:11210 (not-my-vbucket): {json}",
                entry.Message);
        }

        [Fact]
        public void ClusterLevelChange_IsInfo()
        {
            var log = Log();
            Receive(log, ClusterJson(rev: 4600), Poll);
            _logger.Clear();
            var next = ClusterJson(rev: 4601);
            next["clusterCapabilities"]!["n1ql"]!.AsArray().Add("newCap");

            Receive(log, next, Poll);

            var entry = Assert.Single(_logger.Entries);
            Assert.Equal(LogLevel.Information, entry.Level);
            Assert.StartsWith(
                "Change to cluster-level config (revision 1.4600 -> 1.4601) [CLUSTER_CAPABILITIES] from 10.0.0.12:11210 (KV fetch): {",
                entry.Message);
        }

        [Fact]
        public void PartitionMapOnly_IsDebug()
        {
            var log = Log();
            Receive(log, BucketJson(rev: 4520), Poll);
            _logger.Clear();
            var next = BucketJson(rev: 4521);
            next["vBucketServerMap"]!["vBucketMap"]![0] = new JsonArray(1, 0);

            Receive(log, next, Push);

            var entry = Assert.Single(_logger.Entries);
            Assert.Equal(LogLevel.Debug, entry.Level);
            Assert.Contains("(revision 1.4520 -> 1.4521) [PARTITION_MAP]", entry.Message);
        }

        // RFC 0087: a new config with no change in any category is not meaningful.
        [Fact]
        public void NoCategoryChanged_IsDebug()
        {
            var log = Log();
            Receive(log, BucketJson(rev: 4520), Poll);
            _logger.Clear();

            Receive(log, BucketJson(rev: 4521), Poll);

            var entry = Assert.Single(_logger.Entries);
            Assert.Equal(LogLevel.Debug, entry.Level);
            Assert.Contains("(revision 1.4520 -> 1.4521) []", entry.Message);
        }

        // At the default level, a change that is not meaningful gives no line. It still becomes the latest config.
        [Fact]
        public void NotMeaningful_DebugDisabled_LogsNothingAndStillRecordsTheConfig()
        {
            _logger.MinimumLevel = LogLevel.Information;
            var log = Log();
            Receive(log, BucketJson(rev: 4520), Poll);
            _logger.Clear();

            var partitions = BucketJson(rev: 4521);
            partitions["vBucketServerMap"]!["vBucketMap"]![0] = new JsonArray(1, 0);
            Receive(log, partitions, Push);
            Assert.Empty(_logger.Entries);

            // Compared with 4521, not 4520: only the uuid changed.
            var next = BucketJson(rev: 4522);
            next["vBucketServerMap"]!["vBucketMap"]![0] = new JsonArray(1, 0);
            next["uuid"] = "recreated";
            Receive(log, next, Poll);

            Assert.Contains("(revision 1.4521 -> 1.4522) [BUCKET_UUID]", Assert.Single(_logger.Entries).Message);
        }

        [Fact]
        public void Unparseable_IsWarnWithTheNodeTheErrorAndTheFirst4KB()
        {
            var text = "{\"rev\":4521," + new string('x', 5000);

            Log().Unparseable(Bucket, Bytes(text), Push, new FormatException("Unexpected end of JSON input"));

            var entry = Assert.Single(_logger.Entries);
            Assert.Equal(LogLevel.Warning, entry.Level);
            var prefix =
                $"Ignored config for bucket [{Bucket}] from 10.0.0.13:11210 (not-my-vbucket), as it could not be parsed (Unexpected end of JSON input): ";
            Assert.StartsWith(prefix, entry.Message);
            Assert.Equal(text.Substring(0, ConfigReceiptLog.UnparseableTextLimit), entry.Message.Substring(prefix.Length));
        }

        [Fact]
        public void Unparseable_NoBucket_GivesTheClusterForm()
        {
            Log().Unparseable(null, Bytes("{"), Poll, new FormatException("bad"));

            Assert.Equal("Ignored config from 10.0.0.12:11210 (KV fetch), as it could not be parsed (bad): {",
                Assert.Single(_logger.Entries).Message);
        }

        [Fact]
        public void Redaction_TagsTheBucketTheNodeAndTheConfig()
        {
            var json = BucketJson(rev: 4513).ToJsonString();

            new ConfigReceiptLog(_logger, new Redactor(RedactionLevel.Full)).Received(Parse(json), Bytes(json), Poll);

            Assert.Equal(
                $"Saw config for bucket [<md>{Bucket}</md>] for the first time, at revision 1.4513, from <sd>10.0.0.12:11210</sd> (KV fetch): <sd>{json}</sd>",
                Assert.Single(_logger.Entries).Message);
        }

        // RFC 0087: logging a config must never fail or affect how the SDK handles it.
        [Fact]
        public void LoggerThrows_NothingReachesTheCaller()
        {
            _logger.Throws = true;
            var log = Log();
            var json = BucketJson(rev: 4513).ToJsonString();

            log.Received(Parse(json), Bytes(json), Poll);
            log.Unparseable(Bucket, Bytes("{"), Poll, new FormatException("bad"));
        }

        // A config field of a new shape could make every facts read throw. The first failure is logged at DEBUG, so
        // that the missing config lines show, and later ones are not, so that the log is not filled.
        [Fact]
        public void FactsCannotBeRead_NothingReachesTheCallerAndTheFirstFailureIsDebug()
        {
            var log = Log();

            log.Received(Parse(BucketJson(rev: 4513).ToJsonString()), Bytes("not json"), Poll);
            log.Received(Parse(BucketJson(rev: 4514).ToJsonString()), Bytes("not json"), Poll);

            var entry = Assert.Single(_logger.Entries);
            Assert.Equal(LogLevel.Debug, entry.Level);
            Assert.StartsWith("The config log failed", entry.Message);
            Assert.NotNull(entry.Exception);
        }

        [Fact]
        public void FactsCannotBeRead_DebugDisabled_LogsNothing()
        {
            _logger.MinimumLevel = LogLevel.Information;

            Log().Received(Parse(BucketJson(rev: 4513).ToJsonString()), Bytes("not json"), Poll);

            Assert.Empty(_logger.Entries);
        }

        // With INFO and DEBUG off no line can be logged, so the log does not keep the config.
        [Fact]
        public void InfoAndDebugDisabled_KeepsNothing()
        {
            _logger.MinimumLevel = LogLevel.Warning;
            var log = Log();

            // A valid config: if the log kept it, 4513 would be an older one below.
            Receive(log, BucketJson(rev: 4520), Poll);
            _logger.MinimumLevel = LogLevel.Trace;
            Receive(log, BucketJson(rev: 4513), Poll);

            Assert.StartsWith($"Saw config for bucket [{Bucket}] for the first time, at revision 1.4513",
                Assert.Single(_logger.Entries).Message);
        }

        // Every node pushes the same config at the same time, so the SDK receives it on many threads at once.
        [Fact]
        public void SameConfigOnManyThreads_IsLoggedOnce()
        {
            var log = Log();
            var json = BucketJson(rev: 4513).ToJsonString();
            var config = Parse(json);
            var bytes = Bytes(json);

            using var start = new Barrier(8);
            var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() =>
            {
                start.SignalAndWait();
                log.Received(config, bytes, Poll);
            }) { IsBackground = true }).ToList();
            threads.ForEach(t => t.Start());
            Assert.All(threads, t => Assert.True(t.Join(Deadline)));

            Assert.Single(_logger.Entries);
        }

        // Only the thread that stores a newer config logs it, so many threads give one change line.
        [Fact]
        public void NewerConfigOnManyThreads_IsLoggedOnce()
        {
            var log = Log();
            Receive(log, BucketJson(rev: 4513), Poll);
            _logger.Clear();
            var next = BucketJson(rev: 4520);
            next["uuid"] = "recreated";
            var json = next.ToJsonString();
            var config = Parse(json);
            var bytes = Bytes(json);

            using var start = new Barrier(8);
            var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() =>
            {
                start.SignalAndWait();
                log.Received(config, bytes, Push);
            }) { IsBackground = true }).ToList();
            threads.ForEach(t => t.Start());
            Assert.All(threads, t => Assert.True(t.Join(Deadline)));

            Assert.Contains("(revision 1.4513 -> 1.4520) [BUCKET_UUID]", Assert.Single(_logger.Entries).Message);
        }

        [Fact]
        public void Forget_NextConfigIsTheFirstEvenIfOlder()
        {
            var log = Log();
            Receive(log, BucketJson(rev: 4520), Poll);
            _logger.Clear();

            log.Forget();
            Receive(log, BucketJson(rev: 3), Poll);

            Assert.StartsWith($"Saw config for bucket [{Bucket}] for the first time, at revision 1.3",
                Assert.Single(_logger.Entries).Message);
        }

        #endregion

        #region Helpers

        private ConfigReceiptLog Log() => new(_logger, TestRedactor.None);

        private static void Receive(ConfigReceiptLog log, JsonNode json, ConfigSource source)
        {
            var text = json.ToJsonString();
            log.Received(Parse(text), Bytes(text), source);
        }

        private static ConfigChanges Changes(JsonNode previous, JsonNode next, bool isClusterLevel = false) =>
            ConfigFacts.Read(Bytes(next.ToJsonString()))
                .ChangesFrom(ConfigFacts.Read(Bytes(previous.ToJsonString())), isClusterLevel);

        // A config with a bucket name is a bucket config, as each source knows which kind it asked for.
        private static ConfigBase Parse(string json) =>
            JsonNode.Parse(json)!["name"] is null
                ? JsonSerializer.Deserialize(json, InternalSerializationContext.Default.ClusterConfig)!
                : JsonSerializer.Deserialize(json, InternalSerializationContext.Default.BucketConfig)!;

        private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

        private static JsonNode BucketJson(ulong rev = 4513, ulong epoch = 1, string name = Bucket) => new JsonObject
        {
            ["rev"] = rev,
            ["revEpoch"] = epoch,
            ["name"] = name,
            ["bucketType"] = "membase",
            ["uuid"] = "6f0b1d2e3c4a5b6c",
            ["nodeLocator"] = "vbucket",
            ["collectionsManifestUid"] = "a",
            ["clusterUUID"] = "c0ffee",
            ["clusterName"] = "prod",
            ["bucketCapabilitiesVer"] = "",
            ["bucketCapabilities"] = new JsonArray("collections", "durableWrite", "tombstonedUserXAttrs"),
            ["clusterCapabilitiesVer"] = new JsonArray(1, 0),
            ["clusterCapabilities"] = new JsonObject { ["n1ql"] = new JsonArray("enhancedPreparedStatements") },
            ["nodesExt"] = new JsonArray(Node("10.0.0.12", thisNode: true), Node("10.0.0.13", thisNode: false)),
            ["vBucketServerMap"] = new JsonObject
            {
                ["hashAlgorithm"] = "CRC",
                ["numReplicas"] = 1,
                ["serverList"] = new JsonArray("10.0.0.12:11210", "10.0.0.13:11210"),
                ["vBucketMap"] = VBucketMap(),
            },
        };

        private static JsonNode ClusterJson(ulong rev) => new JsonObject
        {
            ["rev"] = rev,
            ["revEpoch"] = 1,
            ["clusterUUID"] = "c0ffee",
            ["clusterName"] = "prod",
            ["clusterCapabilitiesVer"] = new JsonArray(1, 0),
            ["clusterCapabilities"] = new JsonObject { ["n1ql"] = new JsonArray("enhancedPreparedStatements") },
            ["nodesExt"] = new JsonArray(Node("10.0.0.12", thisNode: true), Node("10.0.0.13", thisNode: false)),
        };

        private static JsonNode Node(string hostname, bool thisNode) => new JsonObject
        {
            ["services"] = new JsonObject { ["mgmt"] = 8091, ["kv"] = 11210, ["kvSSL"] = 11207, ["n1ql"] = 8093 },
            ["thisNode"] = thisNode,
            ["hostname"] = hostname,
            ["serverGroup"] = "Group 1",
            ["alternateAddresses"] = new JsonObject
            {
                ["external"] = new JsonObject { ["hostname"] = "198.51.100.1", ["ports"] = new JsonObject { ["kv"] = 31210 } },
            },
        };

        private static JsonArray VBucketMap() =>
            new(new JsonArray(0, 1), new JsonArray(1, 0), new JsonArray(0, 1), new JsonArray(1, 0));

        #endregion
    }
}
