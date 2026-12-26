using System;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;

namespace AwAUI.Desktop.UnitTests;

[Collection(nameof(RunRootCollection))]
public sealed class Win32MultiWindowPaintReentrancyTests
{
    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int UpdateWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int InvalidateRect(IntPtr hWnd, IntPtr lpRect, int bErase);

    [Fact]
    public void Secondary_window_with_many_uncached_paths_renders_first_frame_while_owner_is_dirty()
    {
        if (!OperatingSystem.IsWindows()) return;

        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try { RunMultiWindowScenario(); }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
        })
        {
            IsBackground = true,
            Name = "Win32MultiWindowPaintReentrancyTest",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Win32 multi-window test thread timed out.");
        error?.Throw();
    }

    static void RunMultiWindowScenario()
    {
        string logPath = Path.Combine(Path.GetTempPath(), $"awaui-reentrant-test-{Guid.NewGuid():N}.log");
        string? prevLog = Environment.GetEnvironmentVariable("AWAUI_WIN32_LOG");
        Environment.SetEnvironmentVariable("AWAUI_WIN32_LOG", logPath);
        try
        {
            var app = new MultiWindowProbeApp();
            using var builder = AwAppBuilder.Create().UseSynchronizationContext();
            int exitCode = builder.RunApplication(app, Array.Empty<string>());

            string logText = File.Exists(logPath) ? File.ReadAllText(logPath) : "";
            Assert.Equal(0, exitCode);
            Assert.Equal("Win32", app.PlatformName);
            Assert.True(app.ChildPresentedOnShow, $"Child window failed to render first frame on Show(): {app.ChildFirstFrameSummary}\nLog:\n{logText}");
            Assert.True(app.OwnerCompletedDeferredFrame, $"Owner window did not complete its pending frame after child window opened. {app.Diagnostics}\nLog:\n{logText}");
            Assert.True(app.CrossWindowNestedPaintDeferredCleanly, $"Nested cross-window UpdateWindow inside Paint must defer and complete after outer Paint exits. {app.Diagnostics}\nLog:\n{logText}");
            Assert.False(
                logText.Contains("Unhandled exception", StringComparison.Ordinal),
                "Unexpected WndProc exception:\n" + logText);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AWAUI_WIN32_LOG", prevLog);
            try { if (File.Exists(logPath)) File.Delete(logPath); } catch (IOException) { }
        }
    }

    sealed class MultiWindowProbeApp : Application
    {
        readonly State<int> _ownerTick = new(0);
        readonly State<int> _childTick = new(0);

        public string PlatformName { get; private set; } = "";
        public bool ChildPresentedOnShow { get; private set; }
        public string ChildFirstFrameSummary { get; private set; } = "";
        public bool OwnerCompletedDeferredFrame { get; private set; }
        public bool CrossWindowNestedPaintDeferredCleanly { get; private set; }
        public string Diagnostics { get; private set; } = "";

        protected override void ConfigureMainWindow(WindowOptions options)
        {
            options.Title = "Owner";
            options.Size = new Size(420, 320);
        }

        protected override Node CreateMainView() => new OwnerView(_ownerTick);

        public override void OnFrameworkInitializationCompleted()
        {
            base.OnFrameworkInitializationCompleted();
            var owner = WindowManager!.MainWindow!;
            var lifetime = (DesktopApplicationLifetime)Lifetime!;
            PlatformName = lifetime.PlatformBackend!.Name;
            var dispatcher = lifetime.PlatformBackend!.Dispatcher!;

            owner.Opened += openedWin => _ = Task.Run(async () =>
            {
                var step1Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var ownerDeferredAfterShow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var ownerDeferredAfterNestedPaint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                Window? child = null;
                long ownerFrameBeforeChild = 0;
                long ownerFrameDuringChildBuild = 0;
                bool triggeredNestedOwnerPaint = false;
                int stage = 0;

                // Ensure owner has rendered its initial frame before starting the scenario.
                await Task.Delay(50).ConfigureAwait(false);

                dispatcher.Post(() =>
                {
                    owner.Host!.FrameCompleted += host =>
                    {
                        if (stage == 1 && host.Root.FrameNumber > ownerFrameBeforeChild)
                            ownerDeferredAfterShow.TrySetResult();
                        else if (stage == 2 && triggeredNestedOwnerPaint && host.Root.FrameNumber > ownerFrameDuringChildBuild)
                            ownerDeferredAfterNestedPaint.TrySetResult();
                    };

                    ownerFrameBeforeChild = owner.Host.Root.FrameNumber;
                    stage = 1;
                    // Dirty the owner window immediately before opening the secondary window (simulates closing UserMenu).
                    _ownerTick.Value++;

                    var ownerHwnd = owner.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;

                    child = new Window(new WindowOptions
                    {
                        Title = "Secondary",
                        Size = new Size(520, 380),
                        Decorations = WindowDecorations.ExtendClientArea,
                        StartupLocation = WindowStartupLocation.CenterOwner,
                    })
                    {
                        Owner = owner,
                        Content = new HeavySvgChildView(_childTick, () =>
                        {
                            // On the second build (when _childTick == 1), synchronously invoke UpdateWindow(ownerHwnd)
                            // while child's Win32Window.Paint() is active to prove cross-window WM_PAINT is deferred safely.
                            if (!triggeredNestedOwnerPaint && _childTick.Peek() == 1 && ownerHwnd != IntPtr.Zero)
                            {
                                ownerFrameDuringChildBuild = owner.Host!.Root.FrameNumber;
                                _ownerTick.Value++;
                                _ = InvalidateRect(ownerHwnd, IntPtr.Zero, 0);
                                _ = UpdateWindow(ownerHwnd);
                                CrossWindowNestedPaintDeferredCleanly = owner.Host!.Root.FrameNumber == ownerFrameDuringChildBuild;
                                triggeredNestedOwnerPaint = true;
                            }
                        }),
                    };
                    child.Show();

                    ChildPresentedOnShow = child.Host?.LastFrame.Rendered == true && child.Host.LastFrame.Frame >= 2;
                    ChildFirstFrameSummary = child.Host?.LastFrame.ToString() ?? "(no host)";
                    step1Done.TrySetResult();
                });

                await step1Done.Task.ConfigureAwait(false);
                var completedAfterShow = await Task.WhenAny(ownerDeferredAfterShow.Task, Task.Delay(5000)).ConfigureAwait(false);

                var step2Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                dispatcher.Post(() =>
                {
                    long ownerFrameAfterShow = owner.Host!.Root.FrameNumber;
                    OwnerCompletedDeferredFrame = completedAfterShow == ownerDeferredAfterShow.Task
                        && ownerFrameAfterShow > ownerFrameBeforeChild;
                    Diagnostics += $"before={ownerFrameBeforeChild}, afterShow={ownerFrameAfterShow}, ownerLast={owner.Host.LastFrame}, childLast={child?.Host?.LastFrame}; ";
                    stage = 2;
                    _childTick.Value = 1;
                    step2Done.TrySetResult();
                });

                await step2Done.Task.ConfigureAwait(false);
                var completedAfterNested = await Task.WhenAny(ownerDeferredAfterNestedPaint.Task, Task.Delay(5000)).ConfigureAwait(false);

                dispatcher.Post(() =>
                {
                    long ownerFrameAfterNested = owner.Host!.Root.FrameNumber;
                    Diagnostics += $"triggered={triggeredNestedOwnerPaint}, duringBuild={ownerFrameDuringChildBuild}, afterNested={ownerFrameAfterNested}, ownerLast2={owner.Host.LastFrame}, childLast2={child?.Host?.LastFrame}";
                    // Also confirm owner actually painted its deferred frame after child exited Paint().
                    CrossWindowNestedPaintDeferredCleanly = CrossWindowNestedPaintDeferredCleanly
                        && triggeredNestedOwnerPaint
                        && completedAfterNested == ownerDeferredAfterNestedPaint.Task
                        && ownerFrameAfterNested > ownerFrameDuringChildBuild;
                    child?.Close();
                    lifetime.Shutdown(0);
                });
            });
        }
    }

    sealed class OwnerView(State<int> tick) : Component
    {
        protected override Node Build() => new Div
        {
            Style = "width:100%;height:100%;background:#e0f0ff;padding:12px;",
            Children = { new AwAUI.UI.Text("Owner tick=" + tick.Value) },
        };
    }

    sealed class HeavySvgChildView(State<int> tick, Action onBuild) : Component
    {
        protected override Node Build()
        {
            _ = tick.Value;
            onBuild();
            var box = new Div { Style = "width:100%;height:100%;background:#1e3a5f;display:flex;flex-wrap:wrap;gap:4px;padding:10px;" };
            for (int i = 0; i < 64; i++)
            {
                string d = $"M 2 2 C {4 + (i % 10)} 18 {18 - (i % 7)} 4 22 22 L {2 + (i % 11)} 20 Z";
                var svg = SvgDocument.Parse($"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24' width='24' height='24'><path d='{d}' fill='none' stroke='#ffffff' stroke-width='2'/></svg>");
                box.Children.Add(new AwAUI.UI.Svg(svg) { Style = "width:24px;height:24px;" });
            }
            return box;
        }
    }
}
