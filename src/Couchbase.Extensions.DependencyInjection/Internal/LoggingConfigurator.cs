using System;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

#nullable enable

namespace Couchbase.Extensions.DependencyInjection.Internal
{
    /// <summary>
    /// Gives every cluster, keyed or not, the application's <see cref="ILoggerFactory"/>.
    /// </summary>
    /// <remarks>
    /// The options system applies a plain <see cref="IConfigureOptions{TOptions}"/> only to the default name,
    /// so this must be an <see cref="IConfigureNamedOptions{TOptions}"/> to reach keyed clusters.
    /// </remarks>
    internal class LoggingConfigurator : IConfigureNamedOptions<ClusterOptions>
    {
        private readonly ILoggerFactory? _loggerFactory;

        public LoggingConfigurator(ILoggerFactory? loggerFactory)
        {
            _loggerFactory = loggerFactory;
        }

        public void Configure(string? name, ClusterOptions options)
        {
            options.WithLogging(_loggerFactory);
        }

        public void Configure(ClusterOptions options) => Configure(Options.DefaultName, options);
    }
}
