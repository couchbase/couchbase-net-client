#nullable enable
using System;
using System.Globalization;
using Couchbase.Core;
using Couchbase.Client.Transactions.DataModel;
using Couchbase.Client.Transactions.Support;
using Couchbase.Core.IO.Operations;

namespace Couchbase.Client.Transactions.Components
{
    internal class StagedMutation
    {
        public TransactionGetResult Doc { get; }
        /// <summary>
        /// The bytes that the user's transcoder produced when the mutation was staged. Null for
        /// removes. For binary content these are the bytes in <c>txn.op.bin</c>; for JSON, the
        /// metadata serializer writes <c>txn.op.stgd</c> again, so its bytes can differ. The commit
        /// writes these bytes as they are and must never re-encode them. They share the staging
        /// buffer, so keeping them does not copy the document.
        /// </summary>
        public ReadOnlyMemory<byte>? Content { get; }
        public StagedMutationType Type { get; }
        public MutationToken MutationToken { get; }

        public Flags? Flags { get; }

        public DateTimeOffset? Expiry { get; }

        public StagedMutation(TransactionGetResult doc, ReadOnlyMemory<byte>? content, Flags? flags, StagedMutationType type, MutationToken? mutationToken = null, DateTimeOffset? expiry = null)
        {
            Doc = doc;
            Content = content;
            Type = type;
            MutationToken = mutationToken ?? MutationToken.Empty;
            Flags = flags;
            Expiry = expiry;
        }

        public DocRecord AsDocRecord() => new DocRecord(
            bucketName: Doc.Collection.Scope.Bucket.Name,
            scopeName: Doc.Collection.Scope.Name,
            collectionName: Doc.Collection.Name,
            id: Doc.Id);

        public TxDataMutation AsTxData() => new TxDataMutation(
            scp: Doc.Collection.Scope.Name,
            coll: Doc.Collection.Name,
            bkt: Doc.Collection.Scope.Bucket.Name,
            id: Doc.Id,
            cas: Doc.Cas.ToString(CultureInfo.InvariantCulture),
            type: Type.ToString().ToUpperInvariant()
            );
    }

    internal enum StagedMutationType
    {
        Undefined = 0,
        Insert = 1,
        Remove = 2,
        Replace = 3
    }
}


/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2021 Couchbase, Inc.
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
