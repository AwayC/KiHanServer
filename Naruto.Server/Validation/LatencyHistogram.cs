using System.Diagnostics;

namespace Naruto.Server.Validation;

/// <summary>
/// 耗时直方图 (只用于观测)：0.1 微秒分辨率，覆盖 0 ~ 5 毫秒，更长的计入溢出桶 (同时记录最大值)。
/// 单线程写 (每个校验线程一个实例)，读取时合并，读到的值可能略旧
/// </summary>
public sealed class LatencyHistogram
{
    /// <summary>桶宽 (Stopwatch 滴答换算为 0.1 微秒)</summary>
    public const int BucketsPerMicro = 10;
    public const int MaxMicros = 5000;
    private const int BucketCount = MaxMicros * BucketsPerMicro + 1;

    private readonly long[] _buckets = new long[BucketCount];
    private long _count;
    private long _sumTenthMicros;
    private long _maxTenthMicros;

    public long Count => Volatile.Read(ref _count);

    public void RecordTicks(long stopwatchTicks)
    {
        long tenth = stopwatchTicks * 10_000_000L / Stopwatch.Frequency;
        int bucket = tenth >= BucketCount - 1 ? BucketCount - 1 : (int)tenth;
        _buckets[bucket]++;
        _sumTenthMicros += tenth;
        if (tenth > _maxTenthMicros) _maxTenthMicros = tenth;
        Volatile.Write(ref _count, _count + 1);
    }

    public void Reset()
    {
        Array.Clear(_buckets);
        _count = 0;
        _sumTenthMicros = 0;
        _maxTenthMicros = 0;
    }

    public void MergeInto(Snapshot s)
    {
        for (int i = 0; i < BucketCount; i++) s.Buckets[i] += Volatile.Read(ref _buckets[i]);
        s.Count += Volatile.Read(ref _count);
        s.SumTenthMicros += Volatile.Read(ref _sumTenthMicros);
        s.MaxTenthMicros = Math.Max(s.MaxTenthMicros, Volatile.Read(ref _maxTenthMicros));
    }

    /// <summary>合并后的快照</summary>
    public sealed class Snapshot
    {
        public readonly long[] Buckets = new long[BucketCount];
        public long Count;
        public long SumTenthMicros;
        public long MaxTenthMicros;

        /// <summary>分位数 (微秒，q 为千分比，如 500 = P50、990 = P99)</summary>
        public double PercentileMicros(int permille)
        {
            if (Count == 0) return 0;
            long target = (Count * permille + 999) / 1000;
            if (target < 1) target = 1;
            long seen = 0;
            for (int i = 0; i < Buckets.Length; i++)
            {
                seen += Buckets[i];
                if (seen >= target) return i == Buckets.Length - 1 ? MaxTenthMicros / 10.0 : (i + 1) / 10.0;
            }
            return MaxTenthMicros / 10.0;
        }

        public double MeanMicros => Count == 0 ? 0 : SumTenthMicros / 10.0 / Count;
        public double MaxMicros => MaxTenthMicros / 10.0;
    }
}
