using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.Core.IO.Connections;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.IO.Operations.Authentication;
using Couchbase.Core.IO.Transcoders;
using Couchbase.Core.Retry;
using Couchbase.Diagnostics;
using Couchbase.KeyValue;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;

#nullable enable

namespace Couchbase.Core.IO.Authentication
{
    /// <summary>
    /// Base class for Simple Authentication and Security Layer (SASL) implementations.
    /// </summary>
    internal abstract class SaslMechanismBase : ISaslMechanism
    {
        public IRequestTracer Tracer { get; }
        protected ILogger? Logger;
        protected readonly IOperationConfigurator OperationConfigurator;

        protected SaslMechanismBase(IRequestTracer tracer, IOperationConfigurator operationConfigurator)
        {
            OperationConfigurator = operationConfigurator;
            Tracer = tracer;
        }

        /// <summary>
        /// The type of SASL mechanism to use.
        /// </summary>
        public MechanismType MechanismType { get; internal set; }

        /// <summary>
        /// The username that the mechanism presents, for the log line when the server rejects it. Null for a
        /// credential with no username, such as a JWT.
        /// </summary>
        protected virtual string? Username => null;

        public abstract Task AuthenticateAsync(IConnection connection,
            CancellationToken cancellationToken = default);

        protected async Task<string> SaslStart(IConnection connection, string message, IRequestSpan span, CancellationToken token)
        {
            using var childSpan = span.ChildSpan(OuterRequestSpans.ServiceSpan.Internal.SaslStart);
            using var authOp = new SaslStart
            {
                Key = MechanismType.GetDescription()
                    ?? throw new InvalidOperationException(
                        $"MechanismType.{MechanismType} has no [Description] attribute; cannot derive SASL wire key."),
                Content = message,
                Span = childSpan
            };

            OperationConfigurator.Configure(authOp, SaslOptions.Instance);
            return await SendAsync(authOp, connection, token).ConfigureAwait(false);
        }

        protected async Task<string> SaslStep(IConnection connection, string message, IRequestSpan span, CancellationToken token)
        {
            using var childSpan = span.ChildSpan(OuterRequestSpans.ServiceSpan.Internal.SaslStep);
            using var op = new SaslStep()
            {
                Key = MechanismType.GetDescription()
                    ?? throw new InvalidOperationException(
                        $"MechanismType.{MechanismType} has no [Description] attribute; cannot derive SASL wire key."),
                Content = message,
                Span = childSpan,
            };

            OperationConfigurator.Configure(op, SaslOptions.Instance);
            return await SendAsync(op, connection, token).ConfigureAwait(false);
        }

        protected async Task<T> SendAsync<T>(IOperation<T> op, IConnection connection, CancellationToken cancellationToken)
        {
            await op.SendAsync(connection, cancellationToken).ConfigureAwait(false);

            ResponseStatus status;

            // The caller's token is the only limit: the connect attempt deadline (KvConnectTimeout) on a new
            // connection, or KvTimeout for a reauthentication.
            using var ctp = new CancellationTokenPairSource(cancellationToken);
            using (new OperationCancellationRegistration(op, ctp.TokenPair))
            {
                status = await op.Completed.ConfigureAwait(false);
            }

            if (status != ResponseStatus.Success && status != ResponseStatus.AuthenticationContinue)
            {
                var reply = op.GetValue()?.ToString();
                throw new SaslAuthenticationFailedException(
                    $"Cannot authenticate the user. Reason: {status}, Context: {SafeServerReply(reply)}",
                    Username, MechanismType.GetDescription() ?? MechanismType.ToString(), status, reply);
            }

            if (status == ResponseStatus.Success)
            {
                connection.EndpointState = EndpointState.Connected;
            }

            return op.GetValue()!;
        }

        // A failed SASL reply comes from a server that has not proved who it is, and the exception that
        // carries it is logged. Keep printable ASCII only, so the reply cannot forge log lines, and cap
        // its length. A real server's error (JSON with a context and a ref) passes through unchanged.
        internal static string SafeServerReply(string? reply)
        {
            const int maxLength = 512;
            if (string.IsNullOrEmpty(reply))
            {
                return string.Empty;
            }

            var length = Math.Min(reply!.Length, maxLength);
            var builder = new StringBuilder(length + 16);
            for (var i = 0; i < length; ++i)
            {
                var c = reply[i];
                builder.Append(c is >= ' ' and <= '~' ? c : '?');
            }

            if (reply.Length > maxLength)
            {
                builder.Append("...(truncated)");
            }

            return builder.ToString();
        }

        /// <summary>
        /// Provides the transcoder override for SASL operations.
        /// </summary>
        protected class SaslOptions : ITranscoderOverrideOptions
        {
            public static SaslOptions Instance { get; } = new();

            //required so that SASL strings are not JSON encoded
            public ITypeTranscoder? Transcoder { get; } = new RawStringTranscoder(
                InternalSerializationContext.DefaultTypeSerializer);

            internal IRetryStrategy? RetryStrategyValue { get; private set; }
            IRetryStrategy? IKeyValueOptions.RetryStrategy => RetryStrategyValue;

            public SaslOptions RetryStrategy(IRetryStrategy retryStrategy)
            {
                RetryStrategyValue = retryStrategy;
                return this;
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
