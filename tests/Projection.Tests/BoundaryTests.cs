using EngineeredWood.Parquet.Thrift;
using KeelMatrix.ParquetPrune;

internal static class BoundaryTests
{
    public static Task Run()
    {
        CheckLimit(() => Lists(4097, 1), () => Lists(4098, 1));
        CheckLimit(() => Lists(4096, 64), () => Lists(4096, 64, 1));
        CheckLimit(() => Objects(131072), () => Objects(131073));
        CheckLimit(() => Depth(8), () => Depth(9));
        CheckLimit(() => Binaries(2 << 20, 1), () => Binaries((2 << 20) + 1, 1));
        CheckLimit(() => Binaries(2 << 20, 4), () => Binaries(2 << 20, 4, 1));
        CheckLimit(() => Footer(8 << 20), () => Footer((8 << 20) + 1));
        CheckLimit(() => ProjectionPlan.OutputLength((1L << 40) - 16, 8),
            () => ProjectionPlan.OutputLength((1L << 40) - 15, 8));
        Console.WriteLine("Compact Protocol allocation and output boundaries passed.");
        return Task.CompletedTask;
    }

    private static void CheckLimit(Action boundary, Action over)
    {
        boundary();
        try { over(); }
        catch (ParquetPruneException error) when (error.Error == ParquetPruneError.LimitExceeded) { return; }
        throw new InvalidDataException("Expected a limit refusal.");
    }

    private static void Footer(int length)
    {
        var writer = new ThriftCompactWriter();
        writer.WriteRaw(new byte[length]);
    }

    private static void Depth(int count)
    {
        var reader = new ThriftCompactReader([]);
        for (int i = 0; i < count; i++) reader.PushStruct();
        for (int i = 0; i < count; i++) reader.PopStruct();
    }

    private static void Objects(int count)
    {
        var reader = new ThriftCompactReader([]);
        for (int i = 0; i < count; i++) { reader.PushStruct(); reader.PopStruct(); }
    }

    private static void Binaries(int size, int count, int extra = 0)
    {
        var bytes = new byte[size];
        var writer = new ThriftCompactWriter();
        writer.WriteVarint((ulong)size);
        using var stream = new MemoryStream();
        for (int i = 0; i < count; i++) { stream.Write(writer.WrittenSpan); stream.Write(bytes); }
        if (extra != 0) stream.Write([1, 0]);
        var reader = new ThriftCompactReader(stream.GetBuffer().AsSpan(0, (int)stream.Length));
        while (reader.Remaining > 0) reader.ReadBinary();
    }

    private static void Lists(int size, int count, int extra = 0)
    {
        var writer = new ThriftCompactWriter();
        var bytes = new byte[size];
        for (int i = 0; i < count; i++) { writer.WriteListHeader(ThriftType.Byte, size); writer.WriteRaw(bytes); }
        if (extra != 0) { writer.WriteListHeader(ThriftType.Byte, 1); writer.WriteByte(0); }
        var reader = new ThriftCompactReader(writer.WrittenSpan);
        while (reader.Remaining > 0)
        {
            var (_, length) = reader.ReadBoundedListHeader();
            for (int i = 0; i < length; i++) reader.ReadByte();
        }
    }
}
