using EngineeredWood.Parquet;
using EngineeredWood.Parquet.Metadata;
using KeelMatrix.ParquetPrune;

internal static partial class FooterAdmissionTests
{
    private static async Task CheckFloatingIntervals(FooterCase basis)
    {
        foreach (bool single in new[] { true, false })
        {
            var field = basis with
            {
                Type = single ? PhysicalType.Float : PhysicalType.Double,
                Orders = [ColumnOrder.TypeDefined, ColumnOrder.TypeDefined]
            };
            int bits = single ? 32 : 64;
            ulong sign = single ? 0x80000000 : 0x8000000000000000UL;
            ulong one = single ? 0x3f800000 : 0x3ff0000000000000UL;
            ulong normal = single ? 0x00800000 : 0x0010000000000000UL;
            ulong infinity = single ? 0x7f800000 : 0x7ff0000000000000UL;
            byte[] Bytes(ulong value) => single ? BitConverter.GetBytes((uint)value) : BitConverter.GetBytes(value);

            // Closed lists of native encodings, including both zero signs whenever zero is possible.
            ulong[][] windows = [[one, one + 1], [one, one + 1, one + 2],
                [one, one + 1, one + 2, one + 3, one + 4], [one - 1, one], [infinity - 1, infinity],
                [1, 2], [normal - 1, normal], [sign, 0, 1], [sign | 1, sign, 0, 1]];
            foreach (var window in windows)
            {
                await CheckWindow(window, Bytes(window[0]), Bytes(window[^1]));
                var negative = window.Reverse().Select(v => v ^ sign).ToArray();
                await CheckWindow(negative, Bytes(negative[0]), Bytes(negative[^1]));
            }
            foreach (ulong low in new ulong[] { 0, sign })
                foreach (ulong high in new ulong[] { 0, sign })
                    await CheckWindow([sign, 0], Bytes(low), Bytes(high));
            await CheckWindow([infinity], Bytes(infinity), null);
            await CheckWindow([sign | infinity], null, Bytes(sign | infinity));

            async Task CheckWindow(ulong[] values, byte[]? low, byte[]? high)
            {
                await Probe(min: low, max: high);
                await Probe(min: low, max: high, lower: low, upper: high, exactMin: low != null, exactMax: high != null);
                await Probe(min: low, upper: high);
                await Probe(lower: low, max: high);
                foreach (bool? exactMin in low == null ? new bool?[] { null } : new bool?[] { null, false, true })
                    foreach (bool? exactMax in high == null ? new bool?[] { null } : new bool?[] { null, false, true })
                        await Probe(lower: low, upper: high, exactMin: exactMin, exactMax: exactMax);

                async Task Probe(byte[]? min = null, byte[]? max = null, byte[]? lower = null, byte[]? upper = null,
                    bool? exactMin = null, bool? exactMax = null)
                {
                    foreach (int nans in new[] { 0, 1 })
                    {
                        int rows = values.Length + nans + 1;
                        Statistics Counts(int? distinct) => new()
                        {
                            Min = min,
                            Max = max,
                            MinValue = lower,
                            MaxValue = upper,
                            IsMinValueExact = exactMin,
                            IsMaxValueExact = exactMax,
                            NullCount = 0,
                            NanCount = nans,
                            DistinctCount = distinct
                        };
                        var possible = Witnesses(values, Counts(null), single, rows, 0, nans);
                        foreach (int? width in new int?[] { null, 3, bits })
                            foreach (int? distinct in new int?[] { null, 1, rows - 1, rows }.Distinct())
                            {
                                bool fits = distinct.HasValue ? possible.Contains(distinct.Value) : possible.Any();
                                await Check(field with { Rows = rows, Width = width, Stats = Counts(distinct) },
                                    fits ? null : ParquetPruneError.InvalidFile);
                            }
                    }
                }
            }

            await CheckFloatingRows(field, [one, one + 1, one + 2, one + 3, one + 4], single);
            await CheckFloatingEvidence(field, Bytes, sign, one, infinity);
            await CheckFloatingLimits(field, bits, Bytes(one), Bytes(one + 1), Bytes(infinity), Bytes(sign | infinity));
        }
    }

