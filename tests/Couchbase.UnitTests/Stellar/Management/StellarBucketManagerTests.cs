#if NETCOREAPP3_1_OR_GREATER
using System;
using Couchbase.Core.Exceptions;
using Couchbase.Management.Buckets;
using Couchbase.Protostellar.Admin.Bucket.V1;
using Couchbase.Stellar.Management.Buckets;
using Xunit;
using StorageBackend = Couchbase.Protostellar.Admin.Bucket.V1.StorageBackend;

namespace Couchbase.UnitTests.Stellar.Management;

public class StellarBucketManagerTests
{
    private static BucketSettings SettingsWithHistory() => new()
    {
        Name = "default",
        HistoryRetentionCollectionDefault = true,
        HistoryRetentionBytes = 2147483648,
        HistoryRetentionDuration = TimeSpan.FromDays(1)
    };

    [Fact]
    public void CreateRequest_Sends_History_Retention_Settings()
    {
        var request = StellarBucketManager.BuildCreateBucketRequest(SettingsWithHistory());

        Assert.True(request.HasHistoryRetentionCollectionDefault);
        Assert.True(request.HistoryRetentionCollectionDefault);
        Assert.True(request.HasHistoryRetentionBytes);
        Assert.Equal(2147483648UL, request.HistoryRetentionBytes);
        Assert.True(request.HasHistoryRetentionDurationSecs);
        Assert.Equal(86400U, request.HistoryRetentionDurationSecs);
    }

    [Fact]
    public void UpdateRequest_Sends_History_Retention_Settings()
    {
        var request = StellarBucketManager.BuildUpdateBucketRequest(SettingsWithHistory());

        Assert.True(request.HasHistoryRetentionCollectionDefault);
        Assert.True(request.HistoryRetentionCollectionDefault);
        Assert.True(request.HasHistoryRetentionBytes);
        Assert.Equal(2147483648UL, request.HistoryRetentionBytes);
        Assert.True(request.HasHistoryRetentionDurationSecs);
        Assert.Equal(86400U, request.HistoryRetentionDurationSecs);
    }

    [Fact]
    public void CreateRequest_Sends_Explicit_False_For_Collection_Default()
    {
        var request = StellarBucketManager.BuildCreateBucketRequest(new BucketSettings
        {
            Name = "default",
            HistoryRetentionCollectionDefault = false
        });

        Assert.True(request.HasHistoryRetentionCollectionDefault);
        Assert.False(request.HistoryRetentionCollectionDefault);
    }

    [Fact]
    public void Requests_Omit_History_Retention_Settings_That_Are_Not_Set()
    {
        var settings = new BucketSettings { Name = "default" };

        var create = StellarBucketManager.BuildCreateBucketRequest(settings);
        Assert.False(create.HasHistoryRetentionCollectionDefault);
        Assert.False(create.HasHistoryRetentionBytes);
        Assert.False(create.HasHistoryRetentionDurationSecs);

        var update = StellarBucketManager.BuildUpdateBucketRequest(settings);
        Assert.False(update.HasHistoryRetentionCollectionDefault);
        Assert.False(update.HasHistoryRetentionBytes);
        Assert.False(update.HasHistoryRetentionDurationSecs);
    }

    [Fact]
    public void ToBucketSettings_Reads_History_Retention_Settings()
    {
        var bucket = new ListBucketsResponse.Types.Bucket
        {
            BucketName = "default",
            StorageBackend = StorageBackend.Magma,
            HistoryRetentionCollectionDefault = false,
            HistoryRetentionBytes = ulong.MaxValue,
            HistoryRetentionDurationSecs = 3600
        };

        var settings = StellarBucketManager.ToBucketSettings(bucket);

        Assert.False(settings.HistoryRetentionCollectionDefault);
        Assert.Equal(ulong.MaxValue, settings.HistoryRetentionBytes);
        Assert.Equal(TimeSpan.FromHours(1), settings.HistoryRetentionDuration);
    }

