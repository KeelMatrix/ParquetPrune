using System.Reflection;
using KeelMatrix.ParquetPrune;

var assembly = typeof(ParquetPruner).Assembly;
if (assembly.GetName().Version != new Version(0, 1, 0, 0) ||
    assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version != "0.1.0.0" ||
    assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion != "0.1.0+" + args[2])
    throw new InvalidDataException("The installed assembly version or source commit differs.");

await using var source = File.OpenRead(args[0]);
await using var destination = File.Create(args[1]);
var result = await ParquetPruner.PruneAsync(source, destination, ["name", "id"]);
if (result.RowCount != 3 || result.InputColumnCount != 4 || result.OutputColumnCount != 2 ||
    result.OutputBytes != destination.Position) throw new InvalidDataException("Unexpected projection.");
Console.WriteLine($"{result.RowCount} rows, {result.OutputColumnCount} columns, {result.OutputBytes} bytes");
