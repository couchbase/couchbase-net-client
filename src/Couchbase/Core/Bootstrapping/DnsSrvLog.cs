#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Couchbase.Core.Logging;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;

namespace Couchbase.Core.Bootstrapping
{
    /// <summary>
    /// Logs each DNS SRV lookup (RFC 0087, "DNS SRV").
    /// </summary>
    /// <remarks>
    /// Most connection strings that qualify for a lookup have no DNS SRV record, so a lookup without records is logged
    /// at INFO as normal operation. It is a WARN only with evidence that DNS SRV was intended: a Capella host name, a
    /// host name that is the record name, or a re-resolution after an earlier lookup found records.
    /// </remarks>
    internal static partial class DnsSrvLog
    {
        /// <summary>
        /// Logs a lookup.
        /// </summary>
        /// <param name="logger">The logger.</param>
        /// <param name="redactor">Redacts the names, as system data.</param>
        /// <param name="host">The host name from the connection string.</param>
        /// <param name="result">The lookup.</param>
        /// <param name="isReResolution">True when an earlier lookup was done for this cluster.</param>
        /// <param name="currentSeeds">The seed nodes from an earlier lookup that found records, or null if none
        /// did. The SDK keeps them when this lookup finds none.</param>
        public static void Log(ILogger logger, IRedactor redactor, string host, DnsSrvLookupResult result,
            bool isReResolution, IReadOnlyCollection<HostEndpoint>? currentSeeds)
        {
            var hostText = redactor.SystemData(host);
            var record = redactor.SystemData(result.RecordName);
            var took = SdkStartupLog.FormatDuration(result.Elapsed);

            if (result.Outcome == DnsSrvOutcome.Found)
            {
                if (!logger.IsEnabled(LogLevel.Information))
                {
                    return;
                }

                var targets = redactor.SystemData(Join(result.Targets));
                if (!isReResolution)
                {
                    LogFound(logger, hostText, record, result.Targets.Count, took, targets);
                }
                else
                {
                    var differ = currentSeeds is null || !SameSeeds(currentSeeds, result.Targets);
                    LogReFound(logger, hostText, record, result.Targets.Count, took,
                        differ ? "differ from" : "match", targets);
                }

                return;
            }

            var outcome = OutcomeText(result.Outcome);
            var evidence = Evidence(host, currentSeeds is not null);
            var next = currentSeeds is not null
                ? "keeping the current seed nodes"
                : "so treating it as a regular hostname";

            if (evidence is not null)
            {
                var detail = result.Detail is null ? outcome : $"{outcome} ({result.Detail})";
                LogIntended(logger, isReResolution ? "re-resolution" : "lookup", hostText, record, detail, took, next,
                    evidence);
                return;
            }

            if (!logger.IsEnabled(LogLevel.Information))
            {
                return;
            }

            // At INFO the line reads as normal operation, with no error wording or stack trace. Current seeds are
            // evidence, so here the SDK always uses the host name.
            if (result.Outcome == DnsSrvOutcome.NoRecord)
            {
                LogNoRecord(logger, hostText, record, Outcome(outcome, result.Detail), took);
            }
            else if (result.Outcome == DnsSrvOutcome.Timeout)
            {
                LogNotInTime(logger, hostText, record, took);
            }
            else
            {
                LogNoAnswer(logger, hostText, record, Outcome(outcome, result.Detail), took);
            }
        }

        /// <summary>
        /// Warns when the connection string gives the record name of the other service, so the records found have ports
        /// that do not fit the TLS setting. The SDK uses the records as they are.
        /// </summary>
        /// <returns>True when it logged the warning.</returns>
        public static bool WarnIfOtherService(ILogger logger, IRedactor redactor, string host,
            DnsSrvLookupResult result, bool usesTls)
        {
            if (result.Outcome != DnsSrvOutcome.Found || !DnsSrvLookup.IsRecordNameOfOtherService(host, usesTls))
            {
                return false;
            }

            LogOtherService(logger, usesTls ? "enabled" : "disabled", redactor.SystemData(host),
                usesTls ? "without TLS" : "with TLS");
            return true;
        }

