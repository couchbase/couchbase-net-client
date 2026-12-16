using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Couchbase.Core.Logging;
using Microsoft.Extensions.Logging;

#nullable enable

namespace Couchbase.Core.IO.Authentication
{
    /// <summary>
    /// Decides whether a server certificate is trusted. Installed as the
    /// <see cref="RemoteCertificateValidationCallback"/> on KV and HTTP connections
    /// when the user has not supplied a callback of their own.
    /// </summary>
    /// <remarks>
    /// <para>
    /// .NET validates the chain against the OS trust store before invoking the callback and that
    /// verdict is taken as is. When it fails only because the chain does not reach an OS trusted root,
    /// the chain is rebuilt against the configured trust anchors, which are either the user supplied
    /// certificates or the bundled Capella CA. The rebuild uses a chain owned by this class, so the
    /// chain SslStream hands in is never modified.
    /// </para>
    /// <para>
    /// Windows reports only the chain failure when a certificate is both issued for another host and signed
    /// by a CA the OS does not know. That is the normal case for a private or Capella CA. So when the platform
    /// reports a chain error, this class checks the host name itself before it rebuilds the chain.
    /// </para>
    /// <para>
    /// The second check needs X509Certificate2.MatchesHostname, added in .NET 7. The netstandard builds run
    /// the platform check alone and keep the Windows weakness. Adding the cluster CA to the Windows trust
    /// store closes it, because the OS then trusts the chain by itself and reports the host name mismatch.
    /// </para>
    /// </remarks>
    internal sealed class ServerCertificateValidator
    {
        private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";

        private readonly X509Certificate2Collection _trustedCertificates;
        private readonly bool _ignoreNameMismatch;
        private readonly X509RevocationMode _revocationMode;
        private readonly ILogger _logger;
        private readonly Redactor _redactor;

        public ServerCertificateValidator(
            X509Certificate2Collection trustedCertificates,
            bool ignoreNameMismatch,
            X509RevocationMode revocationMode,
            ILogger logger,
            Redactor redactor)
        {
            _trustedCertificates = trustedCertificates ?? throw new ArgumentNullException(nameof(trustedCertificates));
            _ignoreNameMismatch = ignoreNameMismatch;
            _revocationMode = revocationMode;
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
        }

        public bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors sslPolicyErrors)
        {
            if (certificate is null || chain is null)
            {
                _logger.LogInformation("X509 server presented no certificate ({SslPolicyErrors})", sslPolicyErrors);
                return Reject(sender, $"the server presented no certificate ({sslPolicyErrors})");
            }

            var errors = sslPolicyErrors & ~SslPolicyErrors.RemoteCertificateNameMismatch;
            var reportedNameMismatch = errors != sslPolicyErrors;

            if (reportedNameMismatch)
            {
                if (!_ignoreNameMismatch)
                {
                    LogNameMismatch(sender, certificate);
                    return Reject(sender, NameMismatch);
                }

                _logger.LogDebug("X509 ignoring certificate name mismatch");
            }

            if (errors == SslPolicyErrors.None)
            {
                _logger.LogDebug("X509 certificate accepted by the OS trust store");
                return true;
            }

            if (errors != SslPolicyErrors.RemoteCertificateChainErrors)
            {
                _logger.LogInformation("X509 certificate rejected ({SslPolicyErrors})", errors);
                return Reject(sender, $"the server certificate was rejected ({errors})");
            }

            // Windows hides a name mismatch when the chain is also untrusted.
            if (!_ignoreNameMismatch && !MatchesTargetHost(sender, certificate))
            {
                LogNameMismatch(sender, certificate);
                return Reject(sender, NameMismatch);
            }

            if (ChainsToTrustedCertificate(certificate, chain, out var reason))
            {
                return true;
            }

            return Reject(sender, reason);
        }

        private const string NameMismatch = "the server certificate does not match the target host";

        // Keeps the reason for the connect failed line (RFC 0087), as the TLS library's error does not give it.
        private static bool Reject(object sender, string reason)
        {
            TlsRejection.Record(sender, reason);
            return false;
        }

        private void LogNameMismatch(object sender, X509Certificate certificate)
        {
            _logger.LogInformation("X509 certificate {Subject} does not match the target host {TargetHost}, rejecting",
                _redactor.SystemData(certificate.Subject), _redactor.SystemData(TargetHostName(sender)));
        }

