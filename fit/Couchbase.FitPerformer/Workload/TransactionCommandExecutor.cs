#nullable enable
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.FitPerformer.Utils;
using Couchbase.FitPerformer.Utils.Results;
using Couchbase.Grpc.Protocol.Transactions;
using Google.Protobuf.WellKnownTypes;

namespace Couchbase.FitPerformer.Workload;

/// <summary>
/// Runs the transactions of one transactions.Workload, one at a time.
/// </summary>
internal class TransactionCommandExecutor
{
    private readonly bool _performanceMode;
    private readonly Counters _counters;
    private readonly ClusterConnection _connection;
    private bool _failureLogged;

    public TransactionCommandExecutor(bool performanceMode, Counters counters, ClusterConnection connection)
    {
        _performanceMode = performanceMode;
        _counters = counters;
        _connection = connection;
    }

    /// <summary>
    /// Runs one transaction. A failure goes into the result and is not thrown, as the workload must continue after it.
    /// </summary>
    public async Task<Couchbase.Grpc.Protocol.Run.Result> RunAsync(TransactionCreateRequest request)
    {
        var transaction = new TwoWayTransaction(CancellationToken.None, _counters, _performanceMode);

        // The driver puts each result in a time bucket with these two, so a failure needs them also.
        var initiated = Timestamp.FromDateTime(DateTime.UtcNow);
        var start = Stopwatch.GetTimestamp();

        TransactionResult result;
        System.Exception? failure;
        try
        {
            result = await transaction.Run(_connection.Cluster.Transactions, request, _connection).ConfigureAwait(false);
            failure = transaction.Failure;
        }
        catch (System.Exception ex)
        {
            // A failed transaction returns a result. This is for an error outside it, such as a failed validation.
            result = TxnResultsUtil.CreateResult(null, ex);
            failure = ex;
        }

        var elapsedNanos = Stopwatch.GetElapsedTime(start).CalculateNanos();

        // Performance mode logs nothing else, and fit-cli only counts the failures. One is enough to find the cause, and
        // a log line for each would slow a run in which many fail.
        if (failure != null && !_failureLogged)
        {
            _failureLogged = true;
            Serilog.Log.Warning(failure, "A transaction failed. Later failures in this workload are not logged");
        }

        return new Couchbase.Grpc.Protocol.Run.Result
        {
            Initiated = initiated,
            ElapsedNanos = elapsedNanos,
            Transaction = result
        };
    }
}
