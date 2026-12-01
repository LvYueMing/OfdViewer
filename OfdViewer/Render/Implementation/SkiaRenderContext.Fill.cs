using OFDViewer.Models.BaseType;
using OFDViewer.Models.Enums;
using OFDViewer.Models.PageDesc;
using OFDViewer.Models.PageDesc.Colors;
using SkiaSharp;

namespace OFDViewer.Render.Implementation;

/// <summary>
/// 将 OFD 渐变和底纹转换为 Skia 着色器，并管理着色器在单个图元绘制期间的使用与释放。
/// </summary>
public partial class SkiaRenderContext
{
    private SKShader? _fillShader;

    /// <summary>
    /// 为当前图元创建一次填充着色器，供其路径或所有字形共用。
    /// </summary>
    /// <param name="page">当前页面的渲染上下文。</param>
    /// <param name="fill">图元使用的 OFD 填充颜色，可包含渐变或底纹定义。</param>
    /// <param name="unit">正在绘制的图元，用于确定底纹的坐标原点和变换。</param>
    /// <param name="renderer">用于解析 OFD 颜色并绘制底纹单元内容的渲染器。</param>
    /// <returns>绘制结束时应释放的作用域。纯色绘制且没有外层着色器时返回 <see langword="null"/>。</returns>
    internal IDisposable? BeginFill(RenderContextObject page, CT_Color? fill, CT_GraphicUnit unit, OfdRenderer renderer)
    {
        if (fill?.ColorItem == null && _fillShader == null) return null;
        var shader = fill?.ColorItem == null ? null : CreateFillShader(page, fill, unit, renderer);
        var scope = new FillScope(this, shader, _fillShader);
        _fillShader = shader;
        return scope;
    }

    /// <summary>
    /// 保存外层填充状态，并负责在本次绘制结束时释放当前图元的着色器。
    /// </summary>
    /// <param name="context">使用该填充的 Skia 渲染上下文。</param>
    /// <param name="shader">本次绘制拥有的着色器，纯色填充时为空。</param>
    /// <param name="previous">进入作用域前使用的着色器。</param>
    private sealed class FillScope(SkiaRenderContext context, SKShader? shader, SKShader? previous) : IDisposable
    {
        /// <summary>
        /// 解除复用画笔与着色器的绑定，恢复外层填充状态，并释放本次绘制使用的着色器。
        /// </summary>
        public void Dispose()
        {
            // 复用画笔可能仍引用当前着色器，先解除绑定，再释放本次绘制使用的资源。
            context._reusablePaint.Shader = null;
            context._fillShader = previous;
            shader?.Dispose();
        }
    }

    /// <summary>
    /// 根据 OFD 填充类型创建轴向渐变、径向渐变、底纹或高洛德网格着色器。
    /// </summary>
    /// <param name="page">用于解析模板颜色资源和跟踪嵌套底纹的页面上下文。</param>
    /// <param name="fill">包含具体填充类型及其参数的 OFD 颜色定义。</param>
    /// <param name="unit">使用填充的图元，提供底纹定位所需的边界和变换。</param>
    /// <param name="renderer">负责解析颜色及绘制底纹内的图元。</param>
    /// <returns>由调用方释放的着色器，无法构造时返回 <see langword="null"/>。</returns>
    private SKShader? CreateFillShader(RenderContextObject page, CT_Color fill, CT_GraphicUnit unit, OfdRenderer renderer)
    {
        float scale = MmToPixel;
        // 将 OFD 的毫米坐标转换为当前分辨率下的像素坐标。
        SKPoint Point(ST_Pos p) => new((float)p.X * scale, (float)p.Y * scale);
        // 按当前页面或模板的资源解析颜色，再转换为 Skia 颜色。
        SKColor Color(CT_Color c) => new(renderer.ConvertToARGB(c, this, page.IsTemplate).ToUInt32());

        switch (fill.ColorItem)
        {
            case CT_AxialShd axial:
            {
                var start = Point(axial.StartPoint);
                var axis = Point(axial.EndPoint) - start;
                return Gradient(axial.Segment.Select(s => (Color(s.Color), s.Position, s.PositionSpecified)),
                    (int)axial.MapType, (int)axial.Extend, axial.MapUnit * scale, axis.Length,
                    (factor, colors, stops, tile) => SKShader.CreateLinearGradient(start,
                        start + new SKPoint(axis.X * factor, axis.Y * factor), colors, stops, tile));
            }
            case CT_RadialShd radial:
            {
                var start = Point(radial.StartPoint);
                var end = Point(radial.EndPoint);
                float length = (end - start).Length;
                float r1 = (float)radial.StartRadius * scale;
                float r2 = (float)radial.EndRadius * scale;
                float ratio = (float)Math.Sqrt(1 - radial.Eccentricity * radial.Eccentricity);
                var ellipse = SKMatrix.Concat(SKMatrix.CreateRotationDegrees((float)radial.Angle),
                    SKMatrix.CreateScale(1, ratio));
                if (!ellipse.TryInvert(out var inverse)) return null;
                start = inverse.MapPoint(start);
                var axis = inverse.MapPoint(end) - start;
                var shader = Gradient(radial.Segment.Select(s => (Color(s.Color), s.Position, s.PositionSpecified)),
                    (int)radial.MapType, (int)radial.Extend, radial.MapUnit * scale,
                    length > 0 ? length : Math.Abs(r2 - r1),
                    (factor, colors, stops, tile) => SKShader.CreateTwoPointConicalGradient(start, r1,
                        start + new SKPoint(axis.X * factor, axis.Y * factor), r1 + (r2 - r1) * factor,
                        colors, stops, tile));
                if (shader == null || ellipse == SKMatrix.Identity) return shader;
                using (shader) return shader.WithLocalMatrix(ellipse);
            }
            case CT_Pattern pattern:
                return PatternShader(page, pattern, unit, renderer);
            case CT_GouraudShd mesh:
                return MeshShader(mesh.Points.Select(p => (p.X, p.Y, Color(p.Color), (int)p.EdgeFlag)),
                    0, mesh.Extend == 1 ? Color(mesh.BackColor) : SKColors.Transparent);
            case CT_LaGouraudShd lattice when lattice.VerticesPerRow >= 2:
                return MeshShader(lattice.Point.Select(p => (p.X, p.Y, Color(p.Color), 0)),
                    lattice.VerticesPerRow, lattice.Extend == 1 ? Color(lattice.BackColor) : SKColors.Transparent);
            default:
                return null;
        }
    }

