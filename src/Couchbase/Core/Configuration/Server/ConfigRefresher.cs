using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.Logging;
using Couchbase.Utils;
using Microsoft.Extensions.Logging;
using static Couchbase.Core.Configuration.Server.ConfigRefresher;

#nullable enable

namespace Couchbase.Core.Configuration.Server;

/// <summary>
/// The constants, helpers and types of <see cref="ConfigRefresher{TConfig}"/> that do not depend on the kind of config.
/// </summary>
internal static class ConfigRefresher
{
    // A node can be pushed a config version before the node asked for the config has it, and the server
    // then answers that it has nothing newer. The same version is not pushed again, so the loop asks again.
    internal const int MaxNullConfigRetries = 20;
    internal static readonly TimeSpan InitialNullConfigRetryDelay = TimeSpan.FromMilliseconds(10);
    internal static readonly TimeSpan MaxNullConfigRetryDelay = TimeSpan.FromMilliseconds(500);

    internal static readonly TimeSpan MinFetchTimeout = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan MaxFetchTimeout = TimeSpan.FromSeconds(5);

    // Delay rejects a longer sleep on .NET Framework. A loop with nothing due wakes up and sleeps again.
    internal static readonly TimeSpan MaxSleep = TimeSpan.FromMilliseconds(int.MaxValue);

    /// <summary>
    /// The timeout of a config fetch. It is the poll interval, kept between 1 and 5 seconds.
    /// </summary>
    internal static TimeSpan GetFetchTimeout(TimeSpan pollInterval) =>
        pollInterval < MinFetchTimeout ? MinFetchTimeout
        : pollInterval > MaxFetchTimeout ? MaxFetchTimeout
        : pollInterval;

    internal static TimeSpan GetNullConfigRetryDelay(int retry)
    {
        // Doubles from the initial delay up to the maximum. The shift is capped to avoid overflow.
        var ticks = InitialNullConfigRetryDelay.Ticks << Math.Min(retry, 20);
        return TimeSpan.FromTicks(Math.Min(ticks, MaxNullConfigRetryDelay.Ticks));
    }

    /// <summary>
    /// Counts the retries for one pushed version against one effective version. The count starts again when
    /// either version changes, because a config published by another handler moves the effective version,
    /// and the next attempt is then a new question for the server.
    /// </summary>
    internal struct NullConfigRetryTracker
    {
        private ConfigVersion _pushedVersion;
        private ConfigVersion? _effectiveVersion;

        public int Retries { get; private set; }

        public void Reset() => Retries = 0;

        public bool TryNextRetry(ConfigVersion pushedVersion, ConfigVersion? effectiveVersion, out TimeSpan delay)
        {
            if (!pushedVersion.Equals(_pushedVersion) || !Nullable.Equals(effectiveVersion, _effectiveVersion))
            {
                _pushedVersion = pushedVersion;
                _effectiveVersion = effectiveVersion;
                Retries = 0;
            }

            if (Retries >= MaxNullConfigRetries)
            {
                delay = TimeSpan.Zero;
                return false;
            }

            delay = GetNullConfigRetryDelay(Retries);
            Retries++;
            return true;
        }
    }
}

/// <summary>
/// Keeps one config up to date over KV. One background loop fetches the config from a random KV node when a poll is
/// due, and at once when the server pushes a newer version. Each fetch sends the version the client has, so a node
/// returns a config only when it has a newer one.
/// </summary>
/// <typeparam name="TConfig">The kind of config that this refresher fetches and publishes.</typeparam>
internal abstract partial class ConfigRefresher<TConfig> : IDisposable where TConfig : ConfigBase
{
    // Stands for no due time.
    private static readonly TimeSpan Never = TimeSpan.MaxValue;

    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenSource _disposeSource = new();
    private readonly object _lock = new();

    // Completed to wake the loop. The loop replaces it before it reads the requests, so it misses no request.
    private TaskCompletionSource<bool> _wakeUp = NewWakeUp();

