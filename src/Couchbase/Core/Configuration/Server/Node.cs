using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Couchbase.Core.Configuration.Server
{
    internal class Node : IEquatable<Node>
    {
        public Node()
        {
            Ports = new Ports
            {
                Direct = 11210,
                Proxy = 11211,
                SslDirect = 11207,
                HttpsCapi = 18092,
                HttpsMgmt = 18091
            };
            CouchApiBase = "http://$HOST:8092/default";
            CouchApiBaseHttps = "https://$HOST:18092/default";
        }
        [JsonPropertyName("couchApiBase")] public string CouchApiBase { get; set; }
        [JsonPropertyName("couchApiBaseHttps")] public string CouchApiBaseHttps { get; set; }
        [JsonPropertyName("hostname")] public string Hostname { get; set; }
        [JsonPropertyName("ports")] public Ports Ports { get; set; }
        [JsonPropertyName("services")] public List<string> Services { get; set; }
        [JsonPropertyName("version")] public string Version { get; set; }

        public bool Equals(Node other)
        {
            if (other == null) return false;
            return string.Equals(CouchApiBase, other.CouchApiBase) &&
                   string.Equals(Hostname, other.Hostname) &&
                   Equals(Ports, other.Ports);
        }

        public override bool Equals(object obj)
        {
            if (obj == null) return false;
            if (obj.GetType() != this.GetType()) return false;
            return Equals((Node) obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                var hashCode = (CouchApiBase != null ? CouchApiBase.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (Hostname != null ? Hostname.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (Ports != null ? Ports.GetHashCode() : 0);
                return hashCode;
            }
        }

        public static bool operator ==(Node left, Node right)
        {
            return Equals(left, right);
        }

        public static bool operator !=(Node left, Node right)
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