    /// <summary>
    /// 补齐省略的颜色段位置，根据映射方式确定渐变周期，并控制起点和终点以外的可见范围。
    /// </summary>
    /// <param name="segments">按渐变顺序排列的颜色段，包含颜色、位置以及位置是否显式指定。</param>
    /// <param name="map">映射方式，0 表示直接渐变，1 表示重复，2 表示镜像重复。</param>
    /// <param name="extend">延伸标志，位 1 允许向起点外延伸，位 2 允许向终点外延伸，两者可组合。</param>
    /// <param name="unit">一个映射周期的长度，单位为像素。</param>
    /// <param name="length">完整渐变区间的参考长度，单位为像素，用于换算周期比例。</param>
    /// <param name="create">按给定比例、颜色、位置和平铺方式构造轴向或径向着色器的回调。</param>
    /// <returns>应用延伸规则后的渐变着色器。颜色段不足两个或创建失败时返回 <see langword="null"/>。</returns>
    private static SKShader? Gradient(IEnumerable<(SKColor color, double position, bool specified)> segments,
        int map, int extend, double unit, float length,
        Func<float, SKColor[], float[], SKShaderTileMode, SKShader> create)
    {
        var items = segments.ToArray();
        if (items.Length < 2) return null;
        var colors = items.Select(s => s.color).ToArray();
        var stops = items.Select(s => (float)s.position).ToArray();
        if (!items[^1].specified) stops[^1] = 1;
        int previous = 0;
        for (int i = 1; i < items.Length; i++)
        {
            if (!items[i].specified && i != items.Length - 1) continue;
            for (int j = previous + 1; j < i; j++)
                stops[j] = stops[previous] + (stops[i] - stops[previous]) * (j - previous) / (i - previous);
            previous = i;
        }
        var tile = map switch { 1 => SKShaderTileMode.Repeat, 2 => SKShaderTileMode.Mirror, _ => SKShaderTileMode.Clamp };
        float factor = map != 0 && unit > 0 && length > 0 ? (float)(unit / length) : 1;
        var shader = create(factor, colors, stops, tile);
        if (shader == null || extend == 3) return shader;
        // 在完整轴线或两圆之间裁切重复周期，分别控制起点和终点外的可见性。
        using (shader)
        {
            SKColor before = (extend & 1) != 0 ? SKColors.White : SKColors.Transparent;
            SKColor after = (extend & 2) != 0 ? SKColors.White : SKColors.Transparent;
            using var mask = extend == 0
                ? create(1, [SKColors.White, SKColors.White], [0, 1], SKShaderTileMode.Decal)
                : create(1, [before, SKColors.White, SKColors.White, after], [0, 0, 1, 1], SKShaderTileMode.Clamp);
            return SKShader.CreateCompose(shader, mask, SKBlendMode.DstIn);
        }
    }

