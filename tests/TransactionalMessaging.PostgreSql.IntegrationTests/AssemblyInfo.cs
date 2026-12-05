using Xunit;

// Test classes recreate shared tables in the same database. Keep their lifecycles
// sequential; concurrency tests still run competing workers explicitly.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
