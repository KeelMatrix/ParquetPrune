using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

internal static class PackageSymbols
{
    internal static void Verify(string packagePath, string symbolsPath)
    {
        const string prefix = "lib/net10.0/KeelMatrix.ParquetPrune";
        using var package = ZipFile.OpenRead(packagePath);
        using var symbols = ZipFile.OpenRead(symbolsPath);
        using var library = new MemoryStream();
        using (var entry = package.GetEntry(prefix + ".dll")!.Open()) entry.CopyTo(library);
        library.Position = 0;
        using var pe = new PEReader(library);
        using var pdb = new MemoryStream();
        using (var entry = symbols.GetEntry(prefix + ".pdb")!.Open()) entry.CopyTo(pdb);
        pdb.Position = 0;
        using var provider = MetadataReaderProvider.FromPortablePdbStream(pdb, MetadataStreamOptions.LeaveOpen);
        var header = provider.GetMetadataReader().DebugMetadataHeader ?? throw new InvalidDataException("Missing portable PDB header.");
        var id = new BlobContentId(header.Id);
        var directory = pe.ReadDebugDirectory();
        var entryId = directory.Single(e => e.Type == DebugDirectoryEntryType.CodeView);
        var codeView = pe.ReadCodeViewDebugDirectoryData(entryId);
        if (!entryId.IsPortableCodeView || codeView.Guid != id.Guid || entryId.Stamp != id.Stamp || codeView.Age != 1)
            throw new InvalidDataException("Portable PDB identity differs from the packaged assembly.");
        var checksum = pe.ReadPdbChecksumDebugDirectoryData(directory.Single(e => e.Type == DebugDirectoryEntryType.PdbChecksum));
        // Deterministic portable PDBs are hashed with the content ID field zeroed.
        Array.Clear(pdb.GetBuffer(), header.IdStartOffset, header.Id.Length);
        using var hash = IncrementalHash.CreateHash(new HashAlgorithmName(checksum.AlgorithmName));
        hash.AppendData(pdb.GetBuffer().AsSpan(0, checked((int)pdb.Length)));
        if (!hash.GetHashAndReset().AsSpan().SequenceEqual(checksum.Checksum.AsSpan()))
            throw new InvalidDataException("Portable PDB checksum differs from the packaged assembly.");
    }
}
