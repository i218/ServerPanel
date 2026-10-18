// Integration fixtures call SqliteConnection.ClearAllPools(), which is process-global.
// Do not let cleanup of one temporary database race another fixture's SQLite startup.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
