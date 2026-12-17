#nullable enable
using System;
using System.Threading;
using Couchbase.Analytics;
using Couchbase.Core.Diagnostics.Tracing;

namespace Couchbase.Management.Analytics
{
    public class DropAnalyticsDatasetOptions
    {
        internal IRequestSpan? RequestSpanValue { get; set; }

        public DropAnalyticsDatasetOptions RequestSpan(IRequestSpan span)
        {
            RequestSpanValue = span;
            return this;
        }

        internal bool IgnoreIfNotExistsValue { get; set; }
        internal string? DataverseNameValue { get; set; }

        public DropAnalyticsDatasetOptions DataverseName(string dataverseName)
        {
            DataverseNameValue = dataverseName;
            return this;
        }

        public DropAnalyticsDatasetOptions IgnoreIfNotExists(bool ignoreIfNotExists)
        {
            IgnoreIfNotExistsValue = ignoreIfNotExists;
            return this;
        }

        internal CancellationToken TokenValue { get; set; }

        public DropAnalyticsDatasetOptions CancellationToken(CancellationToken token)
        {
            TokenValue = token;
            return this;
        }

        internal TimeSpan? TimeoutValue { get; set; }

        public DropAnalyticsDatasetOptions Timeout(TimeSpan timeout)
        {
            TimeoutValue = timeout;
            return this;
        }

        /// <param name="defaultTimeout">The timeout to use if none is set, or if it is zero.</param>
        internal AnalyticsOptions CreateAnalyticsOptions(TimeSpan defaultTimeout)
        {
            return new AnalyticsOptions()
                .CancellationToken(TokenValue)
                .Timeout(TimeoutValue is { } timeout && timeout != TimeSpan.Zero ? timeout : defaultTimeout);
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
