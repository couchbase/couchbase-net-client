using Couchbase.KeyValue;

namespace Couchbase.Core.IO.Operations
{
    internal sealed class ReplicaRead<T> : OperationBase<T>
    {
        public override OpCode OpCode => OpCode.ReplicaRead;

        public ReplicaRead(string key, short replicaNumber)
        {
            Key = key;
            ReplicaIdx = replicaNumber;
        }

        public ReplicaRead(string key, GetReplicaStrategy strategy)
        {
            Key = key;
            ReplicaStrategy = strategy;
        }

        internal override void WriteExtras(OperationBuilder builder)
        {
        }

        protected override void WriteFramingExtras(OperationBuilder builder)
        {
        }

        internal override void WriteBody(OperationBuilder builder)
        {
        }
    }
}

#region [ License information          ]

/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2017 Couchbase, Inc.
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

#endregion
