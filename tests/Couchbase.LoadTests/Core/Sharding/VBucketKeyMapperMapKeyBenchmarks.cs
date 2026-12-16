#nullable enable
using System;
using System.Text;
using BenchmarkDotNet.Attributes;
using Couchbase.Core.DI;
using Couchbase.Core.Sharding;
using Couchbase.LoadTests.Core.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Couchbase.LoadTests.Core.Sharding
{
    /// <summary>
    /// The key to vBucket step of each KV operation, as CouchbaseBucket.SendAsync runs it for a normal operation.
    /// </summary>
    [MemoryDiagnoser]
    public class VBucketKeyMapperMapKeyBenchmarks
    {
        private const int Keys = 1024;
        private const string Alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";

        private IKeyMapper _keyMapper = null!;
        private byte[][] _keys = [];

        [GlobalSetup]
        public void Setup()
        {
            var config = BucketConfigJson.Parse(BucketConfigJson.Create(3, withForwardMap: false),
                BucketConfigJson.CreateSelector());
            _keyMapper = new VBucketKeyMapperFactory(new VBucketFactory(NullLogger<VBucket>.Instance)).Create(config);

            var random = new Random(42);
            _keys = new byte[Keys][];
            for (var i = 0; i < Keys; i++)
            {
                var key = new char[random.Next(16, 25)];
                for (var j = 0; j < key.Length; j++)
                {
                    key[j] = Alphabet[random.Next(Alphabet.Length)];
                }
                _keys[i] = Encoding.UTF8.GetBytes(key);
            }
        }

        [Benchmark(OperationsPerInvoke = Keys)]
        public int MapKey()
        {
            var keyMapper = _keyMapper;
            var sum = 0;
            foreach (var key in _keys)
            {
                sum += ((VBucket)keyMapper.MapKey(key)).Index;
            }
            return sum;
        }

        [Benchmark(OperationsPerInvoke = Keys)]
        public int MapKeyAndLocatePrimary()
        {
            var keyMapper = _keyMapper;
            var sum = 0;
            foreach (var key in _keys)
            {
                var vBucket = (VBucket)keyMapper.MapKey(key);
                sum += vBucket.LocatePrimary().GetValueOrDefault().Port;
            }
            return sum;
        }
    }
}
