using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Couchbase.Utils;

namespace Couchbase.Core.Configuration.Server
{
    internal class ClusterCapabilities
    {
        // flattened section.capabilityName constants for set-based lookup.
        public const string SCOPED_SEARCH_INDEX = "search.scopedSearchIndex";
        public const string VECTOR_SEARCH = "search.vectorSearch";
        public const string SCORE_FUSION = "search.scoreFusion";
        public const string SEARCH_UDF_QUERY = "search.udfQuery";
        public const string CONVERSATIONAL_QUERY = "n1ql.conversationalQuery";

        [JsonPropertyName("clusterCapabilitiesVer")] public IEnumerable<int> Version { get; set; }
        [JsonPropertyName("clusterCapabilities")] public Dictionary<string, IEnumerable<string>> Capabilities { get; set; }

        internal bool EnhancedPreparedStatementsEnabled
        {
            get
            {
                if (Capabilities != null)
                {
                    if (Capabilities.TryGetValue(ServiceType.Query.GetDescription(), out var features))
                    {
                        return features.Contains(ClusterCapabilityFeatures.EnhancedPreparedStatements.GetDescription());
                    }
                }

                return false;
            }
        }

        internal bool UseReplicaEnabled
        {
            get
            {
                if (Capabilities != null)
                {
                    if (Capabilities.TryGetValue(ServiceType.Query.GetDescription(), out var features))
                    {
                        return features.Contains(ClusterCapabilityFeatures.UseReplicaFeature.GetDescription());
                    }
                }
                return false;
            }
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
