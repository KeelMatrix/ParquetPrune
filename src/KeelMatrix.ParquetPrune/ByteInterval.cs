using System.Text;

namespace KeelMatrix.ParquetPrune;

// Count only as far as the requested cardinality. An interval may be tiny even
// when both endpoints have enormous ranks, so never subtract saturated ranks.
internal static class ByteInterval
{
    private readonly record struct Prefix(int Offset, int Ties);
    private readonly record struct TokenRange(int First, int Last, int Bytes);

    internal static bool Fits(long needed, int maxBytes, bool fixedSize, bool text,
        byte[]? legacyMin, byte[]? legacyMax, byte[]? min, byte[]? max, CancellationToken token)
    {
        ReadOnlySpan<byte[]?> bounds = [legacyMin, legacyMax, min, max];
        int active = 0;
        for (int i = 0; i < bounds.Length; i++)
            if (bounds[i] != null) active |= 1 << i;

        // Within each range both orders agree and every token costs the same
        // number of bytes. UTF-8 preserves scalar order. Exclude surrogates.
        ReadOnlySpan<TokenRange> ranges = text
            ? [new(0, 127, 1), new(128, 2047, 2), new(2048, 0xd7ff, 3), new(0xe000, 0xffff, 3), new(0x10000, 0x10ffff, 4)]
            : [new(0, 127, 1), new(128, 255, 1)];
        Span<long> suffixes = stackalloc long[9];
        CountSuffixes(suffixes, ranges, fixedSize);

        // Each bound can stay tied on only one path, so the pending masks
        // are disjoint. Even a very long common prefix needs constant space.
        Span<Prefix> pending = stackalloc Prefix[4];
        Span<int> next = stackalloc int[4];
        pending[0] = new(0, active);
        int count = 1, steps = 0;
        while (count != 0)
        {
            if ((steps++ & 4095) == 0) token.ThrowIfCancellationRequested();
            var (offset, ties) = pending[--count];
            bool stop = !fixedSize || offset == maxBytes;
            bool extend = offset < maxBytes;
            for (int i = 0; i < bounds.Length; i++)
            {
                int bit = 1 << i;
                if ((ties & bit) == 0) continue;
                var bound = bounds[i]!;
                bool lower = (i & 1) == 0;
                // End of string precedes every continuation in either order.
                if (offset == bound.Length)
                {
                    if (!lower) extend = false;
                    ties &= ~bit;
                    continue;
                }
                if (lower) stop = false;
                next[i] = bound[offset];
                if (text && next[i] >= 128)
                {
                    // The complete bound has already passed UTF-8 validation.
                    Rune.DecodeFromUtf8(bound.AsSpan(offset), out var scalar, out _);
                    next[i] = scalar.Value;
                }
            }
            if (stop && --needed == 0) return true;
            if (!extend) continue;

            foreach (var (first, last, bytes) in ranges)
            {
                int remaining = maxBytes - offset - bytes;
                if (remaining < 0) break;
                int low = first, high = last, lowTies = 0, highTies = 0;
                for (int i = 0; i < bounds.Length && low <= high; i++)
                {
                    int bit = 1 << i;
                    if ((ties & bit) == 0) continue;
                    int limit = next[i];
                    // Signed legacy bytes put high-bit tokens before ASCII.
                    // Across this split the entire range passes or fails.
                    if (i < 2 && (first < 128) != (limit < 128))
                        limit = first < 128 ? -1 : int.MaxValue;
                    if ((i & 1) == 0 && limit >= low)
                    {
                        lowTies = limit == low ? lowTies | bit : bit;
                        low = limit;
                    }
                    if ((i & 1) != 0 && limit <= high)
                    {
                        highTies = limit == high ? highTies | bit : bit;
                        high = limit;
                    }
                }
                if (low > high) continue;
                if (low == high)
                {
                    lowTies |= highTies;
                    highTies = 0;
                }
                if (lowTies != 0)
                {
                    pending[count++] = new(offset + bytes, lowTies);
                    low++;
                }
                if (highTies != 0)
                {
                    pending[count++] = new(offset + bytes, highTies);
                    high--;
                }
                if (low > high) continue;

                // Every interior choice frees every remaining bound. Nine
                // ASCII bytes alone admit more than Int64.MaxValue choices.
                if (remaining >= suffixes.Length) return true;
                Int128 free = (Int128)(high - low + 1) * suffixes[remaining];
                if (free >= needed) return true;
                needed -= (long)free;
            }
        }
        return false;
    }

    private static void CountSuffixes(Span<long> counts, ReadOnlySpan<TokenRange> ranges, bool fixedSize)
    {
        counts[0] = 1;
        for (int n = 1; n < counts.Length; n++)
        {
            Int128 total = fixedSize ? 0 : 1;
            foreach (var (first, last, bytes) in ranges)
                if (n >= bytes) total += (Int128)(last - first + 1) * counts[n - bytes];
            counts[n] = (long)Int128.Min(long.MaxValue, total);
        }
    }
}
