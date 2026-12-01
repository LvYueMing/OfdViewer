using OFDViewer.Models.BaseStructure.Pages;
using OFDViewer.Models.BaseStructure.Resources.ResItems;
using OFDViewer.Models.BaseType;
using OFDViewer.Models.Enums;
using OFDViewer.Models.PageDesc;
using OFDViewer.Models.PageDesc.Colors;
using OFDViewer.Render.Abstractions;
using OFDViewer.Render.Implementation;
using SkiaSharp;

namespace OFDViewer.Render;

/// <summary>
/// 提供页面图元的裁剪、图像资源读取和坐标变换。
/// </summary>
public partial class OfdRenderer
{
    /// <summary>
    /// 根据多媒体资源标识读取图像，并将 TIFF 或 JBIG2 数据转为 PNG 供绘制使用。
    /// </summary>
    /// <param name="context">提供当前页面或模板资源的渲染上下文。</param>
    /// <param name="id">多媒体资源标识。</param>
    /// <returns>编码后的图像字节，引用无效或资源缺失时返回空值。</returns>
    private byte[]? ReadImageResource(IRenderContext context, ST_RefID id)
    {
        if (!id.IsValid) return null;
        var media = context.ResourceManager?.GetResource<MultiMedia>(id.ToString());
        if (media?.MediaFile == null) return null;
        string path = media.MediaFile.Path;
        var data = context.ResourceManager!.GetResourceFile(path);
        if (data == null || data.Length == 0) return null;
        string extension = Path.GetExtension(path).ToUpperInvariant();
        if (extension is ".TIF" or ".TIFF" || media.FormatString == "TIFF") return ConvertTIFF2PNG(data);
        if (extension is ".JB2" or ".JBIG2" || media.FormatString is "GBIG2" or "JBIG2") return ConvertJB2ToPNG(data);
        return data;
    }

    /// <summary>
    /// 将 OFD 仿射变换转换为 Skia 矩阵，并把平移量从毫米换算为像素。
    /// </summary>
    /// <param name="ctm">OFD 的六项仿射变换参数。</param>
    /// <param name="scale">每毫米对应的像素数。</param>
    /// <returns>转换后的矩阵，参数不足六项时返回单位矩阵。</returns>
    internal static SKMatrix VectorMatrix(ST_Array ctm, float scale)
    {
        if (ctm.Count < 6) return SKMatrix.Identity;
        var m = ctm.ToDoubleArray();
        return new SKMatrix((float)m[0], (float)m[2], (float)m[4] * scale,
            (float)m[1], (float)m[3], (float)m[5] * scale, 0, 0, 1);
    }

    /// <summary>
    /// 在临时图层绘制图元，合并同一裁剪区的各个区域，再依次应用各裁剪区。
    /// </summary>
    /// <param name="page">当前页面的渲染上下文。</param>
    /// <param name="skia">负责绘制和图层合成的 Skia 渲染上下文。</param>
    /// <param name="unit">带有裁剪区的图元。</param>
    private void RenderClippedObject(RenderContextObject page, SkiaRenderContext skia, CT_GraphicUnit unit)
    {
        var canvas = skia.Canvas;
        float scale = skia.MmToPixel;
        int state = canvas.Save();
        try
        {
            var box = unit.Boundary;
            canvas.ClipRect(SKRect.Create((float)box.X * scale, (float)box.Y * scale,
                (float)box.Width * scale, (float)box.Height * scale));
            canvas.SaveLayer();
            DrawPageBlock(page, unit);
            using var intersect = new SKPaint { BlendMode = SKBlendMode.DstIn };
            foreach (var clip in unit.Clips)
            {
                int layer = canvas.SaveLayer(intersect);
                canvas.Translate((float)box.X * scale, (float)box.Y * scale);
                foreach (var area in clip.Areas ?? [])
                {
                    int areaState = canvas.Save();
                    canvas.Concat(VectorMatrix(area.CTM, scale));
                    if (area.Path is { } path)
                    {
                        var boundary = path.Boundary;
                        canvas.Translate((float)boundary.X * scale, (float)boundary.Y * scale);
                        canvas.ClipRect(SKRect.Create((float)boundary.Width * scale, (float)boundary.Height * scale));
                        canvas.Concat(VectorMatrix(path.CTM, scale));
                        skia.BeginPath();
                        ParseAndRenderPath(skia, skia, path.AbbreviatedData);
                        skia.CurrentPath.FillType = path.Rule == PathFillRule.EvenOdd
                            ? SKPathFillType.EvenOdd : SKPathFillType.Winding;
                        using var shape = new SKPaint { IsAntialias = true };
                        if (path.Fill) canvas.DrawPath(skia.CurrentPath, shape);
                        if (path.Stroke)
                        {
                            var parameters = GetDrawParam(path, new CT_Layer { DrawParam = area.DrawParam }, skia, page.IsTemplate);
                            shape.Style = SKPaintStyle.Stroke;
                            shape.StrokeWidth = (float)(path.LineWidth == 0 ? parameters.LineWidth : path.LineWidth) * scale;
                            shape.StrokeCap = path.Cap != Cap.Butt ? (SKStrokeCap)path.Cap : (SKStrokeCap)parameters.Cap;
                            shape.StrokeJoin = path.Join != Join.Miter ? (SKStrokeJoin)path.Join : (SKStrokeJoin)parameters.Join;
                            shape.StrokeMiter = (float)(path.MiterLimit == 0 ? parameters.MiterLimit : path.MiterLimit);
                            var dash = path.DashPattern.Count > 0 ? path.DashPattern : parameters.DashPattern;
                            if (dash.Count > 0)
                            {
                                var intervals = dash.ToDoubleArray().Select(d => (float)d * scale).ToArray();
                                using var effect = SKPathEffect.CreateDash(intervals, (float)(path.DashOffset == 0
                                    ? parameters.DashOffset : path.DashOffset) * scale);
                                shape.PathEffect = effect;
                            }
                            canvas.DrawPath(skia.CurrentPath, shape);
                        }
                    }
                    else if (area.Text != null)
                    {
                        RenderTextObject(page, area.Text);
                    }
                    canvas.RestoreToCount(areaState);
                }
                canvas.RestoreToCount(layer);
            }
        }
        finally
        {
            canvas.RestoreToCount(state);
        }
    }
}