    [Fact]
    public void ToBucketSettings_Leaves_History_Retention_Null_When_Not_Returned()
    {
        var settings = StellarBucketManager.ToBucketSettings(new ListBucketsResponse.Types.Bucket { BucketName = "default" });

        Assert.Null(settings.HistoryRetentionCollectionDefault);
        Assert.Null(settings.HistoryRetentionBytes);
        Assert.Null(settings.HistoryRetentionDuration);
    }

    [Fact]
    public void Couchstore_Bucket_Can_Be_Read_Then_Updated_Without_History_Retention()
    {
        // The gateway sets the history fields on every bucket, with zeros for Couchstore.
        var bucket = new ListBucketsResponse.Types.Bucket
        {
            BucketName = "default",
            StorageBackend = StorageBackend.Couchstore,
            HistoryRetentionCollectionDefault = true,
            HistoryRetentionBytes = 0,
            HistoryRetentionDurationSecs = 0
        };

        var settings = StellarBucketManager.ToBucketSettings(bucket);
        Assert.Null(settings.HistoryRetentionCollectionDefault);
        Assert.Null(settings.HistoryRetentionBytes);
        Assert.Null(settings.HistoryRetentionDuration);

        settings.RamQuotaMB = 256;
        var update = StellarBucketManager.BuildUpdateBucketRequest(settings);
        Assert.False(update.HasHistoryRetentionCollectionDefault);
        Assert.False(update.HasHistoryRetentionBytes);
        Assert.False(update.HasHistoryRetentionDurationSecs);
    }

    [Fact]
    public void Magma_Bucket_With_Zero_Bytes_Can_Be_Read_Then_Updated()
    {
        var bucket = new ListBucketsResponse.Types.Bucket
        {
            BucketName = "default",
            StorageBackend = StorageBackend.Magma,
            HistoryRetentionCollectionDefault = true,
            HistoryRetentionBytes = 0,
            HistoryRetentionDurationSecs = 0
        };

        var settings = StellarBucketManager.ToBucketSettings(bucket);
        Assert.Equal(0UL, settings.HistoryRetentionBytes);

        var update = StellarBucketManager.BuildUpdateBucketRequest(settings);

        // The gateway rejects bytes below 2048 MB on Magma, so 0 (no limit) is not sent, as in classic mode.
        Assert.True(update.HistoryRetentionCollectionDefault);
        Assert.False(update.HasHistoryRetentionBytes);
        Assert.True(update.HasHistoryRetentionDurationSecs);
        Assert.Equal(0U, update.HistoryRetentionDurationSecs);
    }

    [Fact]
    public void CreateRequest_Omits_Zero_Bytes()
    {
        var settings = SettingsWithHistory();
        settings.HistoryRetentionBytes = 0;

        var create = StellarBucketManager.BuildCreateBucketRequest(settings);

        Assert.False(create.HasHistoryRetentionBytes);
        Assert.True(create.HasHistoryRetentionDurationSecs);
    }

    [Fact]
    public void Duration_Is_Sent_As_Whole_Seconds()
    {
        Assert.Equal(90U, StellarBucketManager.ToDurationSecs(TimeSpan.FromSeconds(90.9)));
        Assert.Equal(0U, StellarBucketManager.ToDurationSecs(TimeSpan.Zero));
        Assert.Equal(uint.MaxValue, StellarBucketManager.ToDurationSecs(TimeSpan.FromSeconds(uint.MaxValue)));
    }

    [Fact]
    public void Duration_That_Does_Not_Fit_The_Proto_Field_Throws()
    {
        Assert.Throws<InvalidArgumentException>(() => StellarBucketManager.ToDurationSecs(TimeSpan.FromSeconds(-1)));
        Assert.Throws<InvalidArgumentException>(() => StellarBucketManager.ToDurationSecs(TimeSpan.FromSeconds(uint.MaxValue + 1.0)));
    }
}
#endif
