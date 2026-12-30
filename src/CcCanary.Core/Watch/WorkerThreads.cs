namespace CcCanary.Core.Watch;

/// <summary>
/// The breaks of the decoy locks, the change notices, the answers and the pipes all come on the threads of the shared pool. With the pool's own minimum (one thread per processor) it adds only one or two threads a second once all are
/// busy, and an answer keeps its thread for seconds: a ring that came then waited 2 to 8 s for a thread (measured 2026-12-25: 16 threads asleep on a machine of 16 processors, 4 on one of 4). A higher minimum costs nothing until the threads are asked for.
/// </summary>
public static class WorkerThreads
{
    /// <summary>At most three threads for each of 64 places (a ring, the answers after it, the putting back of the locks) and 20 for the pipes, rounded up.</summary>
    public const int Minimum = 256;

    public static void Ensure()
    {
        ThreadPool.GetMinThreads(out int workers, out int io);
        if (workers < Minimum || io < Minimum) ThreadPool.SetMinThreads(Math.Max(workers, Minimum), Math.Max(io, Minimum));
    }
}
