#nullable enable
using System;
using System.Text;
using System.Text.Json;

namespace Couchbase.Core.Configuration.Server
{
    /// <summary>
    /// The parts of a config that RFC 0087 compares, read from the JSON as the server sent it. They are read from the
    /// JSON, not from <see cref="BucketConfig"/>, because the SDK changes a parsed config after it reads it, and
    /// because <see cref="BucketConfig"/> does not keep the fields it does not know (for example a new service).
    /// </summary>
    /// <remarks>
    /// Values that can be large (the node list, the capabilities, the partition map) are kept as a 64-bit hash of
    /// their JSON tokens. A hash collision only hides a change from a log line, and never changes how the SDK
    /// handles a config.
    /// </remarks>
    internal sealed class ConfigFacts
    {
        private const ulong FnvOffset = 14695981039346656037UL;
        private const ulong FnvPrime = 1099511628211UL;

        private ulong _nodes = FnvOffset;
        private ulong _clusterCapabilities;
        private string? _clusterUuid;
        private string? _clusterName;
        private ulong _bucketCapabilities;
        private string? _nodeLocator;
        private string? _bucketType;
        private string? _bucketUuid;
        private bool _hasForwardMap;
        private string? _numReplicas;
        private int _numPartitions;
        private ulong _partitionMap;
        private string? _collectionsManifestUid;

        private ConfigFacts()
        {
        }

        /// <summary>
        /// Reads the facts from the JSON of a config.
        /// </summary>
        /// <exception cref="JsonException">The JSON is not valid.</exception>
        public static ConfigFacts Read(ReadOnlySpan<byte> json)
        {
            var facts = new ConfigFacts();
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                throw new JsonException("A config is not a JSON object.");
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals("nodesExt"))
                {
                    reader.Read();
                    facts.ReadNodes(ref reader);
                }
                else if (reader.ValueTextEquals("clusterCapabilities"))
                {
                    reader.Read();
                    facts._clusterCapabilities = HashValue(ref reader);
                }
                else if (reader.ValueTextEquals("clusterUUID"))
                {
                    reader.Read();
                    facts._clusterUuid = ReadScalar(ref reader);
                }
                else if (reader.ValueTextEquals("clusterName"))
                {
                    reader.Read();
                    facts._clusterName = ReadScalar(ref reader);
                }
                else if (reader.ValueTextEquals("bucketCapabilities"))
                {
                    reader.Read();
                    facts._bucketCapabilities = HashValue(ref reader);
                }
                else if (reader.ValueTextEquals("nodeLocator"))
                {
                    reader.Read();
                    facts._nodeLocator = ReadScalar(ref reader);
                }
                else if (reader.ValueTextEquals("bucketType"))
                {
                    reader.Read();
                    facts._bucketType = ReadScalar(ref reader);
                }
                else if (reader.ValueTextEquals("uuid"))
                {
                    reader.Read();
                    facts._bucketUuid = ReadScalar(ref reader);
                }
                else if (reader.ValueTextEquals("collectionsManifestUid"))
                {
                    reader.Read();
                    facts._collectionsManifestUid = ReadScalar(ref reader);
                }
                else if (reader.ValueTextEquals("vBucketServerMap"))
                {
                    reader.Read();
                    facts.ReadVBucketServerMap(ref reader);
                }
                else
                {
                    reader.Read();
                    reader.Skip();
                }
            }