        internal static string OutcomeText(DnsSrvOutcome outcome) => outcome switch
        {
            DnsSrvOutcome.Found => "FOUND",
            DnsSrvOutcome.NoRecord => "NO_RECORD",
            DnsSrvOutcome.Timeout => "TIMEOUT",
            _ => "ERROR",
        };

        /// <summary>
        /// Why the user intended DNS SRV, with advice, or null when nothing shows it. A couchbases:// scheme is not
        /// evidence.
        /// </summary>
        private static string? Evidence(string host, bool earlierLookupFound)
        {
            if (earlierLookupFound)
            {
                return "An earlier lookup found records, so DNS SRV is in use.";
            }

            if (DnsSrvLookup.IsCapellaHost(host))
            {
                return "This is a Capella hostname, which requires DNS SRV, so bootstrap will likely fail. Check DNS resolution from this machine.";
            }

            if (DnsSrvLookup.GivesRecordName(host))
            {
                return "The connection string gives the DNS SRV record name, so bootstrap will likely fail. Check that the record exists, and DNS resolution from this machine.";
            }

            return null;
        }

        private static string Outcome(string outcome, string? detail) =>
            detail is null ? outcome : $"{outcome}: {detail}";

        private static string Join(IEnumerable<HostEndpoint> endpoints) =>
            string.Join(", ", endpoints.Select(e => e.ToString()));

        private static bool SameSeeds(IReadOnlyCollection<HostEndpoint> current, IReadOnlyList<HostEndpoint> found) =>
            current.Count == found.Count
            && new HashSet<string>(current.Select(e => e.ToString()), StringComparer.OrdinalIgnoreCase)
                .SetEquals(found.Select(e => e.ToString()));

        [LoggerMessage(LogLevel.Information,
            "DNS SRV lookup for {Host} ({Record}) found {Count} records in {Took}: {Targets}")]
        private static partial void LogFound(ILogger logger, object? host, object? record, int count, string took,
            object? targets);

        [LoggerMessage(LogLevel.Information,
            "DNS SRV re-resolution for {Host} ({Record}) found {Count} records in {Took}, which {Compared} the current seed nodes: {Targets}")]
        private static partial void LogReFound(ILogger logger, object? host, object? record, int count, string took,
            string compared, object? targets);

        [LoggerMessage(LogLevel.Information,
            "No DNS SRV record for {Host} ({Record}, {Outcome}, {Took}), so treating it as a regular hostname")]
        private static partial void LogNoRecord(ILogger logger, object? host, object? record, string outcome,
            string took);

        [LoggerMessage(LogLevel.Information,
            "Treating {Host} as a regular hostname, as its DNS SRV lookup did not complete in time ({Record}, TIMEOUT, {Took})")]
        private static partial void LogNotInTime(ILogger logger, object? host, object? record, string took);

        [LoggerMessage(LogLevel.Information,
            "Treating {Host} as a regular hostname, as its DNS SRV lookup gave no answer ({Record}, {Outcome}, {Took})")]
        private static partial void LogNoAnswer(ILogger logger, object? host, object? record, string outcome,
            string took);

        [LoggerMessage(LogLevel.Warning,
            "TLS is {Tls}, but the connection string gives the DNS SRV record name {Record}, whose ports are for connections {Ports}, so bootstrap will likely fail. Give the hostname without the _couchbase._tcp. or _couchbases._tcp. prefix.")]
        private static partial void LogOtherService(ILogger logger, string tls, object? record, string ports);

        [LoggerMessage(LogLevel.Warning,
            "DNS SRV {Kind} for {Host} ({Record}): {Outcome} after {Took}, {Next}. {Evidence}")]
        private static partial void LogIntended(ILogger logger, string kind, object? host, object? record,
            string outcome, string took, string next, string evidence);
    }
}
