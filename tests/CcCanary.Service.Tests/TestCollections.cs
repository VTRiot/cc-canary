namespace CcCanary.Service.Tests;

// B36 (2026-12-16): the Service tests that start real processes (B49a) or time a lock's bound (LockHoldTests) run alone.
// In parallel with the rest they were disturbed now and then (LockHoldTests' deadline test measured 713 ms against 800-2200 ms; it passed alone and on the rerun).
[CollectionDefinition("RealFreeze", DisableParallelization = true)]
public sealed class RealFreezeCollection { }
