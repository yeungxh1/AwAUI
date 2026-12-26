using System;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Threading;
using AwAUI.Render.Raster;

namespace AwAUI.Rhi.D3D11.Tests;

public sealed class StaSafeParallelTests
{
    [Fact]
    public void For_executes_every_item_exactly_once_on_sta_and_mta_threads()
    {
        RunOnThread(sta: false, VerifyActionAndLocal);
        if (OperatingSystem.IsWindows())
            RunOnThread(sta: true, VerifyActionAndLocal);
    }

    [Fact]
    public void For_propagates_worker_exception_and_runs_local_finally_on_sta_thread()
    {
        RunOnThread(sta: OperatingSystem.IsWindows(), () =>
        {
            int initialized = 0;
            int finalized = 0;
            var ex = Assert.Throws<InvalidOperationException>(() =>
                StaSafeParallel.For(
                    64,
                    () =>
                    {
                        Interlocked.Increment(ref initialized);
                        return new object();
                    },
                    (i, local) =>
                    {
                        if (i == 17) throw new InvalidOperationException("boom-17");
                        return local;
                    },
                    _ => Interlocked.Increment(ref finalized)));

            Assert.Equal("boom-17", ex.Message);
            Assert.Equal(initialized, finalized);
        });
    }

    static void VerifyActionAndLocal()
    {
        const int count = 128;
        int[] hits = new int[count];
        StaSafeParallel.For(count, i => Interlocked.Increment(ref hits[i]));
        for (int i = 0; i < count; i++)
            Assert.Equal(1, hits[i]);

        int[] localHits = new int[count];
        var returned = new ConcurrentBag<int>();
        StaSafeParallel.For(
            count,
            () => 0,
            (i, sum) =>
            {
                Interlocked.Increment(ref localHits[i]);
                return sum + i;
            },
            sum => returned.Add(sum));

        for (int i = 0; i < count; i++)
            Assert.Equal(1, localHits[i]);

        long total = 0;
        foreach (int part in returned) total += part;
        Assert.Equal((long)count * (count - 1) / 2, total);
    }

    static void RunOnThread(bool sta, Action work)
    {
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try { work(); }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
        })
        {
            IsBackground = true,
        };
        if (sta && OperatingSystem.IsWindows())
            thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        error?.Throw();
    }
}
