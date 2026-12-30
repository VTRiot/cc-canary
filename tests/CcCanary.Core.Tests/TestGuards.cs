using System.Runtime.CompilerServices;
using CcCanary.Core.Places;

namespace CcCanary.Core.Tests;

internal static class TestGuards
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Init()
    {
        PlacePaths.RealRootsForbiddenForTests = true;   // no test can place on, or remove from, a real drive root
        CcCanary.Core.Watch.WorkerThreads.Ensure();     // as the engine does in the product: the watches are tested here without an engine
    }
#pragma warning restore CA2255
}
