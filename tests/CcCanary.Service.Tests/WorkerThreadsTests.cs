using CcCanary.Core.Watch;

namespace CcCanary.Service.Tests;

[Collection("RealFreeze")]   // alone: it changes a setting of the whole process
public class WorkerThreadsTests
{
    [Fact]
    public void An_engine_gives_the_pool_enough_threads_before_anything_can_ring()
    {
        ThreadPool.SetMinThreads(Environment.ProcessorCount, Environment.ProcessorCount);
        using var t = new TempDir();
        using var e = new WatchEngine(new EngineOptions(t.Sub("cfg")));
        ThreadPool.GetMinThreads(out int workers, out int io);
        Assert.True(workers >= WorkerThreads.Minimum && io >= WorkerThreads.Minimum, workers + " " + io);
    }

    [Fact]
    public void A_minimum_that_is_already_higher_is_left()
    {
        ThreadPool.SetMinThreads(WorkerThreads.Minimum + 10, WorkerThreads.Minimum + 20);
        WorkerThreads.Ensure();
        ThreadPool.GetMinThreads(out int workers, out int io);
        Assert.Equal((WorkerThreads.Minimum + 10, WorkerThreads.Minimum + 20), (workers, io));
    }
}
