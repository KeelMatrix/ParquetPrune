using System.Reflection;
using KeelMatrix.ParquetPrune;

var assembly = typeof(ParquetPruner).Assembly;
if (assembly.GetName().Version != new Version(0, 1, 0, 0) ||
    assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version != "0.1.0.0" ||
    assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion != "0.1.0+" + args[2])
    throw new InvalidDataException("The installed assembly version or source commit differs.");

Type[] api = [typeof(ParquetPruner), typeof(ParquetPruneError), typeof(ParquetPruneException), typeof(ParquetPruneResult)];
if (!assembly.GetExportedTypes().ToHashSet().SetEquals(api)) throw new InvalidDataException("Public API types differ.");

await using var source = new ReadCountingStream(args[0]);
await using var destination = new FileStream(args[1], FileMode.CreateNew, FileAccess.Write);
var result = await ParquetPruner.PruneAsync(source, destination, ["name", "id"]);
if (result.RowCount != 3 || result.InputColumnCount != 4 || result.OutputColumnCount != 2 ||
    result.OutputBytes != destination.Position) throw new InvalidDataException("Unexpected projection.");
Console.WriteLine($"{result.RowCount} rows, {result.OutputColumnCount} columns, {result.OutputBytes} bytes");

source.BytesRead = 0;
using var single = new MemoryStream();
await ParquetPruner.PruneAsync(source, single, ["id"]);
if (source.BytesRead >= source.Length) throw new InvalidDataException("Single-column projection read the entire sample.");
Console.WriteLine($"Selecting id read {source.BytesRead} of {source.Length} bytes.");

internal sealed class ReadCountingStream(string path) : FileStream(path, FileMode.Open, FileAccess.Read)
{
    internal long BytesRead { get; set; }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int count = await base.ReadAsync(buffer, cancellationToken);
        BytesRead += count;
        return count;
    }
}
