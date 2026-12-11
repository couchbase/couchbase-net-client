# Config handling harness

## What this branch is

The branch `emilienbev/config-harness` holds a fake Couchbase cluster that runs inside the unit test process.
Tests drive the real SDK against it through scale out, scale in, failover, recovery, config pushes and slow or dead hosts.
The SDK timers run on a stepped clock, and the test moves the clock forward.
It was built for the config handling epic NCBC-4387 (SDK 3.11.0), and every bug of that epic was first shown as a failing test here.

The branch does not merge into `master`.
Its tests wait on real time in some places and fail now and then.
A full run takes about 2 minutes.
It carries about 38,000 lines of captured cluster map JSON and a recorder tool for live clusters.
The unit tests of each fix are on `master` and run on CI.
This branch is the deeper check that you run by hand when config handling changes.

## When to use it

Rebase and run it before and after a change to config handling.
That covers bootstrap, config fetch and push, the node lists of the cluster and the buckets, connection pools on a topology change, and rebootstrap.
Run it before the change to get a baseline, and after the change to see what moved.

## What is on it

| Part | Folder | What it does |
| --- | --- | --- |
| Library | `tests/Couchbase.Test.Common/Configuration` | `ConfigHarness`, `FakeClusterServer`, the map builders, the cluster model and the scenario API. |
| Tests | `tests/Couchbase.UnitTests/Core/Configuration/Harness` | 12 test classes, 375 test cases. |
| Captured maps | `tests/Couchbase.Test.Common/Configuration/Profiles` | Three profiles (`capella-public`, `capella-privatelink`, `docker`) from real clusters. Each has `profile.json`, `profile.md` and example maps. |
| Benchmarks | `tests/Couchbase.LoadTests/Core/Configuration` | BenchmarkDotNet runs for config parse, compare, update, the handler and push storms. |
| Recorder | `tests/Couchbase.ConfigRecorder` | A console tool that records the maps of a live cluster and reduces them to a profile. |

The captured maps hold no real host name, IP address or cluster id.
The recorder replaces them with values such as `node-0.example.com` before it writes a profile.

The branch also changes a few files that exist on `master`.
It moves `SteppableClock` and `AsyncCounter` from `Couchbase.UnitTests.Helpers` to `Couchbase.Test.Common.Utils`, and it changes nine unit test files to match, mostly their `using` line.
It also adds an `InternalsVisibleTo` line for the recorder in `src/Couchbase/AssemblyInfo.cs`.
A small change to `master` is planned to move the clock there too, and then this paragraph can go.

## Bring it up to date

Get the branch the first time.

```sh
git fetch origin
git switch emilienbev/config-harness
```

If you have an old local copy and no local work on it, reset it to the pushed head first.

```sh
git fetch origin
git reset --hard origin/emilienbev/config-harness
```

Rebase it onto `master`, build, run the harness tests, then push.

```sh
git fetch origin
git rebase origin/master
dotnet build tests/Couchbase.UnitTests/Couchbase.UnitTests.csproj -f net8.0
dotnet test tests/Couchbase.UnitTests/Couchbase.UnitTests.csproj -f net8.0 --no-build --filter "FullyQualifiedName~Core.Configuration.Harness"
git push --force-with-lease origin emilienbev/config-harness
```

The branch is rebased and not merged, so each push after a rebase is a force push with lease.

Two things usually break after a rebase.

- The harness calls SDK internals, for example the node factory, the connection pool, the config handler and `ClusterContext`. When `master` changes one of them, the build of `Couchbase.Test.Common` fails. Fix the harness to follow the new SDK code. Look in `ConfigHarness.cs` and `FakeClusterServer.cs` first.
- A new unit test on `master` that uses `SteppableClock` or `AsyncCounter` still has `using Couchbase.UnitTests.Helpers;`. The build fails until you change it to `using Couchbase.Test.Common.Utils;`. When `master` edits `tests/Couchbase.UnitTests/Helpers/SteppableClock.cs`, the rebase stops on that file. Keep it deleted and port the change into `tests/Couchbase.Test.Common/Utils/SteppableClock.cs`.

## Run it

Run every harness test from the repository root.

```sh
dotnet test tests/Couchbase.UnitTests/Couchbase.UnitTests.csproj -f net8.0 --filter "FullyQualifiedName~Core.Configuration.Harness"
```

It runs 375 tests in about 2 minutes on a Mac when the model sequences pass. Read the next part for today.
22 tests take 10 to 28 s each and hold most of the time.
They are the model sequences in `ScenarioTests`, `ClusterModelTests`, `FailoverModelTests`, `LeavingNodeTests` and `PrivateLinkTests`.
311 tests take less than 1 s each.

Run one class or one test with a longer filter.

