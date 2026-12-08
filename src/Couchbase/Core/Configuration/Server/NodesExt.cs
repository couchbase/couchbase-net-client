using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Couchbase.Core.Configuration.Server
{
    internal class NodesExt : IEquatable<NodesExt>
    {
        public NodesExt()
        {
            Services = new Services();
        }

        [JsonPropertyName("thisNode")] public bool ThisNode { get; set; }
        [JsonPropertyName("services")] public Services Services { get; set; }
        [JsonPropertyName("hostname")] public string Hostname { get; set; }
        [JsonPropertyName("serverGroup")] public string ServerGroup { get; set; }
        [JsonPropertyName("alternateAddresses")] public Dictionary<string, ExternalAddressesConfig> AlternateAddresses { get; set; }
        [JsonPropertyName("appTelemetryPath")] public string AppTelemetryPath { get; set; }
        [JsonPropertyName("nodeUUID")] public string NodeUuid { get; set; }

        public bool HasAlternateAddress => AlternateAddresses != null && AlternateAddresses.Count != 0;

        public bool Equals(NodesExt other)
        {
            if (other == null) return false;
            return Equals(Services, other.Services) &&
                   Hostname == other.Hostname;
        }

        public override bool Equals(object obj)
        {
            if (obj == null) return false;
            if (obj.GetType() != this.GetType()) return false;
            return Equals((NodesExt) obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                return ((Services != null ? Services.GetHashCode() : 0) * 397) ^
                       ((Hostname != null ? Hostname.GetHashCode() : 0) * 397);
            }
        }

        public static bool operator ==(NodesExt left, NodesExt right)
        {
            return Equals(left, right);
        }

        public static bool operator !=(NodesExt left, NodesExt right)
        {
            return !Equals(left, right);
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
