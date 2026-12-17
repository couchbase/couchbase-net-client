#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Couchbase.Core.Exceptions;
using Couchbase.Core.IO.HTTP;

namespace Couchbase.Core.Diagnostics.PeriodicStats
{
    /// <summary>
    /// Enumerates the rows of a response and counts one error when the read fails (RFC 0087: "An error arriving in
    /// the stream is counted with the attempt"). The application reads the rows after the retry orchestrator returned
    /// the result, so the orchestrator does not see these errors.
    /// </summary>
    internal sealed class ErrorCountingEnumerator<T> : IAsyncEnumerator<T>
    {
        private readonly IAsyncEnumerator<T> _rows;
        private readonly ICouchbaseHttpClientFactory _stats;
        private readonly StatsService _service;
        private readonly Func<Type?>? _errorAtEnd;
        private bool _ended;

        /// <param name="rows">The rows.</param>
        /// <param name="stats">Counts the error.</param>
        /// <param name="service">The service that sent the rows.</param>
        /// <param name="errorAtEnd">Gives the type of an error that came after the rows and that the read does not
        /// throw, or null when there is none.</param>
        internal ErrorCountingEnumerator(IAsyncEnumerator<T> rows, ICouchbaseHttpClientFactory stats,
            StatsService service, Func<Type?>? errorAtEnd = null)
        {
            _rows = rows;
            _stats = stats;
            _service = service;
            _errorAtEnd = errorAtEnd;
        }

        public T Current => _rows.Current;

        public ValueTask<bool> MoveNextAsync()
        {
            var next = _rows.MoveNextAsync();

            // Most rows are in the buffer already, so do not make a state machine for them.
            return next.IsCompletedSuccessfully ? new ValueTask<bool>(Read(next.Result)) : Await(next);
        }

#if NET6_0_OR_GREATER
        // A read waits for the network once for each buffer of rows, so reuse the state machine.
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
#endif
        private async ValueTask<bool> Await(ValueTask<bool> next)
        {
            try
            {
                return Read(await next.ConfigureAwait(false));
            }
            catch (Exception e)
            {
                // A second read of the rows is an error of the application, not of the request.
                if (e is not StreamAlreadyReadException)
                {
                    End(e.GetType());
                }

                throw;
            }
        }

        private bool Read(bool hasRow)
        {
            if (!hasRow)
            {
                End(_errorAtEnd?.Invoke());
            }

            return hasRow;
        }

        private void End(Type? errorType)
        {
            if (_ended)
            {
                return;
            }

            _ended = true;
            if (errorType is not null)
            {
                _stats.RecordError(_service, errorType);
            }
        }

        public ValueTask DisposeAsync() => _rows.DisposeAsync();
    }
}