        private static string? TargetHostName(object sender)
        {
#if NET5_0_OR_GREATER
            return (sender as SslStream)?.TargetHostName;
#else
            return null;
#endif
        }

#if NET7_0_OR_GREATER
        /// <summary>
        /// Matches the certificate against the host name this connection asked for. Accepts when the
        /// sender carries no host name, which is the case outside an SslStream.
        /// </summary>
        private bool MatchesTargetHost(object sender, X509Certificate certificate)
        {
            if (sender is not SslStream sslStream
                || string.IsNullOrEmpty(sslStream.TargetHostName)
                || certificate is not X509Certificate2 leaf)
            {
                return true;
            }

            try
            {
                return leaf.MatchesHostname(sslStream.TargetHostName);
            }
            catch (Exception ex) when (ex is ArgumentException or CryptographicException)
            {
                // Reject rather than guess when the host name or the certificate's name extension will not parse.
                _logger.LogInformation(ex, "X509 certificate name could not be checked against the target host");
                return false;
            }
        }
#else
        private bool MatchesTargetHost(object sender, X509Certificate certificate) => true;
#endif

#if !NET5_0_OR_GREATER
        private bool ChainsToTrustedCertificate(X509Certificate certificate, X509Chain chain, out string reason)
        {
            _logger.LogWarning(
                "X509 certificate is not trusted by the OS. Custom trust anchors need .NET 5 or later, add the CA to the OS trust store instead.");
            reason = "the server certificate is not trusted by the OS";
            return false;
        }
#else
        private bool ChainsToTrustedCertificate(X509Certificate certificate, X509Chain chain, out string reason)
        {
            reason = "";

            // Every certificate given to this chain is a copy owned here, so nothing the caller or the
            // runtime holds can be disposed by this method.
            var ownedCertificates = new List<X509Certificate2>();
            using var ownChain = new X509Chain();
            try
            {
                var policy = ownChain.ChainPolicy;
                policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                policy.RevocationMode = _revocationMode;
                policy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
                policy.ApplicationPolicy.Add(new Oid(ServerAuthOid));

                foreach (var trusted in _trustedCertificates)
                {
                    policy.CustomTrustStore.Add(Copy(trusted, ownedCertificates));
                }

                // SslStream places the intermediates the server sent in the ExtraStore of the chain it
                // built. They are needed to reach the anchor but are never trusted on their own.
                foreach (var presented in chain.ChainPolicy.ExtraStore)
                {
                    policy.ExtraStore.Add(Copy(presented, ownedCertificates));
                }

                var leaf = Copy(certificate, ownedCertificates);
                bool isTrusted;
                try
                {
                    isTrusted = ownChain.Build(leaf);
                }
                catch (CryptographicException ex)
                {
                    // Build throws when the platform reports a verify error .NET has no mapping for, which
                    // would otherwise abort the handshake. OpenSSL 3.0.2 (Ubuntu 22.04) does this for a CA
                    // whose subject equals its issuer but that is not self-signed, such as a subordinate
                    // sharing its root's name.
                    _logger.LogWarning(ex,
                        "X509 certificate {Subject} rejected: the platform could not build its chain against {Count} configured trust anchor(s)",
                        _redactor.SystemData(leaf.Subject), _trustedCertificates.Count);
                    reason = "the platform could not build the server certificate chain";
                    return false;
                }

                LogOutcome(isTrusted, leaf, ownChain);
                if (!isTrusted)
                {
                    reason = "the server certificate is not trusted: " + ChainStatusText(ownChain);
                }

                return isTrusted;
            }
            finally
            {
                foreach (var element in ownChain.ChainElements)
                {
                    element.Certificate.Dispose();
                }

                foreach (var owned in ownedCertificates)
                {
                    owned.Dispose();
                }
            }
        }

        private static X509Certificate2 Copy(X509Certificate certificate, List<X509Certificate2> owned)
        {
            var copy = new X509Certificate2(certificate);
            owned.Add(copy);
            return copy;
        }

        private static string ChainStatusText(X509Chain chain) =>
            string.Join(", ", chain.ChainStatus.Select(s => $"{s.Status}: {s.StatusInformation.Trim()}"));

        private void LogOutcome(bool trusted, X509Certificate2 leaf, X509Chain chain)
        {
            if (trusted)
            {
                _logger.LogDebug("X509 certificate {Subject} accepted against {Count} configured trust anchor(s)",
                    _redactor.SystemData(leaf.Subject), _trustedCertificates.Count);
                return;
            }

            var statuses = ChainStatusText(chain);
            _logger.LogInformation(
                "X509 certificate {Subject} rejected against {Count} configured trust anchor(s). Chain status: {Status}",
                _redactor.SystemData(leaf.Subject), _trustedCertificates.Count, statuses);

            if (_logger.IsEnabled(LogLevel.Trace))
            {
                foreach (var element in chain.ChainElements)
                {
                    _logger.LogTrace("X509 chain element {Certificate}", _redactor.SystemData(element.Certificate));
                }
            }
        }
#endif
    }
}

#region [ License information          ]

/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2026 Couchbase, Inc.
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
#endregion