    private static async Task CheckFloatingRows(FooterCase field, ulong[] candidates, bool single)
    {
        // Five ordinary representatives suffice for up to five rows without
        // bounds. The two observations restrict the bounded case to an adjacent pair.
        byte[] Bytes(ulong value) => single ? BitConverter.GetBytes((uint)value) : BitConverter.GetBytes(value);
        foreach (bool bounded in new[] { false, true })
            foreach (var repetition in new[] { FieldRepetitionType.Optional, FieldRepetitionType.Required })
                for (int rows = 0; rows <= 5; rows++)
                {
                    var test = field with { Rows = rows, Repetition = repetition };
                    Statistics Counts(int? nulls, int? nans, int? distinct) => new()
                    {
                        Min = bounded ? Bytes(candidates[0]) : null,
                        Max = bounded ? Bytes(candidates[1]) : null,
                        NullCount = nulls,
                        NanCount = nans,
                        DistinctCount = distinct
                    };
                    var witnesses = new HashSet<(int Nulls, int Nans, int Distinct)>();
                    int maxNulls = repetition == FieldRepetitionType.Required ? 0 : rows;
                    for (int n = 0; n <= maxNulls; n++)
                        for (int q = 0; q <= rows - n; q++)
                            foreach (int d in Witnesses(candidates, Counts(n, q, null), single, rows, n, q))
                                witnesses.Add((n, q, d));

                    foreach (int? nulls in new int?[] { null, 0, 1, rows }.Distinct())
                        foreach (int? nans in new int?[] { null, 0, 1, 2, rows }.Distinct())
                            foreach (int? distinct in Enumerable.Range(0, rows + 2).Cast<int?>().Append(null))
                            {
                                bool possible = witnesses.Any(w => (nulls == null || w.Nulls == nulls) &&
                                    (nans == null || w.Nans == nans) && (distinct == null || w.Distinct == distinct));
                                await Check(test with { Stats = Counts(nulls, nans, distinct) }, possible ? null : ParquetPruneError.InvalidFile);
                            }
                }
    }

    // Enumerate multisets with repetition. Compare decoded values independently
    // against each inequality and require witnesses for all observed endpoints.
    private static HashSet<int> Witnesses(ulong[] candidates, Statistics stats, bool single, int rows, int nulls, int nans)
    {
        double Value(ulong bits) => single ? BitConverter.UInt32BitsToSingle((uint)bits) : BitConverter.UInt64BitsToDouble(bits);
        double Decode(byte[] bytes) => single ? BitConverter.ToSingle(bytes) : BitConverter.ToDouble(bytes);
        var allowed = candidates.Where(bits =>
            (stats.Min == null || Value(bits) >= Decode(stats.Min)) &&
            (stats.Max == null || Value(bits) <= Decode(stats.Max)) &&
            (stats.MinValue == null || Value(bits) >= Decode(stats.MinValue)) &&
            (stats.MaxValue == null || Value(bits) <= Decode(stats.MaxValue))).ToArray();
        byte[]?[] observed = [stats.Min, stats.Max, stats.IsMinValueExact == true ? stats.MinValue : null,
            stats.IsMaxValueExact == true ? stats.MaxValue : null];
        var sample = new ulong[rows - nulls - nans];
        var counts = new HashSet<int>();
        Visit(0, 0);
        return counts;

        void Visit(int index, int start)
        {
            if (index < sample.Length)
            {
                for (int i = start; i < allowed.Length; i++)
                {
                    sample[index] = allowed[i];
                    Visit(index + 1, i);
                }
                return;
            }
            if (observed.Any(end => end != null && !sample.Any(bits => Value(bits) == Decode(end)))) return;
            // Zero signs can count together or separately. NaN payloads can repeat or differ.
            for (int payloads = nans == 0 ? 0 : 1; payloads <= nans; payloads++)
            {
                counts.Add(sample.Distinct().Count() + payloads);
                counts.Add(sample.Select(Value).Distinct().Count() + payloads);
            }
        }
    }

