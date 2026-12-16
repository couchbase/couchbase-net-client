using System;
using System.Text.Json;
using Couchbase.Core.IO.Operations;
using Couchbase.Core.Logging;

#nullable enable

namespace Couchbase.Core.IO.Authentication
{
    /// <summary>
    /// The server rejected the credentials in a SASL exchange. Carries the facts that RFC 0087 asks the log line to
    /// give, and never the credentials.
    /// </summary>
    internal sealed class SaslAuthenticationFailedException : AuthenticationFailureException
    {
        public SaslAuthenticationFailedException(string message, string? username, string mechanism,
            ResponseStatus status, string? serverReply)
            : base(message)
        {
            Username = username;
            Mechanism = mechanism;
            Status = status;
            (ServerRef, ServerContext) = ParseServerError(serverReply);
        }

        /// <summary>
        /// The username, or null for a credential with none, such as a JWT.
        /// </summary>
        public string? Username { get; }

        /// <summary>
        /// The SASL mechanism, for example PLAIN or SCRAM-SHA512.
        /// </summary>
        public string Mechanism { get; }

        public ResponseStatus Status { get; }

        /// <summary>
        /// The ref from the server's error, which matches the server's logs, else null.
        /// </summary>
        public string? ServerRef { get; }

        /// <summary>
        /// The context from the server's error, else null.
        /// </summary>
        public string? ServerContext { get; }

        /// <summary>
        /// The failure for a log line, for example
        /// <c>user [app-user] using PLAIN: AUTH_ERROR (0x20), server ref 3b1f8e2a-...</c>. The username is user data
        /// for redaction.
        /// </summary>
        public string Describe(Redactor redactor)
        {
            // Where there is no username, the kind of credential.
            var identity = Username is null ? "JWT" : $"user [{redactor.UserData(Username)}]";
            var text = $"{identity} using {Mechanism}: {StatusText(Status)}";
            if (ServerRef is not null)
            {
                text += $", server ref {ServerRef}";
            }

            if (ServerContext is not null)
            {
                text += $", server context \"{ServerContext}\"";
            }

            return text;
        }

        /// <summary>
        /// The status as the KV protocol names it, with its code: AUTH_ERROR (0x20).
        /// </summary>
        public static string StatusText(ResponseStatus status)
        {
            var name = status switch
            {
                ResponseStatus.AuthenticationError => "AUTH_ERROR",
                ResponseStatus.AuthenticationContinue => "AUTH_CONTINUE",
                ResponseStatus.AuthStale => "AUTH_STALE",
                _ => status.ToString()
            };
            return $"{name} (0x{(int)status:x2})";
        }

        /// <summary>
        /// Reads the ref and the context from a KV error body, <c>{"error":{"context":"...","ref":"..."}}</c>. A
        /// failed SASL reply comes from a server that has not proved who it is, so both are made safe to log.
        /// </summary>
        internal static (string? Ref, string? Context) ParseServerError(string? reply)
        {
            if (string.IsNullOrEmpty(reply))
            {
                return (null, null);
            }

            try
            {
                using var document = JsonDocument.Parse(reply!);
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("error", out var error) ||
                    error.ValueKind != JsonValueKind.Object)
                {
                    return (null, null);
                }

                return (SafeString(error, "ref"), SafeString(error, "context"));
            }
            catch (JsonException)
            {
                return (null, null);
            }
        }

        private static string? SafeString(JsonElement error, string name) =>
            error.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
            value.GetString() is { Length: > 0 } text
                ? SaslMechanismBase.SafeServerReply(text)
                : null;
    }
}
