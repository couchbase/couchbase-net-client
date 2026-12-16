using Couchbase.Core.IO.Operations;

#nullable enable

namespace Couchbase.Core
{
    /// <summary>
    /// The identifier of one SDK instance, that is one cluster object (RFC 0087). It is the first half of each
    /// connection ID that the SDK sends to the server, so one search finds the instance in the SDK and server logs.
    /// </summary>
    internal sealed class SdkInstanceId
    {
        /// <summary>
        /// For a connection made outside a cluster object, as in tests.
        /// </summary>
        public static readonly SdkInstanceId Standalone = new();

        public SdkInstanceId() : this(SequenceGenerator.GetRandomLong())
        {
        }

        public SdkInstanceId(ulong value)
        {
            Value = value;
            Text = $"{value:x16}";
        }

        public ulong Value { get; }

        /// <summary>
        /// The identifier as the connection IDs give it, so it is logged exactly as the server logs it.
        /// </summary>
        public string Text { get; }

        /// <summary>
        /// A connection ID as the SDK sends it in HELLO and in the HTTP connection ID header.
        /// </summary>
        public string FormatConnectionId(ulong connectionId) => $"{Text}/{connectionId:x16}";

        public override string ToString() => Text;
    }
}
