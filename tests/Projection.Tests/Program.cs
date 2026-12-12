using System.Diagnostics;
using System.Text.Json;
using KeelMatrix.ParquetPrune;
using Parquet;
using Parquet.Data;

if (args.Length == 0)
{
    await StreamTests.Run();
    await FooterAdmissionTests.Run();
    await BoundaryTests.Run();
    await FileLimitTests.Run();
    await SideEffectTests.Run();
}
else if (args[0] == "footer")
    await FooterAdmissionTests.Run();
else if (args[0] == "writer-controls")
    await WriterFooterTests.Prepare(args[1], args[2]);
else if (args[0] == "check-footer")
    WriterFooterTests.CheckProjection(args[1], args[2], args[3]);
else if (args[0] == "symbols")
{
    try { PackageSymbols.Verify(args[1], args[2]); }
    catch (InvalidDataException error)
    {
        Console.Error.WriteLine(error.Message);
        Environment.ExitCode = 1;
    }
}
else if (args[0] == "project")
{
    await using var input = File.OpenRead(args[1]);
    await using var output = File.Create(args[2]);
    var before = GC.GetTotalAllocatedBytes(true);
    var watch = Stopwatch.StartNew();
    var result = await ParquetPruner.PruneAsync(input, output, args[3..]);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        result,
        allocated = GC.GetTotalAllocatedBytes(true) - before,
        elapsedMs = watch.ElapsedMilliseconds,
        peakRss = Process.GetCurrentProcess().PeakWorkingSet64
    }));
}
else if (args[0] == "refuse")
{
    await using var input = File.OpenRead(args[1]);
    using var output = new ObservedStream();
    try { await ParquetPruner.PruneAsync(input, output, args[3..]); }
    catch (ParquetPruneException e) when (args[2] == "any" || e.Error.ToString() == args[2])
    {
        string expected = e.Error switch
        {
            ParquetPruneError.InvalidFile => "The Parquet file is malformed.",
            ParquetPruneError.UnsupportedProfile => "The file uses an unsupported Parquet feature.",
            ParquetPruneError.LimitExceeded => "The file exceeds a projection limit.",
            _ => throw new InvalidDataException("Unexpected rejection category.")
        };
        if (e.Message != expected || e.InnerException != null || output.Writes != 0 || output.Length != 0)
            throw new InvalidDataException("Expected a fixed diagnostic and an untouched destination.");
        Console.WriteLine(e.Error);
        return;
    }
    throw new InvalidOperationException("Expected pre-write refusal.");
}
else if (args[0] == "compare")
    Console.WriteLine(await ColumnComparison.Compare(args[1], args[2], args[3..]));
else if (args[0] == "layouts")
    await LayoutTests.Run(args[1]);
else throw new ArgumentException("Unknown test mode.");

internal static class ColumnComparison
{
    internal static async Task<long> Compare(string source, string projection, string[] names)
    {
        await using var input = File.OpenRead(source);
        await using var output = File.OpenRead(projection);
        await using var a = await ParquetReader.CreateAsync(input);
        await using var b = await ParquetReader.CreateAsync(output);
        var selected = names.ToHashSet(StringComparer.Ordinal);
        var expected = a.Schema.DataFields.Where(f => selected.Contains(f.Name)).ToArray();
        if (expected.Length != names.Length || !expected.Select(f => f.Name).SequenceEqual(b.Schema.DataFields.Select(f => f.Name)) ||
            a.RowGroupCount != b.RowGroupCount || a.Metadata!.NumRows != b.Metadata!.NumRows) throw new InvalidDataException("Schema or row count.");
        var indices = new int[expected.Length];
        for (int i = 0; i < expected.Length; i++)
        {
            var field = expected[i];
            var actual = b.Schema.DataFields[i];
            if (field.ClrType != actual.ClrType || field.IsNullable != actual.IsNullable) throw new InvalidDataException("Field type.");
            int index = a.Metadata.Schema.FindIndex(1, f => f.Name == field.Name);
            indices[i] = index - 1;
            var original = a.Metadata.Schema[index];
            var projected = b.Metadata.Schema[i + 1];
            if (original.TypeLength != projected.TypeLength || original.Type != projected.Type ||
                original.ConvertedType != projected.ConvertedType || original.FieldId != projected.FieldId)
                throw new InvalidDataException("Parquet field declaration.");
        }
        long cells = 0;
        for (var g = 0; g < a.RowGroupCount; g++)
        {
            using var sourceGroup = a.OpenRowGroupReader(g);
            using var projectedGroup = b.OpenRowGroupReader(g);
            if (sourceGroup.RowCount != projectedGroup.RowCount) throw new InvalidDataException("Group size.");
            for (var i = 0; i < expected.Length; i++)
            {
                var field = expected[i];
                var actual = b.Schema.DataFields[i];
                var chunk = a.Metadata.RowGroups[g].Columns[indices[i]].MetaData!;
                if (sourceGroup.RowCount == 0 && chunk.TotalCompressedSize == 0)
                {
                    // Parquet.Net 6.1.0 requires a page offset to open a raw column.
                    // There are no values here. Verify both no-page declarations instead.
                    foreach (var empty in new[] { chunk, b.Metadata.RowGroups[g].Columns[i].MetaData! })
                        if (empty.NumValues != 0 || empty.TotalCompressedSize != 0 || empty.TotalUncompressedSize != 0 ||
                            empty.DictionaryPageOffset.HasValue || empty.DataPageOffset != 0)
                            throw new InvalidDataException("Expected a page-free column.");
                    continue;
                }
                using var x = await sourceGroup.ReadRawColumnDataBaseAsync(field);
                using var y = await projectedGroup.ReadRawColumnDataBaseAsync(actual);
                if (x.GetType() != y.GetType()) throw new InvalidDataException("Raw type.");
                typeof(ColumnComparison).GetMethod(nameof(ColumnComparison.Equal))!.MakeGenericMethod(x.GetType().GenericTypeArguments[0])
                    .Invoke(null, [x, y, field.IsNullable, checked((int)sourceGroup.RowCount)]);
                cells += sourceGroup.RowCount;
            }
        }
        return cells;
    }

    public static void Equal<T>(RawColumnData<T> a, RawColumnData<T> b, bool nullable, int rows) where T : struct
    {
        int count = rows;
        if (nullable)
        {
            var levels = a.DefinitionLevels[..rows];
            if (!levels.SequenceEqual(b.DefinitionLevels[..rows])) throw new InvalidDataException("Definition levels.");
            count = 0;
            foreach (var level in levels) if (level != 0) count++;
        }
        for (int i = 0; i < count; i++)
        {
            object left = a.Values[i], right = b.Values[i];
            bool equal = left switch
            {
                ReadOnlyMemory<byte> v when right is ReadOnlyMemory<byte> w => v.Span.SequenceEqual(w.Span),
                ReadOnlyMemory<char> v when right is ReadOnlyMemory<char> w => v.Span.SequenceEqual(w.Span),
                double v when right is double w => BitConverter.DoubleToInt64Bits(v) == BitConverter.DoubleToInt64Bits(w),
                float v when right is float w => BitConverter.SingleToInt32Bits(v) == BitConverter.SingleToInt32Bits(w),
                _ => left.Equals(right)
            };
            if (!equal) throw new InvalidDataException("Decoded values differ.");
        }
    }
}
