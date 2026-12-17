#nullable enable

using System;
using Couchbase.Core.Exceptions;

namespace Couchbase.Client.Transactions.Config;

/// <summary>
/// The rules for a document expiry in a transaction. They are the same as in the Java SDK.
/// </summary>
internal static class TransactionExpiry
{
    // The server reads the expiry as an unsigned 32-bit number of seconds since the Unix epoch.
    private static readonly DateTimeOffset LatestExpiry = DateTimeOffset.FromUnixTimeSeconds(uint.MaxValue);

    /// <summary>
    /// Checks an expiry from the user.
    /// </summary>
    /// <returns>The expiry, or null if it is zero, which means that the document does not expire.</returns>
    /// <exception cref="InvalidArgumentException">
    /// The expiry is not zero and is less than 1 second, or it ends after 2106-02-07T06:28:15Z.
    /// </exception>
    public static TimeSpan? Validate(TimeSpan expiry)
    {
        if (expiry == TimeSpan.Zero)
        {
            return null;
        }

        if (expiry < TimeSpan.FromSeconds(1))
        {
            throw new InvalidArgumentException(
                $"The expiry must be zero (the document does not expire) or at least 1 second, but it is {expiry}.");
        }

        if (expiry > LatestExpiry - DateTimeOffset.UtcNow)
        {
            throw new InvalidArgumentException(
                $"The expiry {expiry} is too long. The document must expire at or before {LatestExpiry:u}.");
        }

        return expiry;
    }
}
