using System.Runtime.CompilerServices;
using CcCanary.Core.Ipc;

namespace CcCanary.Service.Tests;

/// <summary>The pipes of these tests are made by the account that runs them. Names that start with "CcCanaryUntrusted." keep the product's check (the tests of the check use them).</summary>
internal static class TestPipeTrust
{
    [ModuleInitializer]
    internal static void Allow() => PipeOwner.OwnAccountAllowed = name => !name.StartsWith("CcCanaryUntrusted.", StringComparison.Ordinal);
}
