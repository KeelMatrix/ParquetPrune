using EngineeredWood.Parquet.Metadata;

namespace KeelMatrix.ParquetPrune;

internal static class ChunkAdmission
{
    internal static void Validate(FileMetaData meta, long bodyEnd, CancellationToken token)
    {
        var ranges = new List<(long Start, long End)>();
        foreach (var rg in meta.RowGroups)
        {
            token.ThrowIfCancellationRequested();
            if (rg.TotalByteSize < 0 || rg.TotalCompressedSize is < 0) throw new InvalidDataException("Negative group sizes");
            foreach (var c in rg.Columns)
            {
                var m = c.MetaData ?? throw new InvalidDataException("Missing metadata");
                bool emptyDictionaryOnly = rg.NumRows == 0 && m.NumValues == 0 && m.DataPageOffset == 0 && m.DictionaryPageOffset is >= 4;
                if (m.TotalCompressedSize <= 0 || m.TotalUncompressedSize < 0 || (!emptyDictionaryOnly && m.DataPageOffset < 4))
                    throw new InvalidDataException("Invalid chunk size/offset");
                var start = m.DictionaryPageOffset ?? m.DataPageOffset;
                if (m.DictionaryPageOffset is { } d && (d < 4 || (!emptyDictionaryOnly && d >= m.DataPageOffset)))
                    throw new InvalidDataException("Invalid dictionary offset");
                if (start > bodyEnd || m.TotalCompressedSize > bodyEnd - start)
                    throw new InvalidDataException("Chunk outside body");
                var end = checked(start + m.TotalCompressedSize);
                if (!emptyDictionaryOnly && m.DataPageOffset >= end) throw new InvalidDataException("Data offset outside chunk");
                ranges.Add((start, end));
                AddIndex(c.OffsetIndexOffset, c.OffsetIndexLength);
                AddIndex(c.ColumnIndexOffset, c.ColumnIndexLength);
                if (m.BloomFilterOffset != null && m.BloomFilterLength == null) throw new NotSupportedException();
                AddIndex(m.BloomFilterOffset, m.BloomFilterLength);
            }
        }
        ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (int i = 1; i < ranges.Count; i++) if (ranges[i].Start < ranges[i - 1].End)
            throw new InvalidDataException("Overlapping chunk/index ranges");
        void AddIndex(long? start, int? length)
        {
            if (start is null && length is null) return;
            if (start is null || length is null || start < 4 || length <= 0 || start > bodyEnd || length > bodyEnd - start)
                throw new InvalidDataException("Index range outside body");
            ranges.Add((start.Value, checked(start.Value + length.Value)));
        }
    }
}
