using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace AwAUI.Render.Raster;

/// <summary>
/// 渲染热点用的并行分派器：在非 STA 线程上直接委托 <see cref="Parallel.For"/>；
/// 在 Windows STA UI 线程上改用无消息泵等待的工作窃取（ThreadPool MTA 辅助线程 + 调用线程共同执行 +
/// <see cref="SpinWait.SpinOnce(int)"/> 禁止 <c>Thread.Sleep(1)</c>），避免 <see cref="Parallel.For"/> 内部的
/// <c>Task.Wait</c> / <c>Monitor.Wait</c> 触发 CLR STA COM/Win32 消息泵导致 <c>WM_PAINT</c> 跨窗口重入破坏共享渲染后端状态。
/// </summary>
internal static class StaSafeParallel
{
    static bool IsStaThread() =>
        OperatingSystem.IsWindows() && Thread.CurrentThread.GetApartmentState() == ApartmentState.STA;

    public static void For(int count, Action<int> body)
    {
        if (count <= 0) return;
        if (count == 1)
        {
            body(0);
            return;
        }
        if (!IsStaThread())
        {
            Parallel.For(0, count, body);
            return;
        }

        int workers = Math.Min(count, Math.Max(1, Environment.ProcessorCount));
        if (workers <= 1)
        {
            for (int i = 0; i < count; i++) body(i);
            return;
        }

        var state = new ActionState(count, workers - 1, body);
        for (int w = 0; w < workers - 1; w++)
            ThreadPool.UnsafeQueueUserWorkItem(static s => s.RunWorker(), state, preferLocal: false);

        state.RunInline();

        var spin = default(SpinWait);
        while (Volatile.Read(ref state.Remaining) > 0)
            spin.SpinOnce(sleep1Threshold: -1);

        state.Error?.Throw();
    }

    public static void For<TLocal>(
        int count,
        Func<TLocal> localInit,
        Func<int, TLocal, TLocal> body,
        Action<TLocal> localFinally)
    {
        if (count <= 0) return;
        if (count == 1)
        {
            var local = localInit();
            try { local = body(0, local); }
            finally { localFinally(local); }
            return;
        }
        if (!IsStaThread())
        {
            Parallel.For(
                0,
                count,
                localInit,
                (i, _, local) => body(i, local),
                localFinally);
            return;
        }

        int workers = Math.Min(count, Math.Max(1, Environment.ProcessorCount));
        if (workers <= 1)
        {
            var local = localInit();
            try
            {
                for (int i = 0; i < count; i++)
                    local = body(i, local);
            }
            finally
            {
                localFinally(local);
            }
            return;
        }

        var state = new LocalState<TLocal>(count, workers - 1, localInit, body, localFinally);
        for (int w = 0; w < workers - 1; w++)
            ThreadPool.UnsafeQueueUserWorkItem(static s => s.RunWorker(), state, preferLocal: false);

        state.RunInline();

        var spin = default(SpinWait);
        while (Volatile.Read(ref state.Remaining) > 0)
            spin.SpinOnce(sleep1Threshold: -1);

        state.Error?.Throw();
    }

    sealed class ActionState(int count, int backgroundWorkers, Action<int> body)
    {
        int _next;
        public int Remaining = backgroundWorkers;
        public ExceptionDispatchInfo? Error;

        public void RunInline()
        {
            try
            {
                int i;
                while (Volatile.Read(ref Error) is null && (i = Interlocked.Increment(ref _next) - 1) < count)
                    body(i);
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref Error, ExceptionDispatchInfo.Capture(ex), null);
            }
        }

        public void RunWorker()
        {
            try
            {
                RunInline();
            }
            finally
            {
                Interlocked.Decrement(ref Remaining);
            }
        }
    }

    sealed class LocalState<TLocal>(
        int count,
        int backgroundWorkers,
        Func<TLocal> localInit,
        Func<int, TLocal, TLocal> body,
        Action<TLocal> localFinally)
    {
        int _next;
        public int Remaining = backgroundWorkers;
        public ExceptionDispatchInfo? Error;

        public void RunInline()
        {
            bool hasLocal = false;
            TLocal local = default!;
            try
            {
                int i;
                while (Volatile.Read(ref Error) is null && (i = Interlocked.Increment(ref _next) - 1) < count)
                {
                    if (!hasLocal)
                    {
                        local = localInit();
                        hasLocal = true;
                    }
                    local = body(i, local);
                }
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref Error, ExceptionDispatchInfo.Capture(ex), null);
            }
            finally
            {
                if (hasLocal)
                {
                    try { localFinally(local); }
                    catch (Exception ex) { Interlocked.CompareExchange(ref Error, ExceptionDispatchInfo.Capture(ex), null); }
                }
            }
        }

        public void RunWorker()
        {
            try
            {
                RunInline();
            }
            finally
            {
                Interlocked.Decrement(ref Remaining);
            }
        }
    }
}
