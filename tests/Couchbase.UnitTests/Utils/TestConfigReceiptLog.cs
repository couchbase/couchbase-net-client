#nullable enable
using Couchbase.Core.Configuration.Server;
using Microsoft.Extensions.Logging.Abstractions;

namespace Couchbase.UnitTests.Utils
{
    /// <summary>
    /// Builds config logs for tests that parse a config.
    /// </summary>
    internal static class TestConfigReceiptLog
    {
        /// <summary>
        /// A config log that logs nothing, for a test that does not check the log.
        /// </summary>
        public static ConfigReceiptLog Create() => new(NullLogger<ConfigReceiptLog>.Instance, TestRedactor.None);
    }
}
