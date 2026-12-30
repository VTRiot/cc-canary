using System.Runtime.CompilerServices;

namespace CcCanary.Service.Tests;

/// <summary>
/// What every test of this project starts with. The number of pool threads is NOT raised here: the engine does it itself (WorkerThreads). From 2026-12-13 to 2026-12-25 it was raised here only, which hid that the product lacked it.
/// </summary>
internal static class PoolSetup
{
    /// <summary>
    /// Head decoys of a place in these tests. The full set (256 folders, 515 files of 12 kinds) in every one of them made the virus scanner read about 100,000 files a run (office files and archives cost it most).
    /// The engine treats every decoy alike, so a small set of plain kinds shows the same; the tests that are about the full set ask for it: options with { Plan = null }. What is in the files is tested in CcCanary.Core.Tests.
    /// </summary>
    public const int Heads = 12;

#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Init()
    {
        CcCanary.Core.Places.PlacePaths.RealRootsForbiddenForTests = true;   // no test can place on, or remove from, a real drive root
        EngineOptions.TestPlan = CcCanary.Core.Decoys.DecoyPlan.Create(Heads, new[] { "txt", "md", "csv", "json" });
    }
#pragma warning restore CA2255
}
