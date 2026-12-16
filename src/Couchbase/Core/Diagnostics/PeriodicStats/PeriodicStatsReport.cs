#nullable enable
using System;
using Couchbase.Core.Compatibility;

namespace Couchbase.Core.Diagnostics.PeriodicStats
{
    /// <summary>
    /// The periodic stats of one interval, as the SDK delivers them to the application (RFC 0087, "Delivery to the
    /// application").
    /// </summary>
    /// <remarks>
    /// Both formats are undefined and can change in any release. Store them as an opaque record for debugging, and do
    /// not parse them.
    /// </remarks>
    [InterfaceStability(Level.Volatile)]
    public sealed class PeriodicStatsReport
    {
        private readonly Lazy<string> _json;

        internal PeriodicStatsReport(string text, Func<string> json)
        {
            Text = text;
            _json = new Lazy<string>(json);
        }

        /// <summary>
        /// The stats as the SDK logs them.
        /// </summary>
        public string Text { get; }

        /// <summary>
        /// The stats as JSON.
        /// </summary>
        public string Json => _json.Value;

        /// <inheritdoc />
        public override string ToString() => Text;
    }
}
