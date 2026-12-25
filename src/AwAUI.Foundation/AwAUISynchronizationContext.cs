using System;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace AwAUI.Threading;

/// <summary>
/// 基于 <see cref="IDispatcher"/> 的 UI 线程 <see cref="SynchronizationContext"/>。
/// 安装在 UI 线程上后，事件处理器或 ViewModel 中的 <c>await</c> 续延会自动回到该 UI 线程执行，
/// 避免跨线程触碰 <c>State&lt;T&gt;</c> 与元素树。
/// </summary>
public sealed class AwAUISynchronizationContext : SynchronizationContext
{
    readonly IDispatcher _dispatcher;

    /// <summary>创建一个把回调封送到 <paramref name="dispatcher"/> 的同步上下文。</summary>
    public AwAUISynchronizationContext(IDispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    /// <summary>承载回调的 UI 线程调度器。</summary>
    public IDispatcher Dispatcher => _dispatcher;

    /// <summary>在当前线程安装基于 <paramref name="dispatcher"/> 的 <see cref="AwAUISynchronizationContext"/>，释放返回句柄时恢复先前的上下文。</summary>
    public static IDisposable Install(IDispatcher dispatcher)
    {
        var context = new AwAUISynchronizationContext(dispatcher);
        var previous = Current;
        SetSynchronizationContext(context);
        return new InstallScope(previous);
    }

    /// <inheritdoc />
    public override void Post(SendOrPostCallback d, object? state)
    {
        if (d is null) throw new ArgumentNullException(nameof(d));
        _dispatcher.Post(() =>
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                d(state);
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        });
    }

    /// <inheritdoc />
    public override void Send(SendOrPostCallback d, object? state)
    {
        if (d is null) throw new ArgumentNullException(nameof(d));
        if (_dispatcher.CheckAccess())
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                d(state);
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
            return;
        }

        ExceptionDispatchInfo? captured = null;
        using var done = new ManualResetEventSlim(false);
        _dispatcher.Post(() =>
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                d(state);
            }
            catch (Exception ex)
            {
                captured = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                SetSynchronizationContext(previous);
                done.Set();
            }
        });
        done.Wait();
        captured?.Throw();
    }

    /// <inheritdoc />
    public override SynchronizationContext CreateCopy() => new AwAUISynchronizationContext(_dispatcher);

    sealed class InstallScope : IDisposable
    {
        SynchronizationContext? _previous;
        bool _disposed;

        public InstallScope(SynchronizationContext? previous) => _previous = previous;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            SetSynchronizationContext(_previous);
            _previous = null;
        }
    }
}
