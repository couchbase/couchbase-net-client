using Couchbase.Grpc.Protocol.Shared;
using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using Couchbase.Core.Diagnostics.Tracing;
using Couchbase.FitPerformer.Workload;
using Couchbase.FitPerformer.Workload.Streams;
using Counter = Couchbase.FitPerformer.Workload.Counter;

namespace Couchbase.FitPerformer
{
    class HorizontalScalingThread
    {
        public static async Task PerformCommandsAsync(Grpc.Protocol.Run.HorizontalScaling perThread, Func<Couchbase.Grpc.Protocol.Run.Result, Task> writeToChannel, Counters counters, Utils.ClusterConnection connection, string runId, StreamOwner streamOwner, ConcurrentDictionary<string, IRequestSpan> spans)
        {
            foreach (var workload in perThread.Workloads)
            {
                switch (workload.WorkloadCase)
                {
                    case Grpc.Protocol.Run.Workload.WorkloadOneofCase.Sdk:
                        await PerformSdkWorkloadAsync(workload.Sdk, writeToChannel, counters, connection, runId, streamOwner, spans).ConfigureAwait(false);
                        break;
                    case Grpc.Protocol.Run.Workload.WorkloadOneofCase.Transaction:
                        await PerformTransactionWorkloadAsync(workload.Transaction, writeToChannel, counters, connection).ConfigureAwait(false);
                        break;
                    default:
                        throw new NotSupportedException($"{workload.WorkloadCase} workloads are not supported.");
                }
            }
        }

        private static async Task PerformSdkWorkloadAsync(Grpc.Protocol.Sdk.Workload workload, Func<Couchbase.Grpc.Protocol.Run.Result, Task> writeToChannel, Counters counters, Utils.ClusterConnection connection, string runId, StreamOwner streamOwner, ConcurrentDictionary<string, IRequestSpan> spans)
        {
            var bounds = GetBounds(workload.Bounds, counters, workload.Command.Count);

            for (var executed = 0; bounds.CanExecute(); executed++)
            {
                var next = workload.Command[executed % workload.Command.Count];

                var result = await SdkCommandExecutor.RunCommand(next, counters, connection, writeToChannel, runId, streamOwner, spans).ConfigureAwait(false);
                await writeToChannel.Invoke(result);
            }
        }

        private static async Task PerformTransactionWorkloadAsync(Grpc.Protocol.Transactions.Workload workload, Func<Couchbase.Grpc.Protocol.Run.Result, Task> writeToChannel, Counters counters, Utils.ClusterConnection connection)
        {
            var executor = new TransactionCommandExecutor(workload.PerformanceMode, counters, connection);
            var bounds = GetBounds(workload.Bounds, counters, workload.Command.Count);

            for (var executed = 0; bounds.CanExecute(); executed++)
            {
                var next = workload.Command[executed % workload.Command.Count];

                var result = await executor.RunAsync(next).ConfigureAwait(false);
                await writeToChannel.Invoke(result).ConfigureAwait(false);
            }
        }

        private static BoundsExecutor GetBounds(Bounds bounds, Counters counters, int nCommands)
        {
            if (bounds == null || bounds.BoundsCase == Bounds.BoundsOneofCase.None)
            {
                return new BoundsCounterBased(new Counter(nCommands));
            }
            if (bounds.BoundsCase == Bounds.BoundsOneofCase.Counter)
            {
                var counter = counters.GetCounter(bounds.Counter);
                return new BoundsCounterBased(counter);
            }
            if (bounds.BoundsCase == Bounds.BoundsOneofCase.CounterEq)
            {
                var counter = counters.GetCounter(bounds.CounterEq);
                return new BoundsCounterEquals(counter);
            }
            if (bounds.BoundsCase == Bounds.BoundsOneofCase.ForTime)
            {
                return new BoundsForTime(bounds.ForTime.Seconds);
            }

            throw new NotSupportedException();

        }
    }
}