    private static async Task CheckFloatingEvidence(FooterCase field, Func<ulong, byte[]> bytes, ulong sign, ulong one, ulong infinity)
    {
        const ParquetPruneError invalid = ParquetPruneError.InvalidFile;
        byte[] low = bytes(one), high = bytes(one + 1);
        var ordered = field with { Rows = 3 };
        var unordered = ordered with { Orders = null };
        // Without order, the third value can lie outside the modern interval.
        foreach (var test in new[] { ordered, unordered })
        {
            bool usable = test.Orders != null;
            await Check(test with
            {
                Stats = new()
                {
                    MinValue = low,
                    MaxValue = high,
                    IsMinValueExact = true,
                    IsMaxValueExact = true,
                    NanCount = 0,
                    DistinctCount = 3
                }
            }, usable ? invalid : null);
            await Check(test with { Stats = new() { MinValue = high, MaxValue = low } }, usable ? invalid : null);
            await Check(test with { Stats = new() { Min = low, Max = high, NanCount = 0, DistinctCount = 3 } }, invalid);
            await Check(test with { Stats = new() { Min = low, MinValue = high, IsMinValueExact = false } }, usable ? invalid : null);
            await Check(test with { Stats = new() { Max = high, MaxValue = low } }, usable ? invalid : null);
            await Check(test with { Stats = new() { Min = high, MaxValue = low } }, usable ? invalid : null);
            await Check(test with { Stats = new() { MinValue = high, Max = low } }, usable ? invalid : null);
            await Check(test with { Stats = new() { IsMinValueExact = true } }, invalid);
            await Check(test with { Stats = new() { IsMaxValueExact = true } }, invalid);
            foreach (ulong mask in new[] { 0UL, sign })
                foreach (ulong payload in new[] { 1UL, (sign - infinity) / 2 })
                {
                    var nan = bytes(mask | infinity | payload);
                    foreach (long? count in new long?[] { null, 0, 1 })
                    {
                        foreach (var stats in new Statistics[] {
                            new() { Min = nan, Max = low, NanCount = count },
                            new() { Max = nan, Min = high, NanCount = count },
                            new() { MinValue = nan, Max = low, IsMinValueExact = true, NanCount = count },
                            new() { MaxValue = nan, Min = high, IsMaxValueExact = true, NanCount = count } })
                            await Check(test with { Stats = stats }, count == null ? null : invalid);
                    }
                    // Ignore only the NaN side. The other bound still excludes the legacy observation.
                    await Check(test with { Stats = new() { MinValue = nan, MaxValue = low, Min = high } }, usable ? invalid : null);
                    await Check(test with { Stats = new() { MaxValue = nan, MinValue = high, Max = low } }, usable ? invalid : null);
                }
        }
        await Check(ordered with { Stats = new() { Min = bytes(sign | infinity), DistinctCount = 3, NanCount = 0 } });
        await Check(ordered with { Stats = new() { Max = bytes(infinity), DistinctCount = 3, NanCount = 0 } });
        await Check(ordered with { Stats = new() { MinValue = low, MaxValue = high, NanCount = 3 } }, invalid);
        await Check(unordered with { Stats = new() { MinValue = low, NanCount = 1, DistinctCount = 1 } }, invalid);
    }

    private static async Task CheckFloatingLimits(FooterCase field, int bits, byte[] one, byte[] next, byte[] positive, byte[] negative)
    {
        const ParquetPruneError invalid = ParquetPruneError.InvalidFile;
        var wide = field with { Rows = long.MaxValue, LastOrdinal = 0 };
        async Task Limit(long max, Func<long, Statistics> stats, int? width = null)
        {
            await Check(wide with { Width = width, Stats = stats(max) });
            await Check(wide with { Width = width, Stats = stats(max + 1) }, invalid);
        }

        // Independent totals from exponent and fraction field sizes.
        long payloads = bits == 32 ? 16_777_214 : 9_007_199_254_740_990;
        await Limit(payloads, d => new() { NanCount = long.MaxValue, DistinctCount = d });
        await Limit(payloads + 1, d => new() { Min = positive, DistinctCount = d });
        await Limit(payloads + 1, d => new() { Max = negative, NanCount = long.MaxValue - 1, DistinctCount = d });
        await Limit(2, d => new() { Min = one, Max = next, NanCount = 0, DistinctCount = d }, 3);
        await Limit(2, d => new() { NanCount = 1, NullCount = 0, DistinctCount = d }, 1);
        await Check(field with { Stats = new() { NanCount = -1 } }, invalid);
        await Check(field with { Stats = new() { DistinctCount = -1 } }, invalid);
        await Check(field with { Stats = new() { NullCount = -1 } }, invalid);
        await Limit(8, d => new() { NanCount = 0, DistinctCount = d }, 3);
        await Limit(1L << (bits - 2), d => new() { DistinctCount = d }, bits - 2);
        if (bits == 32)
        {
            await Limit(4_278_190_082, d => new() { NanCount = 0, DistinctCount = d });
            await Limit(4_294_967_296, d => new() { DistinctCount = d });
            await Limit(2_147_483_648, d => new() { DistinctCount = d }, 31);
        }
        else
        {
            await Check(wide with { Stats = new() { Min = new byte[8], DistinctCount = long.MaxValue } });
            await Limit(9_218_868_437_227_405_314, d => new() { NanCount = 0, Min = new byte[8], DistinctCount = d });
            foreach (int? width in new int?[] { null, 63, 64 })
                foreach (long? nans in new long?[] { null, 0 })
                    await Check(wide with { Width = width, Stats = new() { NanCount = nans, DistinctCount = long.MaxValue } });
        }
    }
}
