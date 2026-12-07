using Xunit;

// Proxy tests start real processes and use shared machine resources (ports, instances, one Serena config),
// so they run one at a time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