    // Set to 1 by a push with no version, and taken by the loop.
    private int _refreshRequested;

    // The newest pushed version, or null after a give up or a rebootstrap. Pushes swap it with no lock.
    private PushedVersion? _latestPushed;

    // Guarded by _lock.
    private bool _pushedVersionsForgotten;
    private bool _started;
    private bool _disposed;

    // 1 while the loop runs code, 0 while it waits for a timer, a wake-up or a fetch reply, or after it ended.
    private int _loopRunning;
    private long _loopWakeUps;

    // Only the loop reads and writes these.
    private long _lastPoll;
    private NullConfigRetryTracker _retries;
    private ConfigVersion _handledPushedVersion;
    private ConfigVersion? _retryVersion;
    private long _retryFrom;
    private TimeSpan _retryDelay;

    protected ConfigRefresher(ClusterContext context, IConfigHandler configHandler, ILogger logger, Redactor redactor,
        TimeProvider timeProvider)
    {
        Context = context ?? throw new ArgumentNullException(nameof(context));
        ConfigHandler = configHandler ?? throw new ArgumentNullException(nameof(configHandler));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        Redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    protected ClusterContext Context { get; }

    protected IConfigHandler ConfigHandler { get; }

    protected Redactor Redactor { get; }

    /// <summary>
    /// The name of the config in logs.
    /// </summary>
    protected abstract string Name { get; }

    /// <summary>
    /// The nodes that serve the config. A fetch asks the live KV nodes among them that have had a connection.
    /// </summary>
    protected abstract IEnumerable<IClusterNode> Nodes { get; }

    /// <summary>
    /// The version of the config the client has, or null when it has none.
    /// </summary>
    protected abstract ConfigVersion? CurrentVersion { get; }

    /// <summary>
    /// The time from the last answer to the next poll.
    /// </summary>
    protected virtual TimeSpan PollInterval => Context.ClusterOptions.ConfigPollInterval;

    /// <summary>
    /// Whether the loop polls also with config polling off. Nodes that never connected push nothing, so without a poll
    /// no pass would find that their connects failed.
    /// </summary>
    protected virtual bool PollsWithPollingOff => false;

    /// <summary>
    /// Fetches the config from <paramref name="node"/>.
    /// </summary>
    /// <returns>The config, or null when the node has nothing newer than <paramref name="knownVersion"/>.</returns>
    protected abstract Task<TConfig?> FetchFromNodeAsync(IClusterNode node, ConfigVersion? knownVersion, TimeSpan timeout,
        CancellationToken token);

    /// <summary>
    /// Sends a fetched config that is newer than <see cref="CurrentVersion"/> to the config handler entry of its kind.
    /// </summary>
    protected abstract void Publish(TConfig config);

    /// <summary>
    /// Gets the config over HTTP streaming from now on, because KV does not serve it.
    /// </summary>
    protected abstract void StartHttpStreaming();

    /// <summary>
    /// Tells the context that every node failed to return the config.
    /// </summary>
    protected virtual void SignalRefreshFailed() => Context.SignalConfigRefreshFailed();

    /// <summary>
    /// Starts the loop. The first poll is due one poll interval later.
    /// </summary>
    public void Start()
    {
        CancellationToken token;
        lock (_lock)
        {
            if (_started || _disposed) return;
            _started = true;
            token = _disposeSource.Token;
        }

        // Without this, the tracing Activity that is current at bootstrap would be the parent of every fetch.
        var restoreFlow = !ExecutionContext.IsFlowSuppressed();
        if (restoreFlow)
        {
            ExecutionContext.SuppressFlow();
        }

        try
        {
            // Set before the loop is queued, so the time until it runs counts as running.
            MarkLoopRunning();
            _ = Task.Run(() => RunAsync(token));
        }
        finally
        {
            if (restoreFlow)
            {
                ExecutionContext.RestoreFlow();
            }
        }
    }

    /// <summary>
    /// Wakes the loop to compute the next poll again, because the new config can have a shorter poll interval.
    /// </summary>
    internal void Reschedule() => WakeUp();

    /// <summary>
    /// The cluster nodes changed. With polling off the loop can sleep with no due time, so this wakes it when
    /// <see cref="PollsWithPollingOff"/> now asks for polls.
    /// </summary>
    internal void NodesChanged()
    {
        if (!IsPollingOn(PollInterval) && PollsWithPollingOff)
        {
            WakeUp();
        }
    }

    /// <summary>
    /// Whether a wake-up is set that the loop has not taken yet.
    /// </summary>
    internal bool HasPendingWakeUp => Volatile.Read(ref _wakeUp).Task.IsCompleted;

    /// <summary>
    /// Whether the loop runs code now. It is false while the loop waits for a timer, a wake-up or a fetch reply, and
    /// after the loop ended. A test on a manual clock moves the clock only while every loop waits, so that a pass does
    /// not end at a later clock time than the one at which it started.
    /// </summary>
    internal bool IsLoopRunning => Volatile.Read(ref _loopRunning) != 0;

    /// <summary>
    /// How many times the loop started to run code. It grows by one at the start and after each wait.
    /// </summary>
    internal long LoopWakeUps => Interlocked.Read(ref _loopWakeUps);

    private void MarkLoopRunning()
    {
        Volatile.Write(ref _loopRunning, 1);
        Interlocked.Increment(ref _loopWakeUps);
    }

    private void MarkLoopWaiting() => Volatile.Write(ref _loopRunning, 0);

    /// <summary>
    /// Whether <see cref="Start"/> started the loop.
    /// </summary>
    internal bool IsStarted
    {
        get
        {
            lock (_lock)
            {
                return _started;
            }
        }
    }

    /// <summary>
    /// Fetches the config now because the server has <paramref name="version"/>, for example after a config push.
    /// A version at or below the current one, or at or below the newest pushed version, is skipped. While no node
    /// returns the version, the loop asks again with a backoff, up to <see cref="MaxNullConfigRetries"/> times, and
    /// then forgets it.
    /// </summary>
    /// <remarks>
    /// Runs on the read loop of each KV connection that gets a push, and most pushes are duplicates, so it takes no
    /// lock.
    /// </remarks>
    public void RequestRefresh(ConfigVersion version)
    {
        LogServerPushedVersion(Redactor.SystemData(Name), version);
        PushedVersion? pushed = null;
        var latest = Volatile.Read(ref _latestPushed);
        while (true)
        {
            if (latest is not null && version <= latest.Version)
            {
                LogSkippingPushedVersion(Redactor.SystemData(Name), version, latest.Version);
                return;
            }

            if (CurrentVersion is { } current && version <= current)
            {
                LogSkippingPushedVersion(Redactor.SystemData(Name), version, current);
                return;
            }

            pushed ??= new PushedVersion(version);
            var seen = Interlocked.CompareExchange(ref _latestPushed, pushed, latest);
            if (ReferenceEquals(seen, latest))
            {
                break;
            }

            latest = seen;
        }

        WakeUp();
    }

    /// <summary>
    /// Fetches the config at once because the server says it changed but gives no version. The pass ends at the first
    /// node that answers and is not retried. Requests that come while a pass runs give one more pass.
    /// </summary>
    public void RequestRefresh()
    {
        LogServerPushedNoVersion(Redactor.SystemData(Name));
        Volatile.Write(ref _refreshRequested, 1);
        WakeUp();
    }

    /// <summary>
    /// Forgets the pushed versions after a rebootstrap. The rebootstrap can move to a cluster with lower
    /// revisions, and a push from that cluster must not be skipped because the old cluster pushed a higher version.
    /// A push at or below the current version is still skipped.
    /// </summary>
    internal void ForgetPushedVersions()
    {
        lock (_lock)
        {
            Volatile.Write(ref _latestPushed, null);
            _pushedVersionsForgotten = true;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }

        // Ends a fetch or a sleep in progress, and the loop leaves.
        _disposeSource.Cancel();
        _disposeSource.Dispose();
    }

    private async Task RunAsync(CancellationToken token)
    {
        _lastPoll = _timeProvider.GetTimestamp();
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var wakeUp = RenewWakeUp();
                try
                {
                    await RunOnceAsync(wakeUp, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not DocumentNotFoundException && !token.IsCancellationRequested)
                {
                    // The loop must go on. The wait stops a repeated error from spinning it.
                    LogRefreshFailed(ex, Redactor.SystemData(Name));
                    await SleepAsync(wakeUp, OrDefault(Context.ClusterOptions.ConfigPollInterval), token)
                        .ConfigureAwait(false);
                }
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
        }
        catch (DocumentNotFoundException)
        {
            LogSwitchingToHttpStreaming(Redactor.SystemData(Name));
            StartHttpStreaming();
        }
        finally
        {
            MarkLoopWaiting();
        }

        LogLoopExited(Redactor.SystemData(Name));
    }

    /// <summary>
    /// Sleeps until the next fetch is due or a request comes, or runs one fetch pass. The pass publishes each newer
    /// config it fetches, and then this method tracks the pushed version.
    /// </summary>
    private async Task RunOnceAsync(Task wakeUp, CancellationToken token)
    {
        var latestPushed = GetLatestPushed();
        var currentVersion = CurrentVersion;
        var pendingVersion = GetPendingVersion(latestPushed, currentVersion);

        var pollInterval = PollInterval;
        var untilPoll = IsPollingOn(pollInterval)
            ? pollInterval - _timeProvider.GetElapsedTime(_lastPoll)
            : PollsWithPollingOff
                ? OrDefault(pollInterval) - _timeProvider.GetElapsedTime(_lastPoll)
                : Never;
        var untilRetry = GetTimeUntilRetry(pendingVersion);
        var pollDue = untilPoll <= TimeSpan.Zero;
        var pushDue = untilRetry <= TimeSpan.Zero;

        // Taken after the loop renewed its wake-up, so a request that comes later wakes the next turn.
        var refreshDue = Interlocked.Exchange(ref _refreshRequested, 0) != 0;
        if (!pollDue && !pushDue && !refreshDue)
        {
            await SleepAsync(wakeUp, untilPoll < untilRetry ? untilPoll : untilRetry, token).ConfigureAwait(false);
            return;
        }

        var kvNodes = Nodes.Where(node => node.HasKv).ToList();
        var liveNodes = kvNodes.Where(node => !node.IsDead).ToList();

        // A node that never had a connection cannot answer, so it is not asked. It counts as a failed fetch once its
        // connect has failed. While it is still in its first attempt, the pass cannot fail.
        // A node that had a connection and lost it is asked, and its failed fetch counts.
        var nodes = liveNodes.Where(node => !node.IsAwaitingFirstConnection).ToList().Shuffle();
        var failedFirstConnects = 0;
        var firstAttempts = 0;
        foreach (var node in liveNodes)
        {
            if (node.IsAwaitingFirstConnection)
            {
                if (node.HasFailedFirstConnect)
                {
                    failedFirstConnects++;
                }
                else
                {
                    firstAttempts++;
                }
            }
        }

        if (refreshDue && !pushDue && !pollDue)
        {
            // A pushed version that waits for its retry delay keeps its retries for its own turn.
            pendingVersion = null;
        }

        if (pollDue)
        {
            // Restarted here as well, so a poll that gets no answer waits a full interval before the next one.
            _lastPoll = _timeProvider.GetTimestamp();
            if (!pushDue && !refreshDue && !ShouldPoll(nodes))
            {
                LogPollSkipped(Redactor.SystemData(Name));
                return;
            }
        }

        if (kvNodes.Count == 0)
        {
            // No node has KV yet. The cluster refresher, for one, starts before the bootstrap adds its nodes. The pass
            // asks nothing and signals nothing.
            LogNoKvNodes(Redactor.SystemData(Name));
        }
        else if (liveNodes.Count == 0)
        {
            // Every node is dead, which counts as every fetch failing.
            LogNoLiveKvNodes(Redactor.SystemData(Name));
            SignalRefreshFailed();
        }
        else if (nodes.Count == 0 && firstAttempts > 0)
        {
            // The pass asks no node. A pushed version still goes through the retry delays below, so the loop does not spin.
            LogNoConnectedKvNodes(Redactor.SystemData(Name), firstAttempts);
        }

        var (answered, config) = await FetchAsync(nodes, failedFirstConnects, firstAttempts, currentVersion,
            pendingVersion, token).ConfigureAwait(false);
        if (answered)
        {
            _lastPoll = _timeProvider.GetTimestamp();
        }

        // A pending version comes from latestPushed, so it is not null here.
        if (pendingVersion is not null)
        {
            TrackPushedVersion(latestPushed!, currentVersion, config);
        }

        // The pass has published the config if it is newer than the current one, which leaves only an older config to
        // report.
        if (config is not null && currentVersion is not null && config.ConfigVersion <= currentVersion
            && pendingVersion is { } pushed && config.ConfigVersion < pushed)
        {
            LogFetchedConfigOlder(Redactor.SystemData(Name), config.ConfigVersion, pushed);
        }
    }

    /// <summary>
    /// Asks the nodes in turn until one answers. While a pushed version is pending, the pass goes on until a node
    /// returns that version, because the node that pushed it can be ahead of the others. Each fetched config that is
    /// newer than <paramref name="currentVersion"/> and than the configs fetched before it in this pass is published at
    /// once. Each next node is asked for a config newer than the newest one fetched so far.
    /// </summary>
    /// <remarks>
    /// Each of <paramref name="failedFirstConnects"/> is a node not asked whose first connect failed, and it counts as
    /// a failed fetch. Each of <paramref name="firstAttempts"/> is a node not asked that is still in its first connect
    /// attempt. The pass signals a failed refresh when no node answered, at least one fetch failed, and no node is
    /// still in its first connect attempt. The pass switches to HTTP streaming only when every live KV node was asked
    /// and each answered KeyNotFound.
    /// </remarks>
    /// <returns>Whether a node answered, and the newest config the nodes returned.</returns>
    private async Task<(bool Answered, TConfig? Config)> FetchAsync(List<IClusterNode> nodes,
        int failedFirstConnects, int firstAttempts, ConfigVersion? currentVersion, ConfigVersion? pendingVersion,
        CancellationToken token)
    {
        var timeout = GetFetchTimeout(Context.ClusterOptions.ConfigPollInterval);
        TConfig? newest = null;
        var behind = 0;
        var failed = 0;
        var keyNotFound = 0;
        foreach (var node in nodes)
        {
            // A config published earlier in this pass can remove a node that is later in the list. A dead node is not
            // asked and counts as a failed fetch.
            if (node.IsDead)
            {
                failed++;
                continue;
            }

            TConfig? config;
            try
            {
                var knownVersion = newest?.ConfigVersion ?? currentVersion;
                LogFetching(Redactor.SystemData(Name), Redactor.SystemData(node.EndPoint), knownVersion);
                config = await WaitForFetchAsync(FetchFromNodeAsync(node, knownVersion, timeout, token))
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                // The switch needs KeyNotFound from every live KV node, which means a node not asked in this pass blocks
                // it and the answer counts as a failed fetch.
                if (ex is DocumentNotFoundException && ++keyNotFound == nodes.Count
                    && failedFirstConnects == 0 && firstAttempts == 0)
                {
                    // KV does not serve the config, so the loop ends and switches to HTTP streaming.
                    throw;
                }

                // A failed node does not end the pass, so the next node can still answer.
                failed++;
                LogConfigFetchFailed(ex, Redactor.SystemData(Name), Redactor.SystemData(node.EndPoint));
                continue;
            }

            if (config is not null && (newest is null || config.ConfigVersion > newest.ConfigVersion))
            {
                // The version the client has: the newest config this pass published, or the one it started from.
                var clientVersion = newest is not null && (currentVersion is null || newest.ConfigVersion > currentVersion)
                    ? newest.ConfigVersion
                    : currentVersion;
                newest = config;

                // A lagging node can return a config between the current and the pushed version. It is published
                // at once, as the next node can take up to the fetch timeout to answer.
                if (currentVersion is null || config.ConfigVersion > currentVersion)
                {
                    LogConfigPublished(Redactor.SystemData(Name), config.ConfigVersion, clientVersion);
                    Publish(config);
                }
            }

            if (pendingVersion is null || newest?.ConfigVersion >= pendingVersion)
            {
                return (true, newest);
            }

            behind++;
        }

        if (failed + failedFirstConnects > 0 && failed == nodes.Count)
        {
            if (firstAttempts == 0)
            {
                LogAllNodesFailed(Redactor.SystemData(Name), failed, failedFirstConnects);
                SignalRefreshFailed();
            }
            else
            {
                LogRefreshFailureHeldBack(Redactor.SystemData(Name), firstAttempts);
            }
        }

        if (pendingVersion is { } version)
        {
            LogPushedVersionNotFound(Redactor.SystemData(Name), version, currentVersion, behind, failed);
        }

        return (behind > 0, newest);
    }

    /// <summary>
    /// After a pass for a pushed version, marks the version done, sets when to ask again, or forgets the version after
    /// the last retry.
    /// </summary>
    private void TrackPushedVersion(PushedVersion pushed, ConfigVersion? currentVersion, TConfig? fetched)
    {
        var pending = pushed.Version;
        if (fetched?.ConfigVersion >= pending)
        {
            MarkPushedVersionHandled(pending);
        }
        else if (_retries.TryNextRetry(pending, currentVersion, out var delay))
        {
            LogRetryingPushedVersion(Redactor.SystemData(Name), pending, _retries.Retries, delay);
            _retryVersion = pending;
            _retryFrom = _timeProvider.GetTimestamp();
            _retryDelay = delay;
        }
        else
        {
            LogGaveUpOnPushedVersion(Redactor.SystemData(Name), pending, _retries.Retries);

            // Both marks are dropped together, so a later push below this version is fetched and this version is not
            // asked for again until it is pushed again. A newer push that came during the pass stays and is fetched on
            // the next turn. A push at or below this version that came just before the clear is skipped, and the
            // next push or poll repairs it.
            Interlocked.CompareExchange(ref _latestPushed, null, pushed);
            MarkPushedVersionHandled(default);
        }
    }

    private void MarkPushedVersionHandled(ConfigVersion version)
    {
        _handledPushedVersion = version;
        _retryVersion = null;
        _retries.Reset();
    }

    /// <summary>
    /// The pushed version the loop still has to fetch. Null when the client has it, or the loop is done with it.
    /// </summary>
    private ConfigVersion? GetPendingVersion(PushedVersion? latestPushed, ConfigVersion? currentVersion) =>
        latestPushed?.Version is { } pushed && pushed > _handledPushedVersion && !(currentVersion >= pushed)
            ? pushed
            : null;

    /// <summary>
    /// Zero for a pushed version not asked for yet, so it is fetched at once.
    /// </summary>
    private TimeSpan GetTimeUntilRetry(ConfigVersion? pendingVersion)
    {
        if (pendingVersion is not { } pending)
        {
            return Never;
        }

        return _retryVersion == pending
            ? _retryDelay - _timeProvider.GetElapsedTime(_retryFrom)
            : TimeSpan.Zero;
    }

    /// <summary>
    /// With push config on, the server pushes each config change, so a poll only looks for a change it missed.
    /// With no node to ask, nothing pushes.
    /// </summary>
    private bool ShouldPoll(List<IClusterNode> nodes) =>
        Context.ClusterOptions.Experiments.EnablePollingWithPushConfig
        || nodes.Count == 0
        || nodes.Any(node => node.ServerFeatures?.ClustermapChangeNotificationBrief != true);

    /// <summary>
    /// After <see cref="ForgetPushedVersions"/>, also drops the marks the loop keeps for pushed versions.
    /// </summary>
    private PushedVersion? GetLatestPushed()
    {
        lock (_lock)
        {
            // The loop drops them itself. A pass that runs during the reset marks its old version when it ends.
            if (_pushedVersionsForgotten)
            {
                _pushedVersionsForgotten = false;
                MarkPushedVersionHandled(default);
            }

            return Volatile.Read(ref _latestPushed);
        }
    }

    // Polling is off for an interval of zero or less, InfiniteTimeSpan included, since a poll would be due every turn.
    private bool IsPollingOn(TimeSpan pollInterval) =>
        Context.ClusterOptions.EnableConfigPolling && pollInterval > TimeSpan.Zero;

    /// <summary>
    /// The poll interval, or the default one when it is zero or less.
    /// </summary>
    private static TimeSpan OrDefault(TimeSpan pollInterval) =>
        pollInterval > TimeSpan.Zero ? pollInterval : ClusterOptions.DefaultConfigPollInterval;

    private async Task SleepAsync(Task wakeUp, TimeSpan duration, CancellationToken token)
    {
        using var sleepSource = CancellationTokenSource.CreateLinkedTokenSource(token);
        var sleep = _timeProvider.Delay(duration < MaxSleep ? duration : MaxSleep, sleepSource.Token);
        MarkLoopWaiting();
        try
        {
            await Task.WhenAny(wakeUp, sleep).ConfigureAwait(false);
        }
        finally
        {
            MarkLoopRunning();
        }

        // Drops the timer when a request ended the sleep.
        sleepSource.Cancel();
    }

    /// <summary>
    /// Waits for a fetch that did not complete at once. The loop counts as waiting until the fetch completes.
    /// </summary>
    private async Task<TConfig?> WaitForFetchAsync(Task<TConfig?> fetch)
    {
        if (fetch.IsCompleted)
        {
            return await fetch.ConfigureAwait(false);
        }

        MarkLoopWaiting();
        try
        {
            return await fetch.ConfigureAwait(false);
        }
        finally
        {
            MarkLoopRunning();
        }
    }

    private Task RenewWakeUp()
    {
        var wakeUp = NewWakeUp();
        Volatile.Write(ref _wakeUp, wakeUp);
        return wakeUp.Task;
    }

    private void WakeUp() => Volatile.Read(ref _wakeUp).TrySetResult(true);

    private static TaskCompletionSource<bool> NewWakeUp() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // A reference to it is read and swapped whole. A ConfigVersion field read with no lock could mix two writes.
    private sealed class PushedVersion(ConfigVersion version)
    {
        public ConfigVersion Version { get; } = version;
    }

    [LoggerMessage(0, LogLevel.Debug, "New config {fetchedVersion} for {name}, the client had {currentVersion}")]
    private partial void LogConfigPublished(Redacted<string> name, ConfigVersion fetchedVersion, ConfigVersion? currentVersion);

    [LoggerMessage(1, LogLevel.Trace, "Skipping pushed version {pushedVersion} of {name}, the client has or asked for {knownVersion}")]
    private partial void LogSkippingPushedVersion(Redacted<string> name, ConfigVersion pushedVersion, ConfigVersion knownVersion);

    [LoggerMessage(2, LogLevel.Trace, "The server pushed version {pushedVersion} of {name}")]
    private partial void LogServerPushedVersion(Redacted<string> name, ConfigVersion pushedVersion);

    [LoggerMessage(19, LogLevel.Trace, "The server pushed a change of {name} with no version")]
    private partial void LogServerPushedNoVersion(Redacted<string> name);

    [LoggerMessage(3, LogLevel.Trace, "Fetching the config of {name} from {endpoint}, newer than {knownVersion}")]
    private partial void LogFetching(Redacted<string> name, Redacted<HostEndpointWithPort> endpoint, ConfigVersion? knownVersion);

    [LoggerMessage(4, LogLevel.Trace, "Skipping the poll of {name}, every node pushes config changes")]
    private partial void LogPollSkipped(Redacted<string> name);

    [LoggerMessage(5, LogLevel.Trace, "No node returned pushed version {pushedVersion} of {name}, the client has {currentVersion}, {behind} were behind and {failed} failed")]
    private partial void LogPushedVersionNotFound(Redacted<string> name, ConfigVersion pushedVersion, ConfigVersion? currentVersion, int behind, int failed);

    [LoggerMessage(6, LogLevel.Trace, "Asking again for pushed version {pushedVersion} of {name} in {delay}: retry {retry}")]
    private partial void LogRetryingPushedVersion(Redacted<string> name, ConfigVersion pushedVersion, int retry, TimeSpan delay);

    [LoggerMessage(7, LogLevel.Trace, "No KV node to fetch the config of {name} from")]
    private partial void LogNoKvNodes(Redacted<string> name);

    [LoggerMessage(8, LogLevel.Debug, "The config refresher of {name} stopped")]
    private partial void LogLoopExited(Redacted<string> name);

    [LoggerMessage(9, LogLevel.Debug, "Server returned an older config than was pushed for {name}, fetched {fetchedVersion}, pushed {pushedVersion}")]
    private partial void LogFetchedConfigOlder(Redacted<string> name, ConfigVersion fetchedVersion, ConfigVersion pushedVersion);

    [LoggerMessage(10, LogLevel.Warning, "No live KV node to fetch the config of {name} from")]
    private partial void LogNoLiveKvNodes(Redacted<string> name);

    [LoggerMessage(11, LogLevel.Warning, "No node returned pushed version {pushedVersion} of {name} after {retries} retries. Waiting for the next push or poll.")]
    private partial void LogGaveUpOnPushedVersion(Redacted<string> name, ConfigVersion pushedVersion, int retries);

    [LoggerMessage(12, LogLevel.Warning, "Fetching the config of {name} from {endpoint} failed")]
    private partial void LogConfigFetchFailed(Exception exception, Redacted<string> name, Redacted<HostEndpointWithPort> endpoint);

    [LoggerMessage(13, LogLevel.Warning, "Every node failed to return the config of {name}, {failedFetches} fetches failed and {failedConnects} nodes failed their first connect")]
    private partial void LogAllNodesFailed(Redacted<string> name, int failedFetches, int failedConnects);

    [LoggerMessage(15, LogLevel.Warning, "Refreshing the config of {name} failed")]
    private partial void LogRefreshFailed(Exception exception, Redacted<string> name);

    [LoggerMessage(17, LogLevel.Debug, "No KV node to fetch the config of {name} from, {connecting} nodes have not connected yet")]
    private partial void LogNoConnectedKvNodes(Redacted<string> name, int connecting);

    [LoggerMessage(18, LogLevel.Debug, "No node returned the config of {name}, but {connecting} nodes are still in their first connect, so the refresh does not count as failed")]
    private partial void LogRefreshFailureHeldBack(Redacted<string> name, int connecting);

    [LoggerMessage(16, LogLevel.Information, "KV does not serve the config of {name}, switching to HTTP streaming")]
    private partial void LogSwitchingToHttpStreaming(Redacted<string> name);
}

/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2026 Couchbase, Inc.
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
