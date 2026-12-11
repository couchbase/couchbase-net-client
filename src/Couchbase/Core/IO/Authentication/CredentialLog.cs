using System;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Couchbase.Core.IO.Authentication.Authenticators;
using Couchbase.Core.Logging;
using Microsoft.Extensions.Logging;

#nullable enable

namespace Couchbase.Core.IO.Authentication
{
    /// <summary>
    /// The RFC 0087 credential update line. It gives the identity, and never the credential.
    /// </summary>
    internal static partial class CredentialLog
    {
        /// <summary>
        /// Logs one INFO line for an update of the credentials. Never throws.
        /// </summary>
        public static void Updated(ILogger logger, Redactor redactor, IAuthenticator authenticator)
        {
            try
            {
                if (logger.IsEnabled(LogLevel.Information))
                {
                    LogUpdated(logger, Identity(authenticator, redactor));
                }
            }
            catch
            {
                // Logging must never affect the handling of the credentials (RFC 0087).
            }
        }

        /// <summary>
        /// The identity: the username, as user data for redaction, or where there is none, the kind of credential.
        /// For a JWT, its expiry where the token gives one.
        /// </summary>
        public static string Identity(IAuthenticator authenticator, Redactor redactor) => authenticator switch
        {
            PasswordAuthenticator password => $"user [{redactor.UserData(password.Username)}]",
            JwtAuthenticator jwt => TryReadExpiry(jwt.Token) is { } expiry
                ? $"JWT (expires {expiry.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)})"
                : "JWT",
            CertificateAuthenticator => "client certificate",
            _ => authenticator.AuthenticatorType.ToString()
        };

        /// <summary>
        /// Reads the exp claim of a JWT, and no other claim, as others may identify a person (RFC 0087). Null when
        /// the token has no readable exp claim. The signature is not checked: the value is only logged.
        /// </summary>
        internal static DateTimeOffset? TryReadExpiry(string token)
        {
            try
            {
                var parts = token.Split('.');
                if (parts.Length != 3)
                {
                    return null;
                }

                var payload = parts[1].Replace('-', '+').Replace('_', '/');
                payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
                using var document = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
                return document.RootElement.ValueKind == JsonValueKind.Object &&
                       document.RootElement.TryGetProperty("exp", out var exp) &&
                       exp.ValueKind == JsonValueKind.Number &&
                       exp.TryGetInt64(out var seconds)
                    ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                    : null;
            }
            catch (Exception e) when (e is FormatException or JsonException or ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        [LoggerMessage(LogLevel.Information, "Credentials updated: {Identity}")]
        private static partial void LogUpdated(ILogger logger, string identity);
    }
}
