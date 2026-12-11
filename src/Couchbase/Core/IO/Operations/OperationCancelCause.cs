#nullable enable

namespace Couchbase.Core.IO.Operations
{
    /// <summary>
    /// Why an attempt was canceled. The first cause recorded is kept, so a timeout and a caller cancel that race give
    /// one answer to every reader.
    /// </summary>
    internal enum OperationCancelCause
    {
        /// <summary>
        /// The attempt was not canceled.
        /// </summary>
        None = 0,

        /// <summary>
        /// The SDK's own token canceled the attempt: a timeout.
        /// </summary>
        Timeout = 1,

        /// <summary>
        /// The caller's token canceled the attempt.
        /// </summary>
        Caller = 2
    }
}
