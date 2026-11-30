using OFDViewer.Render;
using OFDViewer.Render.DataModels;
using SkiaSharp;
using Xunit;

namespace OFDViewer.Tests;

public class InvoiceStampRenderTests
{
    [Fact]
    public void UpperArcEndCharactersHaveCompleteOppositelySlantedStrokes()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Samples", "signedFile.ofd");
        using var renderer = new OfdRenderer(path, new RenderConfig(508));
        using var page = SKBitmap.Decode(renderer.RenderPageToBitmap());

        // 每毫米 20 像素。按两个字各自的 3 × 3 mm 边界取样。
        CheckStrokes(page, 1856, 304, -5); // 全
        CheckStrokes(page, 2288, 303, 5);  // 章
    }

    private static void CheckStrokes(SKBitmap page, int left, int top, int horizontalStep)
    {
        bool HasInk(int x, int y)
        {
            if (x < 0 || x >= 60 || y < 0 || y >= 60) return false;
            var pixel = page.GetPixel(left + x, top + y);
            return pixel.Red - pixel.Green > 100;
        }

        var bounds = SKRectI.Empty;
        int ink = 0, alongStroke = 0, mirrored = 0;
        for (int y = 0; y < 60; y++)
        for (int x = 0; x < 60; x++)
        {
            if (!HasInk(x, y)) continue;
            var point = new SKRectI(x, y, x + 1, y + 1);
            bounds = SKRectI.Union(bounds, point);
            ink++;
            // 两端字的横画分别旋转约 ±71°，沿横画取样应比沿镜像方向更常命中。
            if (FollowsStroke(x, y, horizontalStep)) alongStroke++;
            if (FollowsStroke(x, y, -horizontalStep)) mirrored++;
        }

        Assert.True(ink > 140 && bounds.Width >= 30 && bounds.Height >= 30,
            $"Ink {ink}, bounds {bounds}");
        Assert.True(alongStroke > mirrored, $"Along stroke {alongStroke}, mirrored {mirrored}");

        bool FollowsStroke(int x, int y, int step)
        {
            for (int dy = 1; dy <= 14; dy++)
            {
                int dx = (int)Math.Round(step * dy / 14.0);
                if (!HasInk(x + dx, y + dy)) return false;
            }
            return true;
        }
    }

    [Fact]
    public void InvoiceOverlaysBothRingsAndTextOnlyInsideSignatureBoundary()
    {
        // 254 DPI 对应每毫米 10 像素，章面边界为 (900, 80, 300, 200)。
        var path = Path.Combine(AppContext.BaseDirectory, "Samples", "signedFile.ofd");
        using var renderer = new OfdRenderer(path, new RenderConfig(254));
        using var stamped = SKBitmap.Decode(renderer.RenderPageToBitmap());
        renderer.RootDocument.DefaultOFDDocument.SignDocs.Clear();
        using var original = SKBitmap.Decode(renderer.RenderPageToBitmap());

        int outerRing = 0, innerRing = 0, centerText = 0;
        for (int y = 0; y < stamped.Height; y++)
        for (int x = 0; x < stamped.Width; x++)
        {
            var pixel = stamped.GetPixel(x, y);
            if (pixel == original.GetPixel(x, y)) continue;
            Assert.InRange(x, 900, 1199);
            Assert.InRange(y, 80, 279);
            Assert.True(pixel.Red >= pixel.Green && pixel.Red >= pixel.Blue);
            if (pixel.Red - pixel.Green < 100) continue;
            if (x is >= 1045 and <= 1055 && y is >= 271 and <= 279) outerRing++;
            if (x is >= 1045 and <= 1055 && y is >= 261 and <= 265) innerRing++;
            if (x is >= 975 and <= 1125 && y is >= 176 and <= 204) centerText++;
        }
        Assert.True(outerRing > 0);
        Assert.True(innerRing > 0);
        Assert.True(centerText > 0);
    }
}
