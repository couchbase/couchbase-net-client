#nullable enable
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Couchbase.Core.Diagnostics.PeriodicStats
{
    /// <summary>
    /// Counts and times the HTTP attempts of one service for the periodic stats (RFC 0087). The attempt is counted
    /// at the end of its response: when the SDK has read the whole body, the read fails, or the response is
    /// disposed. For a streaming result that is the end of the stream, as the RFC asks.
    /// </summary>
    /// <remarks>
    /// It sends through the cluster's shared handler and does not own it, so disposing this handler leaves the shared
    /// one open.
    /// </remarks>
    internal sealed class PeriodicStatsHttpHandler : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _inner;
        private readonly PeriodicStatsCollector _collector;
        private readonly ServiceStats _stats;

        internal PeriodicStatsHttpHandler(HttpMessageHandler shared, PeriodicStatsCollector collector,
            StatsService service)
        {
            _inner = new HttpMessageInvoker(shared, disposeHandler: false);
            _collector = collector;
            _stats = collector.For(service);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var attempt = new Attempt(_collector, _stats, HttpRequestPhases.Of(request));
            HttpResponseMessage response;
            try
            {
                response = await _inner.SendAsync(request, cancellationToken).ConfigureAwait(false);
                attempt.HeadersReceived();
            }
            catch
            {
                attempt.End();
                throw;
            }

            if (response.Content is null)
            {
                attempt.End();
                return response;
            }

            response.Content = new EndOfResponseContent(response.Content, attempt);
            return response;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        /// <summary>
        /// One attempt, counted once at its end.
        /// </summary>
        internal sealed class Attempt
        {
            private readonly PeriodicStatsCollector _collector;
            private readonly ServiceStats _stats;
            private readonly HttpRequestPhases? _request;
            private readonly long _started;
            private readonly bool _timed;
            private long _headersAt;
            private bool _hasHeaders;
            private int _ended;

            internal Attempt(PeriodicStatsCollector collector, ServiceStats stats, HttpRequestPhases? request)
            {
                _collector = collector;
                _stats = stats;

                // In the retry orchestrator, the request was sampled once for all its attempts; outside it (for
                // example a management request), each attempt is sampled on its own.
                _request = request;
                _timed = _request?.IsTimed ?? collector.ShouldTime();
                _started = _timed ? collector.Clock.GetTimestamp() : 0;
                _request?.AttemptStarted();
                collector.HttpStarted();
            }

            /// <summary>The response headers came: the net phase ends and the stream phase starts.</summary>
            internal void HeadersReceived()
            {
                if (_timed)
                {
                    _headersAt = _collector.Clock.GetTimestamp();
                    _hasHeaders = true;
                }
            }

            internal void End()
            {
                if (Interlocked.Exchange(ref _ended, 1) != 0)
                {
                    return;
                }

                _collector.HttpEnded();
                if (!_timed)
                {
                    _stats.RecordAttempt(null, null, _collector);
                    return;
                }

                var clock = _collector.Clock;
                var now = clock.GetTimestamp();
                _stats.RecordAttempt(clock.GetElapsedTime(_started, now), null, _collector);

                var net = (_hasHeaders ? _headersAt : now) - _started;
                var stream = _hasHeaders ? now - _headersAt : 0;
                if (_request is not null)
                {
                    _request.AttemptEnded(net, stream, now);
                }
                else
                {
                    // Not in the orchestrator: only the phases of this attempt are known.
                    _stats.Requests.Record(RequestPhase.Net, clock.GetElapsedTime(0, net).Ticks / 10);
                    _stats.Requests.Record(RequestPhase.Stream, clock.GetElapsedTime(0, stream).Ticks / 10);
                }
            }
        }

        /// <summary>
        /// The response body, which ends the attempt when it has been read or is disposed.
        /// </summary>
        private sealed class EndOfResponseContent : HttpContent
        {
            private readonly HttpContent _inner;
            private readonly Attempt _attempt;

            internal EndOfResponseContent(HttpContent inner, Attempt attempt)
            {
                _inner = inner;
                _attempt = attempt;
                foreach (var header in inner.Headers)
                {
                    Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            {
                try
                {
                    await _inner.CopyToAsync(stream, context).ConfigureAwait(false);
                }
                finally
                {
                    _attempt.End();
                }
            }

#if NET5_0_OR_GREATER
            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context,
                CancellationToken cancellationToken)
            {
                try
                {
                    await _inner.CopyToAsync(stream, context, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    _attempt.End();
                }
            }

            protected override void SerializeToStream(Stream stream, TransportContext? context,
                CancellationToken cancellationToken)
            {
                try
                {
                    _inner.CopyTo(stream, context, cancellationToken);
                }
                finally
                {
                    _attempt.End();
                }
            }

            protected override Stream CreateContentReadStream(CancellationToken cancellationToken) =>
                new EndOfResponseStream(_inner.ReadAsStream(cancellationToken), _attempt);

            protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
                new EndOfResponseStream(await _inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
                    _attempt);
#endif

            protected override async Task<Stream> CreateContentReadStreamAsync() =>
                new EndOfResponseStream(await _inner.ReadAsStreamAsync().ConfigureAwait(false), _attempt);

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _inner.Dispose();
                    _attempt.End();
                }

                base.Dispose(disposing);
            }
        }

        /// <summary>
        /// The response body stream, which ends the attempt at its end, at a failed read, or when disposed.
        /// </summary>
        private sealed class EndOfResponseStream : Stream
        {
            private readonly Stream _inner;
            private readonly Attempt _attempt;

            internal EndOfResponseStream(Stream inner, Attempt attempt)
            {
                _inner = inner;
                _attempt = attempt;
            }

            public override bool CanRead => _inner.CanRead;

            public override bool CanSeek => _inner.CanSeek;

            public override bool CanWrite => false;

            public override long Length => _inner.Length;

            public override long Position
            {
                get => _inner.Position;
                set => _inner.Position = value;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                try
                {
                    return Ended(_inner.Read(buffer, offset, count), count);
                }
                catch
                {
                    _attempt.End();
                    throw;
                }
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count,
                CancellationToken cancellationToken)
            {
                try
                {
                    return Ended(await _inner.ReadAsync(buffer, offset, count, cancellationToken)
                        .ConfigureAwait(false), count);
                }
                catch
                {
                    _attempt.End();
                    throw;
                }
            }

#if NETCOREAPP2_1_OR_GREATER || NETSTANDARD2_1_OR_GREATER
            public override int Read(Span<byte> buffer)
            {
                try
                {
                    return Ended(_inner.Read(buffer), buffer.Length);
                }
                catch
                {
                    _attempt.End();
                    throw;
                }
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
                CancellationToken cancellationToken = default)
            {
                try
                {
                    return Ended(await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false),
                        buffer.Length);
                }
                catch
                {
                    _attempt.End();
                    throw;
                }
            }
#endif

            // A read of no bytes into a buffer that has room is the end of the stream.
            private int Ended(int read, int asked)
            {
                if (read == 0 && asked > 0)
                {
                    _attempt.End();
                }

                return read;
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _inner.Dispose();
                    _attempt.End();
                }

                base.Dispose(disposing);
            }
        }
    }
}
