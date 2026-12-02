using System.Text;

namespace TxnWatch.IntegrationTests;

/// <summary>
/// Port of the Java client's key partitioning (org.apache.kafka.common.utils.Utils.murmur2 and
/// BuiltInPartitioner.partitionForKey): toPositive(murmur2(keyBytes)) % numPartitions.
/// The test uses it to prove our .NET producer places keys exactly where a Java producer would.
/// </summary>
internal static class JavaDefaultPartitioner
{
    public static int PartitionFor(string key, int partitionCount) =>
        (Murmur2(Encoding.UTF8.GetBytes(key)) & 0x7fffffff) % partitionCount;

    private static int Murmur2(byte[] data)
    {
        unchecked
        {
            const int seed = (int)0x9747b28c;
            const int m = 0x5bd1e995;
            const int r = 24;

            var length = data.Length;
            var h = seed ^ length;
            var length4 = length / 4;

            for (var i = 0; i < length4; i++)
            {
                var i4 = i * 4;
                var k = (data[i4] & 0xff) + ((data[i4 + 1] & 0xff) << 8) + ((data[i4 + 2] & 0xff) << 16) + ((data[i4 + 3] & 0xff) << 24);
                k *= m;
                k ^= k >>> r;
                k *= m;
                h *= m;
                h ^= k;
            }

            var tail = length & ~3;
            switch (length % 4)
            {
                case 3:
                    h ^= (data[tail + 2] & 0xff) << 16;
                    goto case 2;
                case 2:
                    h ^= (data[tail + 1] & 0xff) << 8;
                    goto case 1;
                case 1:
                    h ^= data[tail] & 0xff;
                    h *= m;
                    break;
            }

            h ^= h >>> 13;
            h *= m;
            h ^= h >>> 15;
            return h;
        }
    }
}