    /// <summary>
    /// 录制一个底纹单元，再按指定步长、参照原点和镜像方式平铺。
    /// </summary>
    /// <param name="page">记录当前正在绘制的底纹，用于识别循环引用。</param>
    /// <param name="pattern">底纹单元的内容、尺寸、平铺步长及变换。</param>
    /// <param name="unit">使用底纹的图元，在相对页面定位时提供坐标变换。</param>
    /// <param name="renderer">用于绘制底纹单元内各个页面块的渲染器。</param>
    /// <returns>平铺底纹的着色器。单元缺失、尺寸无效或发生循环引用时返回 <see langword="null"/>。</returns>
    private SKShader? PatternShader(RenderContextObject page, CT_Pattern pattern, CT_GraphicUnit unit, OfdRenderer renderer)
    {
        if (pattern.CellContent == null || !(pattern.Width > 0 && pattern.Height > 0) ||
            !page.ActivePatterns.Add(pattern)) return null;
        try
        {
            float scale = MmToPixel;
            var cell = SKRect.Create((float)pattern.Width * scale, (float)pattern.Height * scale);
            var tile = SKRect.Create(Math.Max(cell.Width, (float)pattern.XStep * scale),
                Math.Max(cell.Height, (float)pattern.YStep * scale));
            using var picture = RecordPicture(tile, () =>
            {
                Canvas.ClipRect(cell);
                foreach (var block in pattern.CellContent.PageBlockItems ?? []) renderer.RenderPageBlock(page, block);
            });
            var matrix = OfdRenderer.VectorMatrix(pattern.CTM, scale);
            if (pattern.RelativeTo == PatternRelativeTo.Page)
            {
                var origin = SKMatrix.CreateTranslation((float)unit.Boundary.X * scale, (float)unit.Boundary.Y * scale);
                if (SKMatrix.Concat(origin, OfdRenderer.VectorMatrix(unit.CTM, scale)).TryInvert(out var inverse))
                    matrix = SKMatrix.Concat(inverse, matrix);
            }
            var mode = pattern.ReflectMethod;
            return picture.ToShader(mode is PatternReflectMethod.Column or PatternReflectMethod.RowAndColumn
                    ? SKShaderTileMode.Mirror : SKShaderTileMode.Repeat,
                mode is PatternReflectMethod.Row or PatternReflectMethod.RowAndColumn
                    ? SKShaderTileMode.Mirror : SKShaderTileMode.Repeat, matrix, tile);
        }
        finally
        {
            page.ActivePatterns.Remove(pattern);
        }
    }

    /// <summary>
    /// 将高洛德网格拆成三角形，在每个三角形内插值顶点颜色，并将绘制结果录制为填充着色器。
    /// </summary>
    /// <param name="source">依次给出的控制点，每个点包含毫米坐标、颜色和三角形连接标志。</param>
    /// <param name="columns">格构网格每行的顶点数。为 0 时按控制点的连接标志组装自由网格。</param>
    /// <param name="background">三角形覆盖范围以外的背景色，可设为透明。</param>
    /// <returns>当前裁剪范围内的网格着色器。没有可绘制的三角形时返回 <see langword="null"/>。</returns>
    private SKShader? MeshShader(
        IEnumerable<(double x, double y, SKColor color, int flag)> source, int columns, SKColor background)
    {
        var points = source.ToArray();
        var positions = new List<SKPoint>();
        var colors = new List<SKColor>();
        // 将指定控制点的像素坐标和颜色同时追加到绘制数组。
        void Vertex(int i)
        {
            var p = points[i];
            positions.Add(new SKPoint((float)p.x * MmToPixel, (float)p.y * MmToPixel));
            colors.Add(p.color);
        }
        // 按三个控制点的索引顺序追加一个完整三角形。
        void Triangle(int a, int b, int c) { Vertex(a); Vertex(b); Vertex(c); }

        if (columns > 0)
        {
            for (int i = columns; i < points.Length; i++)
            {
                if (i % columns == 0) continue;
                Triangle(i - columns - 1, i - columns, i - 1);
                Triangle(i - columns, i, i - 1);
            }
        }
        else
        {
            int a = 0, b = 0, c = 0;
            for (int i = 0; i < points.Length;)
            {
                if (i == 0 || points[i].flag == 0)
                {
                    if (points.Length - i < 3) break;
                    a = i++;
                    b = i++;
                    c = i++;
                }
                else
                {
                    if (points[i].flag == 1) a = b;
                    b = c;
                    c = i++;
                }
                Triangle(a, b, c);
            }
        }
        if (positions.Count == 0) return null;
        var bounds = Canvas.LocalClipBounds;
        using var picture = RecordPicture(bounds, () =>
        {
            Canvas.DrawColor(background);
            using var paint = new SKPaint { Color = SKColors.White };
            Canvas.DrawVertices(SKVertexMode.Triangles, positions.ToArray(), colors.ToArray(), paint);
        });
        return picture.ToShader(SKShaderTileMode.Decal, SKShaderTileMode.Decal, bounds);
    }
}
