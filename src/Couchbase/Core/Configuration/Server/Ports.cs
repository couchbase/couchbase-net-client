using System;
using System.Text.Json.Serialization;

namespace Couchbase.Core.Configuration.Server
{
    internal class Ports : IEquatable<Ports>
    {
        [JsonPropertyName("direct")] public int Direct { get; set; }
        [JsonPropertyName("proxy")] public int Proxy { get; set; }
        [JsonPropertyName("sslDirect")] public int SslDirect { get; set; }
        [JsonPropertyName("httpsCAPI")] public int HttpsCapi { get; set; }
        [JsonPropertyName("httpsMgmt")] public int HttpsMgmt { get; set; }

        public bool Equals(Ports other)
        {
            if (other == null) return false;
            return Direct == other.Direct &&
                Proxy == other.Proxy &&
                SslDirect == other.SslDirect &&
                HttpsCapi == other.HttpsCapi &&
                HttpsMgmt == other.HttpsMgmt;
        }

        public override bool Equals(object obj)
        {
            if (obj == null) return false;
            if (obj.GetType() != this.GetType()) return false;
            return Equals((Ports) obj);
        }

        public override int GetHashCode()
        {
            return Direct;
        }

        public static bool operator ==(Ports left, Ports right)
        {
            return Equals(left, right);
        }

        public static bool operator !=(Ports left, Ports right)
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
