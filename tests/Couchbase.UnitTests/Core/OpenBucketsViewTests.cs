#nullable enable
using System.Collections.Concurrent;
using Couchbase.Core;
using Moq;
using Xunit;

namespace Couchbase.UnitTests.Core;

public class OpenBucketsViewTests
{
    [Fact]
    public void TryGet_FindsAnOpenBucketByName()
    {
        var bucket = new Mock<BucketBase>().Object;
        var buckets = new ConcurrentDictionary<string, BucketBase> { ["default"] = bucket };
        var view = new OpenBucketsView(buckets);

        Assert.True(view.TryGet("default", out var found));
        Assert.Same(bucket, found);
        Assert.False(view.TryGet("other", out _));
    }

    [Fact]
    public void IsEmpty_FollowsTheDictionary()
    {
        var buckets = new ConcurrentDictionary<string, BucketBase>();
        var view = new OpenBucketsView(buckets);

        Assert.True(view.IsEmpty);

        buckets["default"] = new Mock<BucketBase>().Object;
        Assert.False(view.IsEmpty);

        buckets.TryRemove("default", out _);
        Assert.True(view.IsEmpty);
    }

    [Fact]
    public void Snapshot_DoesNotSeeABucketAddedLater()
    {
        var first = new Mock<BucketBase>().Object;
        var buckets = new ConcurrentDictionary<string, BucketBase> { ["first"] = first };
        var view = new OpenBucketsView(buckets);

        var snapshot = view.Snapshot();
        buckets["second"] = new Mock<BucketBase>().Object;

        Assert.Same(first, Assert.Single(snapshot));
    }
}
