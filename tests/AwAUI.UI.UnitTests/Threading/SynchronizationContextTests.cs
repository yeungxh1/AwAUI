using System;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text.Testing;
using AwAUI.Threading;
using Xunit;

namespace AwAUI.UI.UnitTests.Threading;

public class SynchronizationContextTests
{
    [Fact]
    public void Await_resumes_on_ui_thread_and_updates_state()
    {
        var platform = new HeadlessPlatform();
        var state = new State<int>(0);
        int uiThreadId = Environment.CurrentManagedThreadId;
        int resumedThreadId = -1;
        bool resumedHasContext = false;

        async Task RunAsync()
        {
            await Task.Run(() => Thread.Sleep(5));
            resumedThreadId = Environment.CurrentManagedThreadId;
            resumedHasContext = SynchronizationContext.Current is AwAUISynchronizationContext;
            state.Value = 42;
        }

        var prev = SynchronizationContext.Current;
        Task task;
        using (AwAUISynchronizationContext.Install(platform.Dispatcher))
        {
            Assert.IsType<AwAUISynchronizationContext>(SynchronizationContext.Current);
            task = RunAsync();
        }
        Assert.Same(prev, SynchronizationContext.Current);

        // Drain posted continuation on the UI thread via HeadlessPlatform.RunFrame()
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            platform.RunFrame();
            if (!task.IsCompleted) Thread.Sleep(5);
        }

        Assert.True(task.IsCompletedSuccessfully, task.Exception?.ToString() ?? task.Status.ToString());
        Assert.Equal(uiThreadId, resumedThreadId);
        Assert.True(resumedHasContext);
        Assert.Equal(42, state.Value);
    }

    [Fact]
    public void Send_runs_inline_on_ui_thread_and_marshals_with_exception_from_worker()
    {
        var platform = new HeadlessPlatform();
        var ctx = new AwAUISynchronizationContext(platform.Dispatcher);
        int uiThreadId = Environment.CurrentManagedThreadId;
        int inlineThreadId = -1;

        ctx.Send(_ => inlineThreadId = Environment.CurrentManagedThreadId, null);
        Assert.Equal(uiThreadId, inlineThreadId);

        int workerObservedThread = -1;
        var worker = Task.Run(() =>
        {
            ctx.Send(_ => workerObservedThread = Environment.CurrentManagedThreadId, null);
            Assert.Throws<InvalidOperationException>(() =>
                ctx.Send(_ => throw new InvalidOperationException("boom"), null));
        });

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!worker.IsCompleted && DateTime.UtcNow < deadline)
        {
            platform.RunFrame();
            if (!worker.IsCompleted) Thread.Sleep(5);
        }

        Assert.True(worker.IsCompletedSuccessfully, worker.Exception?.ToString() ?? worker.Status.ToString());
        Assert.Equal(uiThreadId, workerObservedThread);

        var copy = Assert.IsType<AwAUISynchronizationContext>(ctx.CreateCopy());
        Assert.Same(platform.Dispatcher, copy.Dispatcher);
    }

    [Fact]
    public void DesktopApplicationLifetime_opt_in_installs_and_restores_context()
    {
        var platform = new HeadlessPlatform();
        var lifetime = new DesktopApplicationLifetime(platform, new SoftwareRenderBackend(), new TestTextEngine())
        {
            UseSynchronizationContext = true,
        };
        var app = new Application { Lifetime = lifetime };
        Application.SetCurrent(app);
        SynchronizationContext? observedOnStartup = null;
        SynchronizationContext? observedOnOpen = null;
        var prev = SynchronizationContext.Current;
        try
        {
            lifetime.Startup += _ => observedOnStartup = SynchronizationContext.Current;
            var window = new Window(new WindowOptions { Title = "SyncTest", Size = new Size(160, 100) })
            {
                Content = new Div(),
            };
            window.Opened += w =>
            {
                observedOnOpen = SynchronizationContext.Current;
                w.Close();
            };
            lifetime.MainWindow = window;
            lifetime.Start();
        }
        finally
        {
            Application.ClearCurrent(app);
        }

        Assert.IsType<AwAUISynchronizationContext>(observedOnStartup);
        Assert.IsType<AwAUISynchronizationContext>(observedOnOpen);
        Assert.Same(prev, SynchronizationContext.Current);
    }

    [Fact]
    public void SingleViewApplicationLifetime_opt_in_installs_and_restores_context()
    {
        var platform = new HeadlessPlatform();
        var window = (HeadlessWindow)platform.CreateWindow(new WindowOptions { Size = new Size(160, 100) });
        var lifetime = new SingleViewApplicationLifetime(window, platform, new SoftwareRenderBackend(), new TestTextEngine())
        {
            UseSynchronizationContext = true,
            MainView = new Div(),
        };
        var app = new Application();
        var prev = SynchronizationContext.Current;
        using (lifetime.Attach(app))
        {
            var current = Assert.IsType<AwAUISynchronizationContext>(SynchronizationContext.Current);
            Assert.Same(platform.Dispatcher, current.Dispatcher);
        }
        Assert.Same(prev, SynchronizationContext.Current);
    }
}
