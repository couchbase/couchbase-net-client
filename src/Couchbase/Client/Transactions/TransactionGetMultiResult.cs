#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Couchbase.Client.Transactions.Components;
using Couchbase.Client.Transactions.DataModel;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.KeyValue;

namespace Couchbase.Client.Transactions;

public class TransactionGetMultiResult : TransactionGetMultiResultBase
{
    internal TransactionGetMultiResult(int numSpecs) : base(numSpecs)
    {}
}

public class
    TransactionGetMultiReplicaFromPreferredServerGroupResult : TransactionGetMultiResultBase
{
    internal TransactionGetMultiReplicaFromPreferredServerGroupResult(int numSpecs) : base(numSpecs) {}
}

// Currently, the response from both GetMulti and GetMultiFromPreferredServerGroup are identical, so
// we use a common base.   We may let these diverge later.
public class TransactionGetMultiResultBase
{
    // array since we know in advance the size, and we don't have to lock it since one
    // thread per index will write.
    private readonly GetMultiSpecResult[] _specResults;


    /// <summary>
    /// Return content of the result specified by index, as a T.
    /// </summary>
    /// <param name="specIndex">Index of the result (which matches the index of the specs).</param>
    /// <typeparam name="T">Return type desired</typeparam>
    /// <returns>The content of the document.</returns>
    /// <exception cref="InvalidArgumentException">Thrown when the index supplied is out of bounds.</exception>
    /// <exception cref="DocumentNotFoundException">Thrown when the document does not exist. Call <see cref="Exists"/> first.</exception>
    public T? ContentAs<T>(int specIndex)
    {
        CheckIndex(specIndex);
        CheckFetched(specIndex);
        var specResult = _specResults[specIndex];
        if (specResult.IsResolved)
        {
            return (specResult.Resolved ?? throw NotFound(specIndex)).ContentAs<T>();
        }

        var result = specResult.Result ?? throw NotFound(specIndex);
        return specResult.UsePostTransaction && result.TransactionXattrs != null
            ? result.GetPostTransactionResult().ContentAs<T>()
            : result.GetPreTransactionResult().ContentAs<T>();
    }

    private static DocumentNotFoundException NotFound(int specIndex) =>
        new($"The document for spec index {specIndex} does not exist.");

    /// <summary>
    /// Check for the existence of a document at the specified index. ContentAs throws a
    /// <see cref="Couchbase.Core.Exceptions.KeyValue.DocumentNotFoundException"/> for a document that does not exist.
    /// </summary>
    /// <param name="specIndex">Index of the result (which matches the index of the specs).</param>
    /// <returns>True if the document exists, False otherwise</returns>
    /// <exception cref="InvalidArgumentException">Thrown when the index supplied is out of bounds.</exception>
    public bool Exists(int specIndex)
    {
        CheckIndex(specIndex);
        CheckFetched(specIndex);
        var specResult = _specResults[specIndex];
        return specResult.IsResolved ? specResult.Resolved != null : specResult.Result != null;
    }

    internal bool AllFetched()
    {
        return _specResults.All(result =>
            result.State != Client.Transactions.GetMultiSpecResult.DocState.ToFetch);
    }

    // In FetchDocuments stage, only fetch those with ToFetch State.
    internal bool ShouldFetch(int specIndex) =>
        _specResults[specIndex].State == Client.Transactions
            .GetMultiSpecResult.DocState.ToFetch;

    internal void ResetResults()
    {
        // reset everything.
        for (var i = 0; i < _specResults.Length; i++)
        {
            // initially all are created with the default constructor
            // so they have state ToFetch, and null DocumentLookupResult
            _specResults[i] = new GetMultiSpecResult(this, i);
        }
    }

    internal int CountUniqueTransactionsInResults(string excludeTransactionId)
    {
        var transactionIds = new HashSet<string>();
        foreach (var result in _specResults)
        {
            var id = result.Result?.TransactionXattrs?.Id?.Transactionid;
            if (id == null) continue;
            transactionIds.Add(id);
        }
        transactionIds.Remove(excludeTransactionId);
        return transactionIds.Count;
    }

    // T1 has committed: return the post-transaction version of every document whose metadata
    // points at T1's attempt.
    internal void UsePostTransactionForAttempt(string attemptId)
    {
        foreach (var specResult in _specResults)
        {
            if (specResult.Result?.TransactionXattrs?.Id?.AttemptId == attemptId)
            {
                specResult.UsePostTransaction = true;
            }
        }
    }

    internal (AtrRef, CompositeId)? FindFirstAtrRef(string excludeTransactionId)
    {
        foreach (var result in _specResults)
        {
            if (result.Result?.TransactionXattrs?.Id?.Transactionid != null &&
                result.Result?.TransactionXattrs?.Id?.Transactionid != excludeTransactionId &&
                result.Result?.TransactionXattrs?.AtrRef != null &&
                result.Result?.TransactionXattrs.Id != null)
            {
                // ok we found the first doc with txn metadata not in our own txn...
                return (result.Result!.TransactionXattrs!.AtrRef,
                    result.Result!.TransactionXattrs!.Id);
            }
        }
        return null;
    }
    internal TransactionGetMultiResultBase(int numResults)
    {
        _specResults = new GetMultiSpecResult[numResults];
        for (var i = 0; i < numResults; i++)
        {
            // initially all are created with the primary constructor
            // so they have state ToFetch, and null DocumentLookupResult,
            // but know the parent and their index within it.
            _specResults[i] = new GetMultiSpecResult(this, i);
        }
    }

    // completely safe if one thread per index writes.
    internal void InsertResult(DocumentLookupResult? result, int specIndex)
    {
        CheckIndex(specIndex);

        _specResults[specIndex].Result = result;
    }

    internal void InsertSignal(Signal signal, int specIndex)
    {
        CheckIndex(specIndex);
        _specResults[specIndex].Signal = signal;
    }

    internal Signal? GetFirstSignal()
    {
        foreach (var result in _specResults)
        {
            if (result.Signal != null) return result.Signal;
        }

        return null;
    }

    private void CheckIndex(int index)
    {
        if (index < 0 || index >= _specResults.Length)
            throw new InvalidArgumentException($"Spec index {index} is out of range.");
    }

    private void CheckFetched(int index)
    {
        if (_specResults[index].State == Client.Transactions.GetMultiSpecResult.DocState.ToFetch)
            throw new Exception("Document not fetched yet.");
    }

    internal DocumentLookupResult? FindFirstResult(Func<DocumentLookupResult?, bool> predicate)
    {
        foreach (var result in _specResults)
        {
            if (predicate(result.Result))
                return result.Result;
        }

        return null;
    }
    internal void IterateResults(Func<DocumentLookupResult?, bool> whereFunc,
        Action<DocumentLookupResult?, int> actionFunc)
    {
        for(var idx = 0; idx < _specResults.Length; idx++)
        {
            var res = _specResults[idx].Result;
            if (whereFunc(res))
                actionFunc(res, idx);
        }
    }

    internal GetMultiSpecResult GetMultiSpecResult(int specIndex)
    {
        return _specResults[specIndex];
    }

}

/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2025 Couchbase, Inc.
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