```sh
dotnet test tests/Couchbase.UnitTests/Couchbase.UnitTests.csproj -f net8.0 --filter "FullyQualifiedName~Harness.ConfigPushTests"
dotnet test tests/Couchbase.UnitTests/Couchbase.UnitTests.csproj -f net8.0 --filter "FullyQualifiedName~Harness.ConfigPushTests.FullPush_AppliesMap"
```

The harness builds for .NET Framework 4.8, but it has never run on it or on Windows.

## Read the result

These tests in `ConfigHandlingBugTests` fail on purpose on today's `master`.
They have no skip marker.

| Test | Why it fails |
| --- | --- |
| `ExternalNetwork_BucketMapWithNodeMissingAlternateAddress_IsApplied` | Open bug NCBC-4421. Network choice and alternate addresses do not follow RFC 39. |
| The six `NCBC4422_` tests | Open bug NCBC-4422. The SDK routes a push by the owner of the connection and not by its key, asks for the full push, asks for the known version fetch only with push on, loses a push that comes during the connection setup, and keeps a pushed version that no node serves. |

The fake server sends a cluster map push to bucket connections too, like a real server.
Until NCBC-4422 is fixed, the bucket refresher takes that version as its own and then drops the bucket push of the same version.
Its retry 10 ms later finds the bucket map, but the model check does not move the clock while it waits for a push.
So most model sequences in `ScenarioTests`, `ClusterModelTests`, `FailoverModelTests`, `LeavingNodeTests` and `PrivateLinkTests` fail too, and a full run takes about 10 minutes.

For any other failure, do these steps in order.

1. Run the failed test alone with the single test filter. A test that failed because of real time passes when it runs alone.
2. Look at whether the test waits on real time. The harness uses real time in three places. It polls to check that the SDK went quiet (5 ms step, 10 s limit). The requests that a node sends for itself (connect, select bucket, config fetch) time out on real time. A few tests run on `TimeProvider.System`. A quiet check that runs out throws a `TimeoutException` that says the pipeline "did not go quiet" or the handler "did not drain".
3. If the test fails alone and again on a second run, treat it as a real finding. Compare with the same test on the branch before your change.

On a loaded machine, up to 13 percent of full runs had one unexpected failure in a loop of 200 runs.
On an idle machine it is rare.

## Write a new test

There are two entry points.

- The scenario API (`Scenario.On(...)`) plays cluster steps on a model and checks the SDK buckets against the model after each change. Use `ScenarioTests.HardFailoverThenDeltaRecovery_FollowsEveryVersion` as the model.
- `ConfigHarness.Create(...)` gives direct control of the fake server, the maps and the clock. Use `ConfigPushTests.FullPush_AppliesMap` as the model.

This is `FullPush_AppliesMap` with some lines cut.
`GlobalMap`, `BucketMap`, `Rev` and `BucketName` come from `ConfigHarnessTests` through `using static`.
The fake server plays Server 7.6 and later by default. Only a server before 7.6 sends a full push, so the test asks for that release.

```csharp
await using var harness = ConfigHarness.Create(GlobalMap(), release: ServerRelease.Before76);
var bucket = await harness.OpenBucketAsync(BucketMap());
harness.Server.ClearFetches();

harness.Server.PushFull(Node1, BucketMap(11).VBuckets(1024, replicas: 2));
await harness.WaitForPublishedAsync(BucketName, Rev(11), Timeout);
await harness.DrainAsync();

Assert.Empty(harness.Server.Fetches);
Assert.Equal(Rev(11), harness.Bucket(BucketName).Version);
```

Move time with `AdvanceAsync` or `AdvanceUntilAsync`, and do not use `Task.Delay`.
Each step of the clock waits until the SDK goes quiet, so the test sees the state after the step.
The class docs of `ConfigHarness`, `ConnectionMode` and `Scenario` explain the details.

## Benchmarks and recorder

Run the config benchmarks from the repository root.

```sh
dotnet run -c Release -f net10.0 --project tests/Couchbase.LoadTests -- --filter '*Core.Configuration*' --job short
```

Add `--list flat` to see the benchmark names without a run.
The results go to `BenchmarkDotNet.Artifacts/results`.

The recorder connects to a live cluster with the SDK and records every cluster map the server sends while the cluster scales.
Its `reduce` command turns the recordings into a profile under `Profiles`.
Its `README.md` has the steps.
The recorder is not in the solution and targets net10.0.
It does not build today, as `Probe/NullConfigHandler.cs` lacks `IConfigHandler.Start()` and `IConfigHandler.StartHttpStreaming(string?)`.
Fix that before you record again.

## Rules for keeping the branch

- Never merge this branch into `master`.
- Rebase it onto `origin/master` and run it before and after each change to config handling.
- Push it with `--force-with-lease` after each rebase.
- A new config handling bug gets a failing test here first. The fix PR on `master` then adds a plain unit test that runs on CI.
