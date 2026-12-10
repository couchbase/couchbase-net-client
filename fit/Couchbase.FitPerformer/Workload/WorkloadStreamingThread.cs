using System;
using Grpc.Core;
using System.Threading;
using System.Collections.Generic;
using System.Threading.Channels;
using System.Threading.Tasks;

public class WorkloadStreamingThread
{
    // How long results gather before a batch is sent. The driver keeps a 10 second buffer to permit batching (see
    // run.config.proto). At 100k ops/s a batch of 1000 is full in 10 ms, so a gRPC message carries a full batch, not
    // the few results that are ready at an instant.
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(10);

    /// <summary>
    /// Sends the results to the driver until the channel is completed and empty, so that no result is lost.
    /// </summary>
    public static async Task ConsumeResultsAsync(
        IServerStreamWriter<Couchbase.Grpc.Protocol.Run.Result> responseStream,
        Couchbase.Grpc.Protocol.Run.Config runConfig,
        CancellationToken token,
        ChannelReader<Couchbase.Grpc.Protocol.Run.Result> reader)
    {

        Serilog.Log.Debug("Result streaming started with config {Config}", runConfig);

        try
        {
            if (runConfig?.StreamingConfig is { HasBatchSize: true })
            {
                await ConsumeBatchModeAsync(responseStream, runConfig.StreamingConfig.BatchSize, reader, token)
                    .ConfigureAwait(false);
            }
            else
            {
                await ConsumeSingleItemModeAsync(responseStream, reader, token)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            Serilog.Log.Information("Streaming operation was cancelled");
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Unexpected error in result streaming");
            throw;
        }
        finally
        {
            Serilog.Log.Debug("Finished results streaming");
        }
    }

    private static async Task ConsumeBatchModeAsync(
        IServerStreamWriter<Couchbase.Grpc.Protocol.Run.Result> responseStream,
        int batchSize,
        ChannelReader<Couchbase.Grpc.Protocol.Run.Result> reader,
        CancellationToken token)
    {
        var batch = new List<Couchbase.Grpc.Protocol.Run.Result>(batchSize);

        // False once the channel is completed and empty.
        while (await reader.WaitToReadAsync(token).ConfigureAwait(false))
        {
            // While the reader waits here, and not on the channel, a new result does not wake it.
            await Task.Delay(FlushInterval, token).ConfigureAwait(false);

            while (reader.TryRead(out var item))
            {
                batch.Add(item);
                if (batch.Count == batchSize)
                {
                    await SendBatchAsync(responseStream, batch).ConfigureAwait(false);
                }
            }

            if (batch.Count > 0)
            {
                await SendBatchAsync(responseStream, batch).ConfigureAwait(false);
            }
        }
    }

    // WriteAsync completes when gRPC has taken the message, so a slow driver slows the reader: that is the flow control.
    private static async Task SendBatchAsync(
        IServerStreamWriter<Couchbase.Grpc.Protocol.Run.Result> responseStream,
        List<Couchbase.Grpc.Protocol.Run.Result> batch)
    {
        var batchedResult = new Couchbase.Grpc.Protocol.Run.Result
        {
            Batched = new Couchbase.Grpc.Protocol.Run.BatchedResult
            {
                Result = { batch }
            }
        };
        await responseStream.WriteAsync(batchedResult, CancellationToken.None).ConfigureAwait(false);
        batch.Clear();
    }

    private static async Task ConsumeSingleItemModeAsync(
        IServerStreamWriter<Couchbase.Grpc.Protocol.Run.Result> responseStream,
        ChannelReader<Couchbase.Grpc.Protocol.Run.Result> reader,
        CancellationToken token)
    {
        while (await reader.WaitToReadAsync(token).ConfigureAwait(false))
        {
            while (reader.TryRead(out var item))
            {
                await responseStream.WriteAsync(item, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }
}
