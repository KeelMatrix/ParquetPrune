using System.Numerics;
using EngineeredWood.Parquet.Metadata;

namespace KeelMatrix.ParquetPrune;

// Variable and fixed byte DECIMAL use signed, big-endian coefficients. Extra
// sign bytes change the encoded size but do not create new distinct values.
internal static class DecimalInterval
{
    internal static void Validate(Statistics stats, bool typeOrder, long slots, int precision, int maxBytes, CancellationToken token)
    {
        BigInteger? limit = null;
        var oldMin = Decode(stats.Min);
        var oldMax = Decode(stats.Max);
        var min = Decode(stats.MinValue);
        var max = Decode(stats.MaxValue);
        if (!typeOrder) min = max = null;

        // Legacy extrema occurred. Each must satisfy the corresponding modern
        // bound, and must agree with it when both name an observed extremum.
        if (oldMin < min || oldMax > max ||
            (stats.IsMinValueExact == true && oldMin > min) ||
            (stats.IsMaxValueExact == true && oldMax < max))
            throw ParquetPruneException.Invalid();
        var lower = oldMin ?? min;
        var upper = oldMax ?? max;
        bool bothObserved = (oldMin.HasValue || (min.HasValue && stats.IsMinValueExact == true)) &&
            (oldMax.HasValue || (max.HasValue && stats.IsMaxValueExact == true));
        if (lower > upper || (bothObserved && lower != upper && (slots < 2 || stats.DistinctCount < 2)))
            throw ParquetPruneException.Invalid();

        // Only loose endpoints can lie outside the signed storage interval.
        // Drop a redundant side without constructing 2^(8 * maxBytes).
        if (lower is { } low && low.GetByteCount() > maxBytes)
        {
            if (low.Sign >= 0) throw ParquetPruneException.Invalid();
            lower = null;
        }
        if (upper is { } high && high.GetByteCount() > maxBytes)
        {
            if (high.Sign < 0) throw ParquetPruneException.Invalid();
            upper = null;
        }
        if (stats.DistinctCount is not > 1) return;
        long count = stats.DistinctCount.Value;
        if (lower.HasValue || upper.HasValue)
        {
            // The last required coefficient is at most a count-sized carry
            // away from a supplied endpoint.
            var end = lower.HasValue ? lower.Value + (count - 1) : upper!.Value - (count - 1);
            if (end.GetByteCount() > maxBytes || (lower.HasValue && end > upper))
                throw ParquetPruneException.Invalid();
            CheckPrecision(end);
        }
        else
        {
            if (maxBytes < 8 && count > (1L << (8 * maxBytes))) throw ParquetPruneException.Invalid();
            if (precision <= 18 && count > 2 * BigInteger.Pow(10, precision) - 1) throw ParquetPruneException.Invalid();
        }

        BigInteger? Decode(byte[]? bytes)
        {
            if (bytes == null) return null;
            if (bytes.Length == 0) throw ParquetPruneException.Invalid();
            token.ThrowIfCancellationRequested();
            var value = new BigInteger(bytes, isBigEndian: true);
            CheckPrecision(value);
            return value;
        }

        void CheckPrecision(BigInteger coefficient)
        {
            long bits = BigInteger.Abs(coefficient).GetBitLength();
            // 3.321928 < log2(10) < 3.321929. Only overlapping bit lengths
            // justify an exact power, regardless of the declared precision.
            if (bits * 1_000_000 <= precision * 3_321_928L) return;
            if ((bits - 1) * 1_000_000 >= precision * 3_321_929L) throw ParquetPruneException.Invalid();
            token.ThrowIfCancellationRequested();
            limit ??= BigInteger.Pow(10, precision);
            if (BigInteger.Abs(coefficient) >= limit.Value) throw ParquetPruneException.Invalid();
        }
    }
}
