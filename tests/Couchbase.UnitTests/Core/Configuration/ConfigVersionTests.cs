using System;
using Couchbase.Core.Configuration.Server;
using Xunit;

namespace Couchbase.UnitTests.Core.Configuration;

public class ConfigVersionTests
{
    [Theory]
    [InlineData(1, 1, 1, 1, true)]
    [InlineData(2, 1, 1, 1, true)]
    [InlineData(1, 2, 1, 1, true)]
    [InlineData(1, 1, 2, 1, false)]
    [InlineData(1, 1, 1, 2, false)]
    public void Test_GreaterThanOrEqual(ulong epoch1, ulong revision1, ulong epoch2, ulong revision2, bool greaterThanOrEqual)
    {
        var configVersion1 = new ConfigVersion(epoch1, revision1);
        var configVersion2 = new ConfigVersion(epoch2, revision2);

        if (greaterThanOrEqual)
        {
            Assert.True(configVersion1 >= configVersion2);
        }
        else
        {
            Assert.False(configVersion1 >= configVersion2);
        }
    }

    [Theory]
    [InlineData(1, 1, 1, 1, true)]
    [InlineData(1, 1, 2, 1, true)]
    [InlineData(1, 1, 1, 2, true)]
    [InlineData(2, 1, 1, 1, false)]
    [InlineData(1, 2, 1, 1, false)]
    public void Test_LessThanOrEqual(ulong epoch1, ulong revision1, ulong epoch2, ulong revision2, bool greaterThanOrEqual)
    {
        var configVersion1 = new ConfigVersion(epoch1, revision1);
        var configVersion2 = new ConfigVersion(epoch2, revision2);

        if (greaterThanOrEqual)
        {
            Assert.True(configVersion1 <= configVersion2);
        }
        else
        {
            Assert.False(configVersion1 <= configVersion2);
        }
    }

    [Theory]
    [InlineData(1, 1, 1, 1, true)]
    [InlineData(2, 1, 1, 1, false)]
    [InlineData(1, 2, 1, 1, false)]
    [InlineData(1, 1, 2, 1, false)]
    [InlineData(1, 1, 1, 2, false)]
    public void Test_EqualTo(ulong epoch1, ulong revision1, ulong epoch2, ulong revision2, bool equal)
    {
        var configVersion1 = new ConfigVersion(epoch1, revision1);
        var configVersion2 = new ConfigVersion(epoch2, revision2);

        if (equal)
        {
            Assert.True(configVersion1 == configVersion2);
        }
        else
        {
            Assert.False(configVersion1 == configVersion2);
        }
    }

    [Theory]
    [InlineData(1, 1, 1, 1, false)]
    [InlineData(2, 1, 1, 1, true)]
    [InlineData(1, 2, 1, 1, true)]
    [InlineData(1, 1, 2, 1, true)]
    [InlineData(1, 1, 1, 2, true)]
    public void Test_NotEqualTo(ulong epoch1, ulong revision1, ulong epoch2, ulong revision2, bool equal)
    {
        var configVersion1 = new ConfigVersion(epoch1, revision1);
        var configVersion2 = new ConfigVersion(epoch2, revision2);

        if (equal)
        {
            Assert.True(configVersion1 != configVersion2);
        }
        else
        {
            Assert.False(configVersion1 != configVersion2);
        }
    }

    [Theory]
    [InlineData(1, 1, 1, 1, true)]
    [InlineData(2, 1, 1, 1, false)]
    [InlineData(1, 2, 1, 1, false)]
    [InlineData(1, 1, 2, 1, false)]
    [InlineData(1, 1, 1, 2, false)]
    public void Test_Equals(ulong epoch1, ulong revision1, ulong epoch2, ulong revision2, bool equal)
    {
        var configVersion1 = new ConfigVersion(epoch1, revision1);
        var configVersion2 = new ConfigVersion(epoch2, revision2);

        if (equal)
        {
            Assert.True(configVersion1.Equals(configVersion2));
        }
        else
        {
            Assert.False(configVersion1.Equals(configVersion2));
        }
    }

