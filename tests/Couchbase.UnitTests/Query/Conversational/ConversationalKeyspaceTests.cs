using Couchbase.Core.Exceptions;
using Couchbase.KeyValue;
using Couchbase.Query.Conversational;
using Xunit;
using static Couchbase.UnitTests.Query.Conversational.FakeConversationalQueryContext;

#nullable enable

namespace Couchbase.UnitTests.Query.Conversational;

public class ConversationalKeyspaceTests
{
    [Fact]
    public void FromCollection_CopiesNames()
    {
        var keyspace = new ConversationalKeyspace(Collection("travel-sample", "inventory", "hotel"));

        Assert.Equal(new ConversationalKeyspace("travel-sample", "inventory", "hotel"), keyspace);
    }

    [Fact]
    public void FromCollection_Null_Throws()
    {
        Assert.Throws<InvalidArgumentException>(() => new ConversationalKeyspace((ICouchbaseCollection)null!));
    }
}


/* ************************************************************
 *
 *    @author Couchbase <info@couchbase.com>
 *    @copyright 2026 Couchbase, Inc.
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
