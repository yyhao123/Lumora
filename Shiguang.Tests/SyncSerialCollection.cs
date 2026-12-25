namespace Shiguang.Tests;

// Sync tests drive real SQLite + crypto and are CPU-heavy; load
// starves Avalonia dispatcher tests into thread-ownership
// races. Serialize this collection against the rest of the suite.
[CollectionDefinition("SyncSerial", DisableParallelization = true)]
public sealed class SyncSerialCollection
{
}
