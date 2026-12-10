#if NET6_0_OR_GREATER
using System.Runtime.CompilerServices;

#nullable enable

namespace Couchbase.Core.Logging
{
    /// <summary>
    /// Binds an interpolated string that is passed as a log message template, so that the call fails to build.
    /// </summary>
    /// <remarks>
    /// CA2254 checks only direct calls to the logger. A private helper that forwards its template to the logger
    /// declares an overload that takes this type and is marked obsolete with an error. The compiler prefers that
    /// overload for any interpolated string, so <c>Log($"... {id}")</c> fails, and a constant template still binds to
    /// the string overload. The values in an interpolated template go into the message unredacted.
    /// </remarks>
    [InterpolatedStringHandler]
    internal readonly ref struct InterpolatedLogTemplate
    {
        public const string Message =
            "Pass a constant message template, with the values as arguments, so that they can be redacted.";

        public InterpolatedLogTemplate(int literalLength, int formattedCount)
        {
        }

        public void AppendLiteral(string value)
        {
        }

        public void AppendFormatted<T>(T value)
        {
        }

        public void AppendFormatted<T>(T value, string? format)
        {
        }
    }
}
#endif