    [Theory]
    [InlineData(1, 1, 1, 1, false)]
    [InlineData(2, 1, 1, 1, true)]
    [InlineData(1, 2, 1, 1, true)]
    [InlineData(1, 1, 2, 1, false)]
    [InlineData(1, 1, 1, 2, false)]
    public void Test_GreaterThan(ulong epoch1, ulong revision1, ulong epoch2, ulong revision2, bool equal)
    {
        var configVersion1 = new ConfigVersion(epoch1, revision1);
        var configVersion2 = new ConfigVersion(epoch2, revision2);

        if (equal)
        {
            Assert.True(configVersion1 > configVersion2);
        }
        else
        {
            Assert.False(configVersion1 > configVersion2);
        }
    }

    [Theory]
    [InlineData(1, 1, 1, 1, false)]
    [InlineData(2, 1, 1, 1, false)]
    [InlineData(1, 2, 1, 1, false)]
    [InlineData(1, 1, 2, 1, true)]
    [InlineData(1, 1, 1, 2, true)]
    public void Test_LessThan(ulong epoch1, ulong revision1, ulong epoch2, ulong revision2, bool equal)
    {
        var configVersion1 = new ConfigVersion(epoch1, revision1);
        var configVersion2 = new ConfigVersion(epoch2, revision2);

        if (equal)
        {
            Assert.True(configVersion1 < configVersion2);
        }
        else
        {
            Assert.False(configVersion1 < configVersion2);
        }
    }

    [Fact]
    public void Test_ToString()
    {
        var configVersion = new ConfigVersion(1, 2);
        var expected = "1.2";
        Assert.Equal(expected, configVersion.ToString());
    }

    [Theory]
    [InlineData(0ul, 0ul, "0.0")]
    [InlineData(0ul, 1ul, "0.1")]
    [InlineData(0ul, 4096ul, "0.4096")]
    [InlineData(1ul, 0ul, "1.0")]
    [InlineData(1ul, 1ul, "1.1")]
    [InlineData(1717171717171ul, 9876543210ul, "1717171717171.9876543210")]
    [InlineData(ulong.MaxValue, 1ul, "18446744073709551615.1")]
    [InlineData(1ul, ulong.MaxValue, "1.18446744073709551615")]
    [InlineData(ulong.MaxValue, ulong.MaxValue, "18446744073709551615.18446744073709551615")]
    public void ToString_IsTheEpochThenTheRevision(ulong epoch, ulong revision, string expected)
    {
        var version = new ConfigVersion(epoch, revision);

        Assert.Equal(expected, version.ToString());
        Assert.Equal(expected, $"{version}");
        Assert.Equal(expected, string.Format("{0}", version));
    }

    [Fact]
    public void ToString_OfTheDefaultVersion_IsZeroDotZero()
    {
        Assert.Equal("0.0", default(ConfigVersion).ToString());
        Assert.Equal(new ConfigVersion(0, 0), default(ConfigVersion));
    }

    [Theory]
    [InlineData(0ul, 0ul, 0ul, 0ul)]
    [InlineData(0ul, 1ul, 0ul, 2ul)]
    [InlineData(0ul, 5ul, 1ul, 1ul)]
    [InlineData(1ul, 2ul, 1ul, 2ul)]
    [InlineData(2ul, 1ul, 1ul, ulong.MaxValue)]
    [InlineData(ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue - 1)]
    public void EqualsHashCodeAndCompare_DependOnTheEpochAndTheRevisionOnly(ulong epoch1, ulong revision1,
        ulong epoch2, ulong revision2)
    {
        var left = new ConfigVersion(epoch1, revision1);
        var right = new ConfigVersion(epoch2, revision2);
        var same = new ConfigVersion(epoch1, revision1);
        var expectedCompare = epoch1 != epoch2 ? epoch1.CompareTo(epoch2) : revision1.CompareTo(revision2);
        var equal = epoch1 == epoch2 && revision1 == revision2;

        Assert.Equal(equal, left.Equals(right));
        Assert.Equal(equal, left.Equals((object)right));
        Assert.Equal(equal, left == right);
        Assert.Equal(!equal, left != right);
        Assert.Equal(Math.Sign(expectedCompare), Math.Sign(left.CompareTo(right)));
        Assert.Equal(-Math.Sign(expectedCompare), Math.Sign(right.CompareTo(left)));
        Assert.Equal(0, left.CompareTo(same));
        Assert.True(left.Equals((object)same));
        Assert.Equal(same.GetHashCode(), left.GetHashCode());
        Assert.Equal(unchecked((epoch1.GetHashCode() * 397) ^ revision1.GetHashCode()), left.GetHashCode());
        Assert.False(left.Equals((object)left.ToString()));
    }
}
