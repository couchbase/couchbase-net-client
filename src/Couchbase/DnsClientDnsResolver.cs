using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Utils;
using DnsClient;
using DnsClient.Protocol;
using Microsoft.Extensions.Logging;

#nullable enable

namespace Couchbase
{
    /// <summary>
    /// Default implementation of <see cref="IDnsResolver"/>.
    /// </summary>
    internal sealed class DnsClientDnsResolver : IDnsResolver
    {
        private const string DefaultServicePrefix = "_couchbase._tcp.";
        private const string TlsServicePrefix = "_couchbases._tcp.";
        private readonly ILookupClient _lookupClient;
        private readonly IDotNetDnsClient _dotNetDnsClient;
        private readonly ILogger<DnsClientDnsResolver> _logger;

        public IpAddressMode IpAddressMode { get; set; }

        /// <summary>
        /// Used to disable DNS SRV resolution, enabled by default.
        /// </summary>
        public bool EnableDnsSrvResolution { get; set; } = true;

        public DnsClientDnsResolver(ILookupClient lookupClient, IDotNetDnsClient dotNetDnsClient, ILogger<DnsClientDnsResolver> logger)
        {
            _lookupClient = lookupClient ?? throw new ArgumentNullException(nameof(lookupClient));
            _dotNetDnsClient = dotNetDnsClient ?? throw new ArgumentNullException(nameof(dotNetDnsClient));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        private static async Task<T> WaitAsync<T>(Task<T> task, CancellationToken cancellationToken)
        {
            if (task.IsCompleted || !cancellationToken.CanBeCanceled)
            {
                return await task.ConfigureAwait(false);
            }

            try
            {
#if NET6_0_OR_GREATER
                return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
#else
                var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (cancellationToken.Register(static state => ((TaskCompletionSource<bool>) state!).TrySetResult(true),
                           canceled))
                {
                    if (await Task.WhenAny(task, canceled.Task).ConfigureAwait(false) != task)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }

                return await task.ConfigureAwait(false);
#endif
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && !task.IsCompleted)
            {
                // Nothing waits for the lookup now, so observe a later failure.
                _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                throw;
            }
        }

        public async Task<IPAddress?> GetIpAddressAsync(string hostName,
            CancellationToken cancellationToken = default)
        {
            // The lookup itself takes no token, so stop waiting for it when the token fires: a stalled DNS server must not
            // hold a connect attempt past its deadline (KvConnectTimeout).
            var addresses = (IEnumerable<IPAddress>) await WaitAsync(_dotNetDnsClient.GetHostAddressesAsync(hostName),
                cancellationToken).ConfigureAwait(false);

            if (IpAddressMode == IpAddressMode.ForceIpv6)
            {
                addresses = addresses.Where(p => p.AddressFamily == AddressFamily.InterNetworkV6);
            }
            else if (IpAddressMode == IpAddressMode.ForceIpv4)
            {
                addresses = addresses.Where(p => p.AddressFamily == AddressFamily.InterNetwork);
            }

            var preferredAddresses = IpAddressMode switch
            {
                // ReSharper disable PossibleMultipleEnumeration
                IpAddressMode.PreferIpv4 => addresses.Where(p => p.AddressFamily == AddressFamily.InterNetwork),
                IpAddressMode.PreferIpv6 => addresses.Where(p => p.AddressFamily == AddressFamily.InterNetworkV6),
                IpAddressMode.Default => addresses.Where(p => p.AddressFamily == AddressFamily.InterNetworkV6),
                // ReSharper restore PossibleMultipleEnumeration
                _ => null
            };

            var preferredIpAddress = preferredAddresses?.FirstOrDefault();
            if (preferredIpAddress != null)
            {
                return preferredIpAddress;
            }

            // ReSharper disable once PossibleMultipleEnumeration
            return addresses.FirstOrDefault();
        }

        /// <inheritdoc />
        public async Task<IEnumerable<HostEndpoint>> GetDnsSrvEntriesAsync(Uri bootstrapUri,
            CancellationToken cancellationToken = default)
        {
            if (!EnableDnsSrvResolution)
            {
                return Enumerable.Empty<HostEndpoint>();
            }

            var query = string.Concat(bootstrapUri.Scheme == "couchbases" ? TlsServicePrefix : DefaultServicePrefix, bootstrapUri.Host);
            var result = await _lookupClient.QueryAsync(query, QueryType.SRV,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (result.HasError)
            {
                _logger.LogInformation("There was an error attempting to resolve hosts using DNS-SRV - {errorMessage}", result.ErrorMessage);
                return Enumerable.Empty<HostEndpoint>();
            }

            var records = result.Answers.SrvRecords().ToList();
            if (!records.Any())
            {
                _logger.LogInformation("No DNS SRV records found.");
                return Enumerable.Empty<HostEndpoint>();
            }

            return records
                .OrderBy(record => record.Priority)
                .Select(record =>
                {
                    var host = record.Target.Value;
                    if (host.EndsWith("."))
                    {
                        var index = host.LastIndexOf(".", StringComparison.Ordinal);
                        host = host.Substring(0, index);
                    }

                    return new HostEndpoint(host, record.Port);
                });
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
