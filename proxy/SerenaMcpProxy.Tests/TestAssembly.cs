using System.Runtime.Versioning;
using Xunit;

// Proxy tests start real processes and use shared machine resources (ports, instances, one Serena config),
// so they run one at a time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

// Same platform scope as the proxy itself: the instance registry is Windows/Linux only.
[assembly: SupportedOSPlatform("windows")]
[assembly: SupportedOSPlatform("linux")]
