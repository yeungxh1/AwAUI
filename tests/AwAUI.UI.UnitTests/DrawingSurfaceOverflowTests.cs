using System;
using System.Globalization;
using AwAUI.Css;
using AwAUI.Graphics;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text.Testing;
using Xunit;

namespace AwAUI.UI.UnitTests;

/// <summary>
/// Issue #254 回归测试：<see cref="DrawingSurface"/>（<c>ClipToBounds = false</c>）的越界绘制（显式
/// <see cref="DrawingSurface.PaintOverflow"/> 与自动录制包围盒捕获）及大模糊半径 CSS <c>box-shadow</c>
/// 在 <see cref="UIHost.PartialRaster"/> 下移动/隐藏时不残留阴影拖影，与全量光栅逐像素一致。
/// </summary>
public class DrawingSurfaceOverflowTests
{
    static (UIHost Host, HeadlessWindow Window, HeadlessPlatform Platform) CreateHost(Node root, int width, int height, string css, bool partialRaster)
    {
        var platform = new HeadlessPlatform { DefaultScale = 1 };
        var window = (HeadlessWindow)platform.CreateWindow(new WindowOptions { Size = new Size(width, height) });
        var host = new UIHost(window, new SoftwareRenderBackend(), new TestTextEngine(), platform.Dispatcher);
        host.Pipeline.IncrementalPaint = partialRaster;
        host.PartialRaster = partialRaster;
        host.AddStyleSheet(css);
        host.Mount(root);
        return (host, window, platform);
    }

    static byte[] Pixels(HeadlessWindow window) => window.Framebuffer!.ToRgbaUnpremultiplied();

    static Node BuildPreviewScene(Thickness paintOverflow, bool clipToBounds = false)
    {
        var cardShadow = new BoxShadow(0f, 8f, 24f, -4f, Color.FromRgba(15, 23, 42, 110));
        var cardShadow2 = new BoxShadow(0f, 2f, 6f, 0f, Color.FromRgba(15, 23, 42, 50));
        return new Div
        {
            Id = "stage",
            Children =
            {
                new Div { Id = "bg-card", Children = { new Text("Background text for smear check") } },
                new Div
                {
                    Id = "preview-wrap",
                    Children =
                    {
                        new DrawingSurface
                        {
                            Id = "preview-surface",
                            ClipToBounds = clipToBounds,
                            PaintOverflow = paintOverflow,
                            Measure = static _ => new Size(160f, 80f),
                            Draw = ctx =>
                            {
                                var rr = new RoundRect(new Rect(0.5f, 0.5f, ctx.ContentBox.Width - 1f, ctx.ContentBox.Height - 1f), 12f);
                                ctx.DrawingContext.DrawBoxShadow(in rr, in cardShadow);
                                ctx.DrawingContext.DrawBoxShadow(in rr, in cardShadow2);
                                ctx.DrawingContext.FillRoundRect(in rr, new Paint(Color.FromRgb(255, 255, 255)));
                            },
                        },
                    },
                },
            },
        };
    }

