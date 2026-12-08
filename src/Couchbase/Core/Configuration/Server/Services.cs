using System;
using System.Text.Json.Serialization;

namespace Couchbase.Core.Configuration.Server
{
    internal class Services : IEquatable<Services>
    {
        [JsonPropertyName("mgmt")] public int Mgmt { get; set; }
        [JsonPropertyName("mgmtSSL")] public int MgmtSsl { get; set; }
        [JsonPropertyName("indexAdmin")] public int IndexAdmin { get; set; }
        [JsonPropertyName("indexScan")] public int IndexScan { get; set; }
        [JsonPropertyName("indexHttp")] public int IndexHttp { get; set; }
        [JsonPropertyName("indexStreamInit")] public int IndexStreamInit { get; set; }
        [JsonPropertyName("indexStreamCatchup")] public int IndexStreamCatchup { get; set; }
        [JsonPropertyName("indexStreamMaint")] public int IndexStreamMaint { get; set; }
        [JsonPropertyName("indexHttps")] public int IndexHttps { get; set; }
        [JsonPropertyName("kv")] public int Kv { get; set; }
        [JsonPropertyName("kvSSL")] public int KvSsl { get; set; }
        [JsonPropertyName("capi")] public int Capi { get; set; }
        [JsonPropertyName("capiSSL")] public int CapiSsl { get; set; }
        [JsonPropertyName("projector")] public int Projector { get; set; }
        [JsonPropertyName("n1ql")] public int N1Ql { get; set; }
        [JsonPropertyName("n1qlSSL")] public int N1QlSsl { get; set; }
        [JsonPropertyName("cbas")] public int Cbas { get; set; }
        [JsonPropertyName("cbasSSL")] public int CbasSsl { get; set; }
        [JsonPropertyName("fts")] public int Fts { get; set; }
        [JsonPropertyName("ftsSSL")] public int FtsSsl { get; set; }
        [JsonPropertyName("moxi")] public int Moxi { get; set; }
        [JsonPropertyName("eventingAdminPort")] public int EventingAdminPort { get; set; }
        [JsonPropertyName("eventingSSL")] public int EventingSSL { get; set; }

        public bool Equals(Services other)
        {
            if (other == null) return false;
            return Mgmt == other.Mgmt && MgmtSsl == other.MgmtSsl && IndexAdmin == other.IndexAdmin &&
                   IndexScan == other.IndexScan && IndexHttp == other.IndexHttp &&
                   IndexStreamInit == other.IndexStreamInit && IndexStreamCatchup == other.IndexStreamCatchup &&
                   IndexStreamMaint == other.IndexStreamMaint && IndexHttps == other.IndexHttps && Kv == other.Kv &&
                   KvSsl == other.KvSsl && Capi == other.Capi && CapiSsl == other.CapiSsl &&
                   Projector == other.Projector && N1Ql == other.N1Ql && N1QlSsl == other.N1QlSsl &&
                   EventingAdminPort == other.EventingAdminPort && EventingSSL == other.EventingSSL;
        }

        public override bool Equals(object obj)
        {
            if (obj == null) return false;
            if (obj.GetType() != this.GetType()) return false;
            return Equals((Services) obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                var hashCode = Mgmt;
                hashCode = (hashCode * 397) ^ MgmtSsl;
                hashCode = (hashCode * 397) ^ IndexAdmin;
                hashCode = (hashCode * 397) ^ IndexScan;
                hashCode = (hashCode * 397) ^ IndexHttp;
                hashCode = (hashCode * 397) ^ IndexStreamInit;
                hashCode = (hashCode * 397) ^ IndexStreamCatchup;
                hashCode = (hashCode * 397) ^ IndexStreamMaint;
                hashCode = (hashCode * 397) ^ IndexHttps;
                hashCode = (hashCode * 397) ^ Kv;
                hashCode = (hashCode * 397) ^ KvSsl;
                hashCode = (hashCode * 397) ^ Capi;
                hashCode = (hashCode * 397) ^ CapiSsl;
                hashCode = (hashCode * 397) ^ Projector;
                hashCode = (hashCode * 397) ^ N1Ql;
                hashCode = (hashCode * 397) ^ N1QlSsl;
                return hashCode;
            }
        }

        public static bool operator ==(Services left, Services right)
        {
            return Equals(left, right);
        }

        public static bool operator !=(Services left, Services right)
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
