#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Utils;

namespace Couchbase.Core.Bootstrapping
{
    /// <summary>
    /// The outcome of a DNS SRV lookup (RFC 0087, "DNS SRV").
    /// </summary>
    internal enum DnsSrvOutcome
    {
        /// <summary>One or more records returned.</summary>
        Found,

        /// <summary>The name does not exist (NXDOMAIN), or exists with no SRV records.</summary>
        NoRecord,

        /// <summary>The lookup timed out.</summary>
        Timeout,

        /// <summary>Any other failure, such as SERVFAIL, a refused query or no usable nameserver.</summary>
        Error,
    }

    /// <summary>
    /// A DNS SRV lookup and what it gave.
    /// </summary>
    /// <param name="Outcome">The outcome.</param>
    /// <param name="RecordName">The record name queried, for example _couchbases._tcp.cb.example.com.</param>
    /// <param name="Targets">The records, in priority order. Empty unless the outcome is <see cref="DnsSrvOutcome.Found"/>.</param>
    /// <param name="Detail">Why there are no records, for example NXDOMAIN, or null.</param>
    /// <param name="Elapsed">How long the lookup took.</param>
    internal sealed record DnsSrvLookupResult(
        DnsSrvOutcome Outcome,
        string RecordName,
        IReadOnlyList<HostEndpoint> Targets,
        string? Detail,
        TimeSpan Elapsed);

    /// <summary>
    /// A DNS resolver that gives the outcome of a DNS SRV lookup, not only its records. The SDK's own resolver
    /// implements it. For an application's <see cref="IDnsResolver"/>, <see cref="DnsSrvLookup.LookupAsync"/> works
    /// the outcome out from what <see cref="IDnsResolver.GetDnsSrvEntriesAsync"/> returns or throws.
    /// </summary>
    internal interface IDnsSrvLookup
    {
        /// <summary>
        /// Looks up the DNS SRV records for <paramref name="bootstrapUri"/>. It throws only when
        /// <paramref name="cancellationToken"/> fires.
        /// </summary>
        /// <returns>The lookup, or null when DNS SRV is disabled and there was none.</returns>
        Task<DnsSrvLookupResult?> LookupDnsSrvAsync(Uri bootstrapUri, CancellationToken cancellationToken);
    }

    internal static class DnsSrvLookup
    {
        internal const string DefaultServicePrefix = "_couchbase._tcp.";
        internal const string TlsServicePrefix = "_couchbases._tcp.";

        /// <summary>
        /// The record name to query for <paramref name="bootstrapUri"/>. A host that is already a record name, as in
        /// couchbase://_couchbase._tcp.cb.example.com, is queried as given.
        /// </summary>
        internal static string RecordName(Uri bootstrapUri)
        {
            var host = bootstrapUri.Host;
            if (GivesRecordName(host))
            {
                return host;
            }

            return string.Concat(bootstrapUri.Scheme == "couchbases" ? TlsServicePrefix : DefaultServicePrefix, host);
        }

        /// <summary>
        /// True when the host is a DNS SRV record name, which shows that the user intended a DNS SRV lookup.
        /// </summary>
        internal static bool GivesRecordName(string host) =>
            host.StartsWith(DefaultServicePrefix, StringComparison.OrdinalIgnoreCase)
            || host.StartsWith(TlsServicePrefix, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// True when the host is the record name of the other service: the TLS record with no TLS, or the plain record
        /// with TLS. The ports in its records then do not fit the connections of the SDK.
        /// </summary>
        internal static bool IsRecordNameOfOtherService(string host, bool usesTls) =>
            host.StartsWith(usesTls ? DefaultServicePrefix : TlsServicePrefix, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// True for a Capella host name, which always uses DNS SRV.
        /// </summary>
        internal static bool IsCapellaHost(string host) =>
            host.TrimEnd('.').EndsWith(".cloud.couchbase.com", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Looks up the DNS SRV records with <paramref name="resolver"/>, and gives the outcome. It throws only when
        /// <paramref name="cancellationToken"/> fires.
        /// </summary>
        /// <returns>The lookup, or null when DNS SRV is disabled and there was none.</returns>
        internal static async Task<DnsSrvLookupResult?> LookupAsync(IDnsResolver resolver, Uri bootstrapUri,
            CancellationToken cancellationToken)
        {
            if (resolver is IDnsSrvLookup lookup)
            {
                return await lookup.LookupDnsSrvAsync(bootstrapUri, cancellationToken).ConfigureAwait(false);
            }

            // An application's resolver gives only the records, or an exception.
            var recordName = RecordName(bootstrapUri);
            var stopwatch = LightweightStopwatch.StartNew();
            try
            {
                var targets = (await resolver.GetDnsSrvEntriesAsync(bootstrapUri, cancellationToken)
                    .ConfigureAwait(false)).ToList();
                return targets.Count > 0
                    ? new DnsSrvLookupResult(DnsSrvOutcome.Found, recordName, targets, null, stopwatch.Elapsed)
                    : new DnsSrvLookupResult(DnsSrvOutcome.NoRecord, recordName, targets,
                        "the DNS resolver returned no records", stopwatch.Elapsed);
            }
            catch (Exception e) when (e is OperationCanceledException or TimeoutException
                                      && !cancellationToken.IsCancellationRequested)
            {
                return new DnsSrvLookupResult(DnsSrvOutcome.Timeout, recordName, Array.Empty<HostEndpoint>(), null,
                    stopwatch.Elapsed);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                return new DnsSrvLookupResult(DnsSrvOutcome.Error, recordName, Array.Empty<HostEndpoint>(),
                    $"{e.GetType().Name}: {e.Message}", stopwatch.Elapsed);
            }
        }
    }
}
