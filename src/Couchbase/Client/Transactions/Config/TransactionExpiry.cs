#nullable enable

using System;
using Couchbase.Core.Exceptions;
using Couchbase.Utils;

namespace Couchbase.Client.Transactions.Config;

/// <summary>
/// The rules for a document expiry in a transaction. They are the same as in the Java SDK.
/// </summary>
/// <remarks>
/// The transactions spec (ExtTTL) does not say what an expiry of zero does. This follows the Java SDK: zero
/// means that the document does not expire, so a commit removes any expiry that the document has. Zero is
/// not written to the transaction metadata, so a cleanup keeps the expiry of the document, as in Java.
/// </remarks>
internal static class TransactionExpiry
{
    // The server reads the expiry as an unsigned 32-bit number of seconds since the Unix epoch.
    private static readonly DateTimeOffset LatestExpiry = DateTimeOffset.FromUnixTimeSeconds(uint.MaxValue);

    /// <summary>
    /// The staged expiry of a document that must not expire. The server reads an expiry of 0 as "no expiry".
    /// </summary>
    public static readonly DateTimeOffset NoExpiry = DateTimeOffset.FromUnixTimeSeconds(0);

    /// <summary>
    /// Checks an expiry from the user, when the option is set. The latest end time is checked when the mutation is
    /// staged, by <see cref="ToAbsolute"/>, as only then is the end time known.
    /// </summary>
    /// <returns>The expiry. Zero means that the document does not expire.</returns>
    /// <exception cref="InvalidArgumentException">The expiry is not zero and is less than 1 second.</exception>
    public static TimeSpan Validate(TimeSpan expiry)
    {
        if (expiry != TimeSpan.Zero && expiry < TimeSpan.FromSeconds(1))
        {
            throw new InvalidArgumentException(
                $"The expiry must be zero (the document does not expire) or at least 1 second, but it is {expiry}.");
        }

        return expiry;
    }

    /// <summary>
    /// Gets the time at which a mutation staged at <paramref name="now"/> expires, or <see cref="NoExpiry"/>
    /// if the expiry is zero.
    /// </summary>
    /// <exception cref="InvalidArgumentException">The time is after 2106-02-07T06:28:15Z, the latest time that the
    /// server can store.</exception>
    public static DateTimeOffset ToAbsolute(TimeSpan expiry, DateTimeOffset now)
    {
        if (expiry == TimeSpan.Zero)
        {
            return NoExpiry;
        }

        // Compare before adding, as now + TimeSpan.MaxValue does not fit in a DateTimeOffset.
        if (expiry > LatestExpiry - now)
        {
            throw new InvalidArgumentException(
                $"The expiry {expiry} is too long. The document must expire at or before {LatestExpiry:u}.");
        }

        return now + expiry;
    }

    /// <summary>
    /// Gets the expiry to send to the server when a staged mutation is committed.
    /// </summary>
    /// <returns>Zero (the document does not expire) for <see cref="NoExpiry"/>, otherwise the time that is
    /// left, at least 1 second.</returns>
    public static TimeSpan ToServerExpiry(DateTimeOffset absoluteExpiry) =>
        absoluteExpiry == NoExpiry ? TimeSpan.Zero : absoluteExpiry.RemainingTtl();
}