            return facts;
        }

        /// <summary>
        /// The categories that differ from <paramref name="previous"/>. For a cluster-level config, only the
        /// categories that RFC 0087 gives for both kinds of config are compared.
        /// </summary>
        public ConfigChanges ChangesFrom(ConfigFacts previous, bool isClusterLevel)
        {
            var changes = ConfigChanges.None;
            if (_nodes != previous._nodes) changes |= ConfigChanges.Nodes;
            if (_clusterCapabilities != previous._clusterCapabilities) changes |= ConfigChanges.ClusterCapabilities;
            if (_clusterUuid != previous._clusterUuid || _clusterName != previous._clusterName)
            {
                changes |= ConfigChanges.ClusterIdentity;
            }

            if (isClusterLevel)
            {
                return changes;
            }

            if (_bucketCapabilities != previous._bucketCapabilities) changes |= ConfigChanges.BucketCapabilities;
            if (_nodeLocator != previous._nodeLocator) changes |= ConfigChanges.Locator;
            if (_bucketType != previous._bucketType) changes |= ConfigChanges.BucketType;
            if (_bucketUuid != previous._bucketUuid) changes |= ConfigChanges.BucketUuid;
            if (_hasForwardMap != previous._hasForwardMap) changes |= ConfigChanges.FastForwardMap;
            if (_numReplicas != previous._numReplicas) changes |= ConfigChanges.NumReplicas;
            if (_numPartitions != previous._numPartitions) changes |= ConfigChanges.NumPartitions;
            if (_partitionMap != previous._partitionMap) changes |= ConfigChanges.PartitionMap;
            if (_collectionsManifestUid != previous._collectionsManifestUid)
            {
                changes |= ConfigChanges.CollectionsManifest;
            }

            return changes;
        }

        // NODES compares the host name, services and ports, alternate addresses and server group of each node. It
        // leaves out thisNode, which depends on the node that sent the config, and fields that RFC 0087 does not
        // list, so a new field in a later server does not show as a change.
        private void ReadNodes(ref Utf8JsonReader reader)
        {
            if (reader.TokenType != JsonTokenType.StartArray)
            {
                _nodes = HashValue(ref reader);
                return;
            }

            var hash = FnvOffset;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    hash = Combine(hash, HashValue(ref reader));
                    continue;
                }

                ulong hostname = 0, services = 0, alternateAddresses = 0, serverGroup = 0;
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (reader.ValueTextEquals("hostname"))
                    {
                        reader.Read();
                        hostname = HashValue(ref reader);
                    }
                    else if (reader.ValueTextEquals("services"))
                    {
                        reader.Read();
                        services = HashValue(ref reader);
                    }
                    else if (reader.ValueTextEquals("alternateAddresses"))
                    {
                        reader.Read();
                        alternateAddresses = HashValue(ref reader);
                    }
                    else if (reader.ValueTextEquals("serverGroup"))
                    {
                        reader.Read();
                        serverGroup = HashValue(ref reader);
                    }
                    else
                    {
                        reader.Read();
                        reader.Skip();
                    }
                }

                // Fixed order, so the order of the fields in the JSON does not matter.
                hash = Combine(Combine(Combine(Combine(hash, hostname), services), alternateAddresses), serverGroup);
            }

            _nodes = hash;
        }

        private void ReadVBucketServerMap(ref Utf8JsonReader reader)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                return;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals("numReplicas"))
                {
                    reader.Read();
                    _numReplicas = ReadScalar(ref reader);
                }
                else if (reader.ValueTextEquals("vBucketMap"))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        var hash = FnvOffset;
                        var count = 0;
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            hash = Combine(hash, HashValue(ref reader));
                            count++;
                        }

                        _numPartitions = count;
                        _partitionMap = hash;
                    }
                    else
                    {
                        _partitionMap = HashValue(ref reader);
                    }
                }
                else if (reader.ValueTextEquals("vBucketMapForward"))
                {
                    reader.Read();
                    _hasForwardMap = reader.TokenType != JsonTokenType.Null;
                    reader.Skip();
                }
                else
                {
                    reader.Read();
                    reader.Skip();
                }
            }
        }

        /// <summary>
        /// A string, number or literal as its text, or null for a JSON null. An object or array is skipped and
        /// gives its hash as text, so a change in its shape still counts.
        /// </summary>
        private static string? ReadScalar(ref Utf8JsonReader reader) => reader.TokenType switch
        {
            JsonTokenType.Null => null,
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.StartObject or JsonTokenType.StartArray => HashValue(ref reader).ToString("x16"),
            _ => Encoding.UTF8.GetString(reader.ValueSpan.ToArray()),
        };

        /// <summary>
        /// Hashes the value at the reader, with every token inside it, and leaves the reader on its last token.
        /// </summary>
        private static ulong HashValue(ref Utf8JsonReader reader)
        {
            // A scalar is one token. A container ends at its End token, which is at the depth of its Start token.
            var hash = FnvOffset;
            var depth = reader.CurrentDepth;
            while (true)
            {
                hash = Combine(hash, (ulong)reader.TokenType);
                foreach (var b in reader.ValueSpan)
                {
                    hash = (hash ^ b) * FnvPrime;
                }

                var isStart = reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray;
                if (!isStart && reader.CurrentDepth == depth)
                {
                    return hash;
                }

                if (!reader.Read())
                {
                    throw new JsonException("A config ends inside a value.");
                }
            }
        }

        private static ulong Combine(ulong hash, ulong value)
        {
            for (var i = 0; i < 8; i++)
            {
                hash = (hash ^ (byte)(value >> (i * 8))) * FnvPrime;
            }

            return hash;
        }
    }
}
