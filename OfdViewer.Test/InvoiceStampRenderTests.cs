using OFDViewer.Render;
using OFDViewer.Render.DataModels;
using SkiaSharp;
using Xunit;

namespace OFDViewer.Tests;

public class InvoiceStampRenderTests
{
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
