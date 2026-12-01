using System.Diagnostics.Tracing;
using KeelMatrix.ParquetPrune;

internal static class SideEffectTests
{
    internal static async Task Run()
    {
        byte[] fixture = await File.ReadAllBytesAsync("tests/Fixtures/removed-temporal-decimal-arrow.parquet");
        string original = Environment.CurrentDirectory;
        using var source = new MemoryStream(fixture);
        using var output = new MemoryStream();
        var scratch = Directory.CreateTempSubdirectory("parquet-streams-");
        try
        {
            Environment.CurrentDirectory = scratch.FullName;
            using var network = new NetworkObserver();
            await ParquetPruner.PruneAsync(source, output, ["name"]);
            StreamTests.Assert(network.Requests == 0 && !scratch.EnumerateFileSystemInfos().Any());
        }
        finally
        {
            Environment.CurrentDirectory = original;
            scratch.Delete();
        }
    }

    private sealed class NetworkObserver : EventListener
    {
        internal int Requests;
        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name is "System.Net.Http" or "System.Net.Sockets" or "System.Net.NameResolution")
                EnableEvents(source, EventLevel.Informational);
        }
        protected override void OnEventWritten(EventWrittenEventArgs args)
        {
            if (args.EventName is "RequestStart" or "ConnectStart" or "ResolutionStart")
                Interlocked.Increment(ref Requests);
        }
    }
}
