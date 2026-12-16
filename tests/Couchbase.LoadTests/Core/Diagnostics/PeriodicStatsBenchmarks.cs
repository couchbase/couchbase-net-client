using System;
using System.Threading;
using BenchmarkDotNet.Attributes;
using Couchbase.Core.Diagnostics.PeriodicStats;

namespace Couchbase.LoadTests.Core.Diagnostics
{
    /// <summary>
    /// RFC 0087 periodic stats: the cost that each KV attempt pays on the hot path, and how it scales with threads.
    /// </summary>
    [MemoryDiagnoser]
    public class PeriodicStatsBenchmarks
    {
        private const int PerThread = 2_000_000;
        private PeriodicStatsCollector _collector;

        [Params(1, 4, 8)]
        public int Threads { get; set; }

        [GlobalSetup]
        public void Setup() => _collector = new PeriodicStatsCollector(TimeProvider.System);

        private void Run(Action<int, long> record)
        {
            var threads = new Thread[Threads];
            using var start = new Barrier(Threads);
            for (var t = 0; t < Threads; t++)
            {
                var seed = t;
                threads[t] = new Thread(() =>
                {
                    start.SignalAndWait();
                    long v = 1000 + seed;
                    for (var i = 0; i < PerThread; i++)
                    {
                        // Typical KV latencies, varied so that different bins are hit.
                        v = (v * 1103515245 + 12345) & 0xFFFFF;
                        record(i, v);
                    }
                });
                threads[t].Start();
            }

            foreach (var thread in threads)
            {
                thread.Join();
            }
        }

        [Benchmark(Baseline = true, OperationsPerInvoke = PerThread)]
        public void Nothing() => Run(static (_, _) => { });

        /// <summary>A timed attempt: the latency and the server duration.</summary>
        [Benchmark(OperationsPerInvoke = PerThread)]
        public void TimedAttempt()
        {
            var collector = _collector;
            Run((_, v) => collector.Kv.RecordAttempt(TimeSpan.FromTicks(2000 + v), 50 + (v & 0xFF), collector));
        }

        /// <summary>An attempt that is counted but not timed, as with sampling.</summary>
        [Benchmark(OperationsPerInvoke = PerThread)]
        public void CountedAttempt()
        {
            var collector = _collector;
            Run((_, _) => collector.Kv.RecordAttempt(null, null, collector));
        }

        /// <summary>
        /// The req phases that PR 2 adds to a timed KV request with one attempt: the 6 new clock reads (start, pool
        /// hand-off, encode, write wait, completion, after the completion), the phase sums, and the maxima. The write
        /// and response clock reads are already paid by the attempt latency, so they are reused here.
        /// </summary>
        [Benchmark(OperationsPerInvoke = PerThread)]
        public void TimedRequestPhases()
        {
            var clock = TimeProvider.System;
            var recorder = _collector.Kv.Requests;
            var frequency = clock.TimestampFrequency;
            Run((_, v) =>
            {
                var timer = new RequestPhaseTimer();
                timer.Begin(clock.GetTimestamp());
                timer.Start(clock.GetTimestamp(), RequestPhase.IoWait);
                timer.Mark(clock.GetTimestamp(), RequestPhase.Encode);
                timer.Mark(clock.GetTimestamp(), RequestPhase.IoWait);
                var dispatched = clock.GetTimestamp() + v; // stands for the read the attempt latency already makes
                timer.Mark(dispatched, RequestPhase.Net);
                timer.Mark(dispatched + 100, RequestPhase.IoWait);
                var completing = clock.GetTimestamp();
                timer.End(completing);
                timer.AddServer(50 + (v & 0xFF));
                recorder.Record(RequestPhase.User,
                    (long) ((clock.GetTimestamp() - completing) * 1_000_000.0 / frequency));
                recorder.Record(timer.Finish(timer.LastEnd, frequency));
            });
        }

        /// <summary>The sampling decision, with 1 in 100 timed.</summary>
        [Benchmark(OperationsPerInvoke = PerThread)]
        public void ShouldTimeOneInHundred()
        {
            var collector = new PeriodicStatsCollector(TimeProvider.System, 100);
            Run((_, _) => collector.ShouldTime());
        }
    }
}
