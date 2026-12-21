using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Couchbase.Core.Configuration.Server;
using Couchbase.Core.DI;
using Couchbase.Core.IO.Operations;
using Couchbase.Utils;

namespace Couchbase.Core.Sharding
{
    /// <summary>
    /// Provides a means of mapping keys to nodes within a Couchbase Server and a Couchbase Bucket.
    /// </summary>
    internal sealed class VBucketKeyMapper : IKeyMapper
    {
        private readonly short _mask = 1023;
        private readonly IVBucketFactory _vBucketFactory;
        // Indexed by vBucket id, as the ids of a map run from 0 to its length minus 1.
        private readonly IVBucket[] _vBuckets;
        private readonly IVBucket[] _vForwardBuckets;
        private readonly VBucketServerMap _vBucketServerMap;
        private readonly ICollection<HostEndpointWithPort> _endPoints;
        private readonly string _bucketName;
        private readonly ConfigVersion _configVersion;

        //for log redaction
       // private Func<object, string> User = RedactableArgument.UserAction;

        public VBucketKeyMapper(BucketConfig config, VBucketServerMap vBucketServerMap, IVBucketFactory vBucketFactory)
        {
            if (config == null)
            {
                ThrowHelper.ThrowArgumentNullException(nameof(config));
            }
            if (vBucketServerMap == null)
            {
                ThrowHelper.ThrowArgumentNullException(nameof(vBucketServerMap));
            }
            if (vBucketFactory == null)
            {
                ThrowHelper.ThrowArgumentNullException(nameof(vBucketFactory));
            }

            _vBucketFactory = vBucketFactory;

            Rev = config.Rev;
            _configVersion = config.ConfigVersion;
            _vBucketServerMap = vBucketServerMap;
            _endPoints = _vBucketServerMap.EndPoints;
            _bucketName = config.Name;
            _vBuckets = CreateVBuckets(_vBucketServerMap.VBucketMap);
            // A config with no forward map has an empty one, which needs no array of its own.
            _vForwardBuckets = _vBucketServerMap.VBucketMapForward is { Length: > 0 } forwardChains
                ? CreateVBuckets(forwardChains)
                : Array.Empty<IVBucket>();

            // Cache the mask for reuse as an optimization
            _mask = VBucketMapper.GetMask(_vBuckets.Length);
        }

        /// <summary>
        /// Gets the <see cref="IVBucket"/> at the specified index.
        /// </summary>
        /// <value>
        /// The <see cref="IVBucket"/>.
        /// </value>
        /// <param name="index">The index.</param>
        /// <returns></returns>
        /// <exception cref="KeyNotFoundException">The map has no vBucket at the index.</exception>
        public IVBucket this[short index]
        {
            get
            {
                var vBuckets = _vBuckets;
                if ((uint)index >= (uint)vBuckets.Length)
                {
                    ThrowVBucketNotFound(index);
                }

                return vBuckets[index];
            }
        }

        /// <summary>
        /// Maps a given Key to it's node in a Couchbase Cluster.
        /// </summary>
        /// <param name="key"></param>
        /// <returns></returns>
        public IMappedNode MapKey(string key)
        {
            return _vBuckets[GetIndex(key)];
        }

        /// <summary>
        /// Maps a given Key to it's node in a Couchbase Cluster.
        /// </summary>
        /// <param name="key"></param>
        /// <returns></returns>
        public IMappedNode MapKey(byte[] key)
        {
            return _vBuckets[GetIndex(key)];
        }

        public short GetIndex(string key) => VBucketMapper.GetVBucketId(key, _mask);
        public short GetIndex(byte[] key) => VBucketMapper.GetVBucketId(key, _mask);

        /// <summary>
        /// Creates a mapping of VBuckets to nodes from the chains of a vBucket map, active first.
        /// </summary>
        /// <returns>The vBuckets, indexed by vBucket id.</returns>
        IVBucket[] CreateVBuckets(short[][] chains)
        {
            var vBuckets = new IVBucket[chains.Length];

            for (var i = 0; i < chains.Length; i++)
            {
                var chain = chains[i];
                var primary = chain[0];

                var numReplicas = chain.Length - 1;
                short[] replicas;
                if (numReplicas <= 0)
                {
                    replicas = Array.Empty<short>();
                }
                else
                {
                    replicas = new short[numReplicas];
                    chain.AsSpan(1).CopyTo(replicas);
                }

                vBuckets[i] =
                    _vBucketFactory.Create(_endPoints, (short)i, primary, replicas, Rev, _vBucketServerMap, _bucketName, _configVersion);
            }
            return vBuckets;
        }

        internal IVBucket[] GetVBuckets()
        {
            return _vBuckets;
        }

        internal IVBucket[] GetVBucketsForwards()
        {
            return _vForwardBuckets;
        }

        /// <summary>
        /// Gets the forward map vBucket at the index. Returns false when the config has no forward map,
        /// or when the forward map has no vBucket at the index.
        /// </summary>
        internal bool TryGetForwardVBucket(short index, out IVBucket forward)
        {
            var forwards = _vForwardBuckets;
            if ((uint)index < (uint)forwards.Length)
            {
                forward = forwards[index];
                return true;
            }

            forward = null;
            return false;
        }

        [DoesNotReturn]
        private static void ThrowVBucketNotFound(short index) =>
            throw new KeyNotFoundException($"The vBucket map has no vBucket {index}.");

        public ulong Rev { get; set; }

        public override string ToString()
        {
            return _configVersion.ToString();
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
