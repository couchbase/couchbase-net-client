using Couchbase.Core;

namespace Couchbase.Management.Collections
{
    /// <summary>
    /// Creates an <see cref="ICouchbaseCollectionManager"/> for a given bucket.
    /// </summary>
    internal interface ICollectionManagerFactory
    {
        /// <summary>
        /// Creates an <see cref="ICouchbaseCollectionManager"/> for a given bucket.
        /// </summary>
        /// <param name="bucket">The bucket.</param>
        /// <returns>The <see cref="ICouchbaseCollectionManager"/>.</returns>
        public ICouchbaseCollectionManager Create(BucketBase bucket);
    }
}
