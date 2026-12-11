using System.Runtime.CompilerServices;

#nullable enable

namespace Couchbase.Core.IO.Authentication
{
    /// <summary>
    /// Why the SDK rejected a server certificate, kept for the connection that the certificate came from.
    /// </summary>
    /// <remarks>
    /// When the validation callback rejects a certificate, the TLS library throws an error that does not say why.
    /// RFC 0087 asks for the reason on the connect failed line, so the callback records it here, keyed by its
    /// sender (the SslStream), and the connection factory takes it when the handshake fails.
    /// </remarks>
    internal static class TlsRejection
    {
        private static readonly ConditionalWeakTable<object, string> Reasons = new();

        public static void Record(object? sender, string reason)
        {
            if (sender is null)
            {
                return;
            }

            lock (Reasons)
            {
                Reasons.Remove(sender);
                Reasons.Add(sender, reason);
            }
        }

        public static string? Take(object sender)
        {
            lock (Reasons)
            {
                if (Reasons.TryGetValue(sender, out var reason))
                {
                    Reasons.Remove(sender);
                    return reason;
                }

                return null;
            }
        }
    }
}
