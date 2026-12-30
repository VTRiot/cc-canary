namespace CcCanary.Core.Tests.Ipc;

// B36 (2026-12-16): the tests that time a named pipe (connect waits, talk time, the confirmation flows over a real pipe) or a lock's bound.
// Run alone: with the tests that start real processes in parallel, their 10 s waits ran out now and then (0 failures when the whole suite was not parallel).
[CollectionDefinition("PipeTiming", DisableParallelization = true)]
public sealed class PipeTimingCollection { }
