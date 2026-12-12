using System.Text.Json;
using EngineeredWood.Parquet;
using EngineeredWood.Parquet.Metadata;
using KeelMatrix.ParquetPrune;

internal static class LayoutTests
{
    private sealed record Layout(string Writer, string Field, int? Width, int? Bits, bool Signed, string Form);

    // Batch small two-column files in one process. The Python checks read each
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
            string first = file.Schema[1].Name, second = file.Schema[2].Name;
            if (layout.Width == 3)
            {
                var malformed = WithDeclaration(bytes, start, file, layout with { Width = 0 });
                await WriterFooterTests.ExpectMalformed(malformed, first, second);
            }
            if (layout.Form != "writer" || layout.Width.HasValue)
                bytes = WithDeclaration(bytes, start, file, layout);
            File.WriteAllBytes(source, bytes);
            foreach (string[] selection in new string[][] { [first], [second], [second, first] })
            {
                string output = Path.Combine(directory, $"{i}-{(selection.Length == 2 ? "all" : selection[0])}.out");
                using var destination = new MemoryStream();
                using var input = new LayoutSource(bytes, destination);
                var result = await ParquetPruner.PruneAsync(input, destination, selection);
                StreamTests.Assert(result == new ParquetPruneResult(file.NumRows, file.RowGroups.Count, 2, selection.Length,
                    input.Length, destination.Length));
                File.WriteAllBytes(output, destination.ToArray());
                cells += await ColumnComparison.Compare(source, output, selection);
            }
        }
        Console.WriteLine(cells);
    }

    private sealed class LayoutSource(byte[] bytes, Stream output) : MemoryStream(bytes, false)
    {
        public override long Position
        {
            get => base.Position;
            set
            {
                if (output.Length > 0 && value < 4)
                    throw new InvalidDataException("A page-free chunk caused a seek into the file magic.");
                base.Position = value;
            }
        }
    }

    private static byte[] WithDeclaration(byte[] bytes, int start, FileMetaData file, Layout layout)
    {
        var schema = file.Schema.ToArray();
        int index = Array.FindIndex(schema, f => f.Name == layout.Field);
        var leaf = schema[index];
        schema[index] = new()
        {
            Name = leaf.Name,
            Type = leaf.Type,
            FieldId = leaf.FieldId,
            RepetitionType = leaf.RepetitionType,
            TypeLength = layout.Width,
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
}
