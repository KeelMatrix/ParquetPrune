using System.Text.Json;
using EngineeredWood.Parquet;
using EngineeredWood.Parquet.Metadata;
using KeelMatrix.ParquetPrune;

internal static class LayoutTests
{
    private sealed record Layout(string Writer, string Field, int? Width, int? Bits, bool Signed, string Form,
        bool DiscardOnly = false, bool Invalid = false, Statistics? Bounds = null, string? OtherField = null,
        int? BoundsGroup = null);

    // Batch small writer files in one process. The Python checks read each
    // source and projection independently, including every retained chunk.
    internal static async Task Run(string directory)
    {
        var layouts = JsonSerializer.Deserialize<Layout[]>(File.ReadAllText(Path.Combine(directory, "layouts.json")))!;
        long cells = 0;
        for (int i = 0; i < layouts.Length; i++)
        {
            var layout = layouts[i];
            string source = Path.Combine(directory, $"{i}.parquet");
            var bytes = File.ReadAllBytes(Path.Combine(directory, layout.Writer));
            var file = WriterFooterTests.Decode(bytes, out int start);
            var names = file.Schema.Skip(1).Select(f => f.Name).ToArray();
            if (layout.Width == 3 && names.Length == 2 && !layout.Invalid)
            {
                var malformed = WithDeclaration(bytes, start, file, layout with { Width = 0 });
                await WriterFooterTests.ExpectMalformed(malformed, names[0], names[1]);
            }
            if (layout.Bounds != null)
            {
                var group = layout.BoundsGroup is int index ? file.RowGroups[index] : file.RowGroups.Last(g => g.NumRows != 0);
                group.Columns[0].MetaData!.Statistics = layout.Bounds;
            }
            if (layout.Form != "writer" || layout.Width.HasValue || layout.Bounds != null)
                bytes = WithDeclaration(bytes, start, file, layout);
            file = WriterFooterTests.Decode(bytes, out _);
            File.WriteAllBytes(source, bytes);
            for (int mask = 1; mask < 1 << names.Length; mask++)
            {
                var selected = names.Where((_, index) => (mask & (1 << index)) != 0).ToArray();
                var selection = selected.Reverse().ToArray();
                if (layout.Invalid || (layout.DiscardOnly && selected.Contains(layout.Field)))
                {
                    var error = layout.Invalid ? ParquetPruneError.InvalidFile : ParquetPruneError.UnsupportedProfile;
                    await StreamTests.CheckRefusal(bytes, selection, error);
                    continue;
                }
                string label = selected.Length == names.Length ? "all" : string.Join("-", selected);
                string output = Path.Combine(directory, $"{i}-{label}.out");
                using var destination = new MemoryStream();
                using var input = new LayoutSource(bytes, destination);
                var result = await ParquetPruner.PruneAsync(input, destination, selection);
                StreamTests.Assert(result == new ParquetPruneResult(file.NumRows, file.RowGroups.Count, names.Length, selection.Length,
                    input.Length, destination.Length));
                StreamTests.Assert(destination.Position == result.OutputBytes && input.CanRead && destination.CanWrite);
                var projected = destination.ToArray();
                CheckMetadata(file, WriterFooterTests.Decode(projected, out _), selected, input.CopySeeks);
                File.WriteAllBytes(output, projected);
                cells += await ColumnComparison.Compare(source, output, selection);
            }
        }
        Console.WriteLine(cells);
    }

    private static void CheckMetadata(FileMetaData file, FileMetaData result, string[] selected, int seeks)
    {
        int stored = 0;
        var fields = file.Schema.Skip(1).ToArray();
        for (int i = 0; i < selected.Length; i++)
        {
            int index = Array.FindIndex(fields, f => f.Name == selected[i]);
            var a = fields[index];
            var b = result.Schema[i + 1];
            StreamTests.Assert(a.Name == b.Name && a.FieldId == b.FieldId && a.TypeLength == b.TypeLength &&
                a.Type == b.Type && a.RepetitionType == b.RepetitionType && a.LogicalType == b.LogicalType &&
                a.ConvertedType == b.ConvertedType && a.Scale == b.Scale && a.Precision == b.Precision &&
                file.ColumnOrders?[index] == result.ColumnOrders?[i]);
            for (int g = 0; g < file.RowGroups.Count; g++)
            {
                var source = file.RowGroups[g].Columns[index].MetaData!;
                var target = result.RowGroups[g].Columns[i].MetaData!;
                StreamTests.Assert(FooterAdmissionTests.SameStatistics(source.Statistics, target.Statistics) &&
                    (source.EncodingStats == null ? target.EncodingStats == null :
                        target.EncodingStats != null && target.EncodingStats.SequenceEqual(source.EncodingStats)));
                if (source.TotalCompressedSize > 0) stored++;
            }
        }
        StreamTests.Assert(seeks == stored);
    }

    private sealed class LayoutSource(byte[] bytes, Stream output) : MemoryStream(bytes, false)
    {
        internal int CopySeeks { get; private set; }
        public override long Position
        {
            get => base.Position;
            set
            {
                if (output.Length > 0 && value < 4)
                    throw new InvalidDataException("A page-free chunk caused a seek into the file magic.");
                if (output.Length > 0) CopySeeks++;
                base.Position = value;
            }
        }
    }

    private static byte[] WithDeclaration(byte[] bytes, int start, FileMetaData file, Layout layout)
    {
        var schema = file.Schema.ToArray();
        for (int i = 1; i < schema.Length; i++)
            if (schema[i].Name == layout.Field || schema[i].Name == layout.OtherField)
                schema[i] = WithWidth(schema[i], layout);
        return WriterFooterTests.ReplaceFooter(bytes, start, MetadataEncoder.EncodeFileMetaData(new()
        {
            Version = file.Version,
            NumRows = file.NumRows,
            RowGroups = file.RowGroups,
            Schema = schema,
            KeyValueMetadata = file.KeyValueMetadata,
            ColumnOrders = file.ColumnOrders,
            CreatedBy = file.CreatedBy
        }));
    }

    private static SchemaElement WithWidth(SchemaElement leaf, Layout layout) =>
        new()
        {
            Name = leaf.Name,
            Type = leaf.Type,
            FieldId = leaf.FieldId,
            RepetitionType = leaf.RepetitionType,
            TypeLength = layout.Width,
            NumChildren = leaf.NumChildren,
            Scale = leaf.Scale,
            Precision = leaf.Precision,
            LogicalType = layout.Form switch
            {
                "modern" or "both" => new LogicalType.IntType(layout.Bits!.Value, layout.Signed),
                "legacy" => null,
                _ => leaf.LogicalType
            },
            ConvertedType = layout.Form switch
            {
                "legacy" or "both" => Enum.Parse<ConvertedType>((layout.Signed ? "Int" : "Uint") + layout.Bits),
                "modern" => null,
                _ => leaf.ConvertedType
            }
        };
}