    const string PreviewCss = """
        #stage { position: relative; width: 420px; height: 220px; background: #f8fafc; }
        #bg-card { position: absolute; left: 16px; top: 32px; width: 380px; height: 150px; background: #ffffff; color: #0f172a; font-size: 14px; }
        #preview-wrap { position: absolute; left: 48px; top: 44px; width: 160px; height: 80px; }
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unclipped_DrawingSurface_glide_and_hide_matches_full_raster_byte_for_byte(bool declarePaintOverflow)
    {
        var overflow = declarePaintOverflow ? new Thickness(48) : Thickness.Zero;
        var (incHost, incWin, incPlat) = CreateHost(BuildPreviewScene(overflow), 420, 220, PreviewCss, partialRaster: true);
        var (refHost, refWin, refPlat) = CreateHost(BuildPreviewScene(overflow), 420, 220, PreviewCss, partialRaster: false);

        incPlat.RunFrame();
        refPlat.RunFrame();
        Assert.True(Pixels(incWin).AsSpan().SequenceEqual(Pixels(refWin)), "Initial frame mismatch");

        var incWrap = incHost.Root.RootElement.ById("preview-wrap");
        var refWrap = refHost.Root.RootElement.ById("preview-wrap");
        var incSurface = (DrawingSurfaceElement)incHost.Root.RootElement.ById("preview-surface");
        var refSurface = (DrawingSurfaceElement)refHost.Root.RootElement.ById("preview-surface");

        // Simulate spring glide across 12 frames (large steps -> small steps)
        float[] steps = [64f, 84f, 106f, 126f, 144f, 158f, 169f, 177f, 183f, 187f, 189f, 190f];
        foreach (float x in steps)
        {
            string px = x.ToString("0.##", CultureInfo.InvariantCulture) + "px";
            incWrap.SetStyleOverride("left", px);
            refWrap.SetStyleOverride("left", px);
            incSurface.InvalidatePaint();
            refSurface.InvalidatePaint();

            incPlat.RunFrame();
            refPlat.RunFrame();
            Assert.True(
                Pixels(incWin).AsSpan().SequenceEqual(Pixels(refWin)),
                $"Shadow smear detected at left={px} (declarePaintOverflow={declarePaintOverflow})");
        }

        // Hiding the floating surface must completely clear its overflow shadow
        incWrap.SetStyleOverride("display", "none");
        refWrap.SetStyleOverride("display", "none");
        incPlat.RunFrame();
        refPlat.RunFrame();
        Assert.True(
            Pixels(incWin).AsSpan().SequenceEqual(Pixels(refWin)),
            $"Shadow residue remained after hiding (declarePaintOverflow={declarePaintOverflow})");
    }

    [Fact]
    public void Clipped_DrawingSurface_ignores_PaintOverflow_in_damage()
    {
        var (host, _, platform) = CreateHost(BuildPreviewScene(new Thickness(80), clipToBounds: true), 420, 220, PreviewCss, partialRaster: true);
        platform.RunFrame();

        var surface = (DrawingSurfaceElement)host.Root.RootElement.ById("preview-surface");
        surface.InvalidatePaint();
        platform.RunFrame();

        var damage = Assert.IsType<PixelRect>(host.LastDamage);
        // ContentBox is 160x80 at (48, 44); clipped surface must NOT inflate damage by PaintOverflow=80
        Assert.InRange(damage.Width, 160, 170);
        Assert.InRange(damage.Height, 80, 90);
    }

    [Fact]
    public void Large_blur_css_box_shadow_move_and_hide_matches_full_raster()
    {
        const string css = """
            #stage { position: relative; width: 420px; height: 220px; background: #ffffff; }
            #card {
                position: absolute;
                left: 56px;
                top: 48px;
                width: 140px;
                height: 72px;
                border-radius: 12px;
                background: #f1f5f9;
                box-shadow: 0 8px 24px -4px rgba(15, 23, 42, 0.45), 0 0 32px rgba(15, 23, 42, 0.25);
            }
            """;

        static Node Build() => new Div { Id = "stage", Children = { new Div { Id = "card" } } };

        var (incHost, incWin, incPlat) = CreateHost(Build(), 420, 220, css, partialRaster: true);
        var (refHost, refWin, refPlat) = CreateHost(Build(), 420, 220, css, partialRaster: false);

        incPlat.RunFrame();
        refPlat.RunFrame();
        Assert.True(Pixels(incWin).AsSpan().SequenceEqual(Pixels(refWin)));

        var incCard = incHost.Root.RootElement.ById("card");
        var refCard = refHost.Root.RootElement.ById("card");

        foreach (float x in new[] { 90f, 130f, 165f, 195f })
        {
            string px = x.ToString("0", CultureInfo.InvariantCulture) + "px";
            incCard.SetStyleOverride("left", px);
            refCard.SetStyleOverride("left", px);
            incPlat.RunFrame();
            refPlat.RunFrame();
            Assert.True(Pixels(incWin).AsSpan().SequenceEqual(Pixels(refWin)), $"CSS box-shadow smear at left={px}");
        }

        incCard.SetStyleOverride("display", "none");
        refCard.SetStyleOverride("display", "none");
        incPlat.RunFrame();
        refPlat.RunFrame();
        Assert.True(Pixels(incWin).AsSpan().SequenceEqual(Pixels(refWin)), "CSS box-shadow residue after hide");
    }

    [Fact]
    public void Inline_large_blur_box_shadow_toggle_matches_full_raster()
    {
        const string css = """
            #stage { width: 320px; height: 180px; padding: 60px; background: #ffffff; }
            #badge { display: inline; padding: 4px 10px; border-radius: 6px; background: #e2e8f0; box-shadow: 0 8px 24px rgba(15, 23, 42, 0.5); }
            """;

        static Node Build() => new Div
        {
            Id = "stage",
            Children = { new Div { Id = "line", Children = { new Text("before "), new Span { Id = "badge", Children = { new Text("pill") } }, new Text(" after") } } },
        };

        var (incHost, incWin, incPlat) = CreateHost(Build(), 320, 180, css, partialRaster: true);
        var (refHost, refWin, refPlat) = CreateHost(Build(), 320, 180, css, partialRaster: false);
        incHost.Pipeline.InlineFormattingEnabled = true;
        refHost.Pipeline.InlineFormattingEnabled = true;

        incPlat.RunFrame();
        refPlat.RunFrame();
        Assert.True(Pixels(incWin).AsSpan().SequenceEqual(Pixels(refWin)));

        incHost.Root.RootElement.ById("badge").SetStyleOverride("box-shadow", "none");
        refHost.Root.RootElement.ById("badge").SetStyleOverride("box-shadow", "none");
        incPlat.RunFrame();
        refPlat.RunFrame();
        Assert.True(Pixels(incWin).AsSpan().SequenceEqual(Pixels(refWin)), "Inline box-shadow residue after clearing shadow");
    }
}
