using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Retry;
using Couchbase.Query;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Couchbase.Core;
using Couchbase.Core.Compatibility;

#nullable enable

namespace Couchbase.KeyValue.RangeScan
{
    /// <summary>
    /// Options for a KV Range Scan.
    /// </summary>
    [InterfaceStability(Level.Volatile)]
    public class ScanOptions : ITranscoderOverrideOptions, ITimeoutOptions
    {
        internal static ScanOptions Default { get; }

        static ScanOptions()
        {
            Default = new ScanOptions();
        }

        #region Internal Accessors

        internal TimeSpan TimeoutValue { get; set; } = TimeSpan.FromSeconds(75);

        internal ITypeTranscoder? TranscoderValue { get; set; }

        internal IRetryStrategy? RetryStrategyValue { get; set; }

        internal IRequestSpan? ParentSpanValue { get; set; }

        internal bool IdsOnlyValue { get; set; }

        internal MutationState? ConsistentWithValue { get; set; }

        internal CancellationToken TokenValue { get; private set; }

        internal Dictionary<short, MutationToken>? ConsistencyTokens => ConsistentWithValue?.GroupBy(x => x.VBucketId).ToDictionary(x => x.Key, x => x.OrderByDescending(x => x.SequenceNumber).First());

        internal uint BatchItemLimit { get; set; } = 50;

        internal uint BatchByteLimit { get; set; } = 15_000;

        internal uint BatchTimeLimit { get; set; } = 0;

        ITypeTranscoder? ITranscoderOverrideOptions.Transcoder => TranscoderValue;

        IRetryStrategy? IKeyValueOptions.RetryStrategy => RetryStrategyValue;

        TimeSpan? ITimeoutOptions.Timeout => TimeoutValue;

        CancellationToken ITimeoutOptions.Token => TokenValue;

        #endregion

        #region Public setters

        /// <summary>
        /// The timeout for the scan.
        /// </summary>
        /// <param name="timeSpan">A <see cref="TimeSpan"/> value specifying when the scan will timeout.</param>
        /// <returns>A <see cref="ScanOptions"/> instance for chaining.</returns>
        public ScanOptions Timeout(TimeSpan timeSpan)
        {
            TimeoutValue = timeSpan;
            return this;
        }

        /// <summary>
        /// Override the default transcoder.
        /// </summary>
        /// <param name="transcoder">A <see cref="ITypeTranscoder"/> instance. </param>
        /// <returns>A <see cref="ScanOptions"/> instance for chaining.</returns>
        public ScanOptions Transcoder(ITypeTranscoder transcoder)
        {
            TranscoderValue = transcoder;
            return this;
        }

        /// <summary>
        /// Override the default retry strategy.
        /// </summary>
        /// <param name="retryStrategy">A <see cref="IRetryStrategy"/> instance.</param>
        /// <returns>A <see cref="ScanOptions"/> instance for chaining.</returns>
        public ScanOptions RetryStrategy(IRetryStrategy retryStrategy)
        {
            RetryStrategyValue = retryStrategy;
            return this;
        }

        /// <summary>
        /// Inject an external span which will be the parent span of the internal span(s).
        /// </summary>
        /// <param name="parentSpan">An <see cref="IRequestSpan"/></param>
        /// <returns>A <see cref="ScanOptions"/> instance for chaining.</returns>
        public ScanOptions ParentSpan(IRequestSpan parentSpan)
        {
            ParentSpanValue = parentSpan;
            return this;
        }

        /// <summary>
        /// Do not return content.
        /// </summary>
        /// <param name="withoutContent">True to not send content.</param>
        /// <returns>A <see cref="ScanOptions"/> instance for chaining.</returns>
        public ScanOptions IdsOnly(bool withoutContent)
        {
            IdsOnlyValue = withoutContent;
            return this;
        }

        /// <summary>
        /// Provides a means of ensuring "read your own writes" or RYOW consistency on the current query.
        /// </summary>
        /// <param name="mutationState"></param>
        /// <returns>A <see cref="ScanOptions"/> instance for chaining.</returns>
        public ScanOptions ConsistentWith(MutationState mutationState)
        {
            ConsistentWithValue = mutationState;
            return this;
        }


        /// <summary>
        /// A <see cref="CancellationToken"/> for cooperative cancellation.
        /// </summary>
        /// <remarks>
        /// Prefer to pass the token with <c>WithCancellation</c> on the stream that
        /// <see cref="ICouchbaseCollection.ScanAsync"/> returns. The scan starts only when the stream is
        /// enumerated, so either token cancels the same scan. This method will be removed in the next major version.
        /// </remarks>
        /// <param name="token"></param>
        /// <returns>A <see cref="ScanOptions"/> instance for chaining.</returns>
        [Obsolete("Pass the token with WithCancellation on the stream that ScanAsync returns. This method will be removed in the next major version.")]
        public ScanOptions Token(CancellationToken token)
        {
            TokenValue = token;
            return this;
        }

        /// <summary>
        /// A copy of these options with a different token, so the original is not changed.
        /// </summary>
        internal ScanOptions WithToken(CancellationToken token)
        {
            var copy = (ScanOptions)MemberwiseClone();
            copy.TokenValue = token;
            return copy;
        }

        /// <summary>
        /// Sets the Item Limit per batch. This will be applied to each stream individually, and acts as a
        /// target the server aims to reach.
        /// </summary>
        /// <param name="limit"></param>
        /// <returns>A <see cref="ScanOptions"/> instance for chaining.</returns>
        public ScanOptions ItemLimit(uint limit)
        {
            BatchItemLimit = limit;
            return this;
        }

        /// <summary>
        /// Sets the Byte Limit per batch. This will be applied to each stream individually, and acts as a
        /// target the server aims to reach.
        /// </summary>
        /// <param name="limit"></param>
        /// <returns>A <see cref="ScanOptions"/> instance for chaining.</returns>
        public ScanOptions ByteLimit(uint limit)
        {
            BatchByteLimit = limit;
            return this;
        }

        /// <summary>
        /// Sets the Time Limit in milliseconds for the scan to keep returning documents. This will be applied to each stream individually.
        /// </summary>
        /// <param name="limit"></param>
        /// <returns>A <see cref="ScanOptions"/> instance for chaining.</returns>
        public ScanOptions TimeLimit(uint limit)
        {
            BatchTimeLimit = limit;
            return this;
        }

        #endregion
    }
}
