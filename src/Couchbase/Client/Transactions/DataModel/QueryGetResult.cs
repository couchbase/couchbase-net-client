#nullable enable
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Couchbase.Client.Transactions.DataModel
{
    /// <summary>
    /// A row returned by the internal EXECUTE __get/__update/__delete statements.
    /// Bound with <see cref="Transactions.MetadataSerializer"/>, so the user's naming policy does
    /// not apply. <paramref name="doc"/> is the raw user content; it is decoded later with the
    /// user's transcoder.
    /// </summary>
    internal record QueryGetResult(string scas, JsonElement doc, object? txnMeta)
    {
        [JsonExtensionData]
        IDictionary<string, JsonElement>? extras { get; set; }
    }
    internal record QueryInsertResult(string scas);
}
