using System;
using System.IO;
using SkiaSharp;
using OFDViewer.Render.Abstractions;
using OFDViewer.Render.DataModels;

namespace OFDViewer.Render.Implementation
{
    /// <summary>
    /// 基于SkiaSharp的渲染上下文实现
    /// 实现IRenderContext及所有辅助渲染接口
    /// </summary>
    public partial class SkiaRenderContext : IRenderContext, IGraphicRenderer, ITextRenderer, IImageRenderer, IPathRenderer
    {
        #region 私有字段
        /// <summary>
        /// 渲染目标位图
        /// </summary>
        private SKBitmap _bitmap;
        /// <summary>
        /// 渲染画布
        /// </summary>
        private SKCanvas _canvas;
        /// <summary>
        /// 渲染画笔
        /// </summary>

        /// <summary>
        /// 渲染配置
        /// </summary>
        private RenderConfig _config;
        /// <summary>
        /// 当前绘制路径
        /// </summary>
        private SKPath _currentPath;
        internal SKPath CurrentPath => _currentPath;
        internal SKCanvas Canvas => _canvas;

        /// <summary>
        /// 将绘制指令录制为可重复使用的图画，供底纹和网格渐变填充使用。
        /// </summary>
        /// <param name="bounds">录制内容在局部坐标系中的边界。</param>
        /// <param name="draw">在录制画布上执行绘制的回调。</param>
        /// <returns>包含绘制指令的图画，由调用方负责释放。</returns>
        internal SKPicture RecordPicture(SKRect bounds, Action draw)
        {
            // 绘图指令录制器，它记录“画什么、怎么画”，例如填充路径、绘制文字或图像。
            // 录制完成后得到一个 SKPicture，可以在其他画布上重放
            using var recorder = new SKPictureRecorder();
            var previousCanvas = _canvas;
            var previousPath = _currentPath;
            _canvas = recorder.BeginRecording(bounds);
            // BeginPath 会释放当前路径，录制前先解除对外层路径的引用。
            _currentPath = null!;
            try
            {
                draw();
                return recorder.EndRecording();
            }
            finally
            {
                // 即使回调抛出异常，也要释放录制路径并恢复外层绘制状态。
                _currentPath?.Dispose();
                _currentPath = previousPath;
                _canvas = previousCanvas;
            }
        }
        /// <summary>
        /// SKTypeface缓存，避免重复创建字体对象
        /// 缓存键：字体名称_字体粗细_斜体
        /// </summary>
        private readonly Dictionary<string, SKTypeface> _typefaceCache = new Dictionary<string, SKTypeface>();
        /// <summary>
        /// SKFont缓存，避免重复创建字体对象
        /// 缓存键：字体名称_字体粗细_斜体_字号_水平缩放
        /// </summary>
        private readonly Dictionary<string, SKFont> _fontCache = new Dictionary<string, SKFont>();
        /// <summary>
        /// Skia对象缓存锁，确保线程安全
        /// </summary>
        private readonly object _skiaCacheLock = new object();
        /// <summary>
        /// 可重用的SKPaint对象，避免频繁创建和销毁
        /// </summary>
        private readonly SKPaint _reusablePaint = new SKPaint();
        /// <summary>
        /// 可重用SKPaint的锁
        /// </summary>
        private readonly object _reusablePaintLock = new object();
        /// <summary>
        /// 毫米到像素的转换因子（只读）
        /// 预计算的转换因子，避免重复计算除法运算
        /// </summary>
        public float MmToPixel { get; private set; }

        /// <summary>
        /// 像素到毫米的转换因子（只读）
        /// 预计算的转换因子，避免重复计算除法运算
        /// </summary>
        public float PixelToMm { get; private set; }
        /// <summary>
        /// 资源管理器
        /// </summary>
        private IResourceManager _resourceManager;


        /// <summary>
        /// 是否已释放
        /// </summary>
        private bool _disposed;

        #endregion

        #region 单位转换与坐标适配

        /// <summary>
        /// 更新转换因子
        /// </summary>
        private void UpdateConversionFactors()
        {
            if (_config != null)
            {
                MmToPixel = _config.Dpi / 25.4f;
                PixelToMm = 25.4f / _config.Dpi;
            }
            else
            {
                MmToPixel = 96.0f / 25.4f; // 默认96 DPI
                PixelToMm = 25.4f / 96.0f;
            }
        }

        /// <summary>
        /// 将OFD毫米单位转换为SkiaSharp像素单位
        /// </summary>
        /// <param name="millimeters">OFD毫米值</param>
        /// <returns>像素值</returns>
        public float MillimetersToPixels(float millimeters)
        {
            return millimeters * MmToPixel;
        }

        /// <summary>
        /// 将SkiaSharp像素单位转换为OFD毫米单位
        /// </summary>
        /// <param name="pixels">像素值</param>
        /// <returns>OFD毫米值</returns>
        public float PixelsToMillimeters(float pixels)
        {
            return pixels * PixelToMm;
        }

        /// <summary>
        /// 转换OFD坐标到SkiaSharp坐标
        /// OFD和SkiaSharp都以左上角为原点，因此只需要进行单位转换
        /// </summary>
        /// <param name="x">OFD X坐标（毫米）</param>
        /// <param name="y">OFD Y坐标（毫米）</param>
        /// <returns>转换后的SkiaSharp坐标（像素）</returns>
        public SKPoint ConvertOfdToSkiaCoordinates(float x, float y)
        {
            return new SKPoint(MillimetersToPixels(x), MillimetersToPixels(y));
        }

        /// <summary>
        /// 转换OFD矩形到SkiaSharp矩形
        /// </summary>
        /// <param name="x">OFD X坐标（毫米）</param>
        /// <param name="y">OFD Y坐标（毫米）</param>
        /// <param name="width">OFD宽度（毫米）</param>
        /// <param name="height">OFD高度（毫米）</param>
        /// <returns>转换后的SkiaSharp矩形（像素）</returns>
        public SKRect ConvertOfdToSkiaRect(float x, float y, float width, float height)
        {
            float skX = MillimetersToPixels(x);
            float skY = MillimetersToPixels(y);
            float skWidth = MillimetersToPixels(width);
            float skHeight = MillimetersToPixels(height);
            return new SKRect(skX, skY, skX + skWidth, skY + skHeight);
        }

        #endregion

        #region 属性

        /// <summary>
        /// 渲染宽度
        /// </summary>
        public int Width { get; private set; }

        /// <summary>
        /// 渲染高度
        /// </summary>
        public int Height { get; private set; }

        /// <summary>
        /// 渲染配置
        /// </summary>
        public RenderConfig Config
        {
            get => _config;
            set
            {
                _config = value;
                UpdateConversionFactors();
            }
        }

        /// <summary>
        /// 资源管理器
        /// </summary>
        public IResourceManager ResourceManager
        {
            get => _resourceManager;
            set => _resourceManager = value;
        }

        #endregion

        #region 构造函数与析构函数

        /// <summary>
        /// 构造函数
        /// </summary>
        public SkiaRenderContext()
        {
            _config = new RenderConfig();
            // 初始化转换因子
            UpdateConversionFactors();
        }

        /// <summary>
        /// 析构函数
        /// </summary>
        ~SkiaRenderContext()
        {
            Dispose(false);
        }

        #endregion

        #region IRenderContext实现

        /// <summary>
        /// 初始化渲染上下文，绑定渲染目标
        /// </summary>
        /// <param name="width">渲染宽度（像素）</param>
        /// <param name="height">渲染高度（像素）</param>
        public void Initialize(int width, int height)
        {
            Width = width;
            Height = height;

            // 创建或重新创建位图
            if (_bitmap == null || _bitmap.Width != width || _bitmap.Height != height)
            {
                _bitmap?.Dispose();
                // 创建新的位图
                // 确保位图的颜色类型为Rgba8888，透明度为Premul
                // Premul:定义了透明度（Alpha）与 RGB 颜色值的计算关系，核心是 “预乘” 的概念
                // Skia 引擎（SKBitmap 是 Skia 库的封装）内部渲染时，默认使用预乘透明度计算，能避免颜色混合时的精度丢失，让渲染结果更准确、效率更高
                _bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
            }

            // 创建或重新创建画布
            _canvas?.Dispose();
            _canvas = new SKCanvas(_bitmap);

            // 设置初始渲染质量
            SetRenderQuality(_config.Quality);

            // 清空画布
            Reset();
        }

        /// <summary>
        /// 重置渲染上下文，清空画布并恢复初始状态
        /// </summary>
        public void Reset()
        {
            if (_canvas == null) return;

            // 清空画布，使用白色背景
            _canvas.Clear(SKColors.White);
        }

        /// <summary>
        /// 保存当前渲染状态
        /// </summary>
        public void SaveState()
        {
            _canvas?.Save();
        }

        /// <summary>
        /// 恢复之前保存的渲染状态
        /// </summary>
        public void RestoreState()
        {
            _canvas?.Restore();
        }

        /// <summary>
        /// 设置背景色
        /// </summary>
        /// <param name="color">背景色（ARGB格式）</param>
        public void SetBackgroundColor(uint color)
        {
            if (_canvas == null) return;

            // 转换ARGB颜色到SkiaSharp颜色
            // 31-24位：Alpha (A)  |  23-16位：Red (R)  |  15-8位：Green (G)  |  7-0位：Blue (B)
            var skColor = new SKColor(
                (byte)((color >> 16) & 0xFF),   //red
                (byte)((color >> 8) & 0xFF),    //green
                (byte)(color & 0xFF),           //blue
                (byte)((color >> 24) & 0xFF)    //alpha
            );
            // 清空画布，使用指定背景色
            _canvas.Clear(skColor);
        }

        /// <summary>
        /// 平移画布
        /// </summary>
        /// <param name="dx">X轴平移量</param>
        /// <param name="dy">Y轴平移量</param>
        public void Translate(float dx, float dy)
        {
            _canvas?.Translate(dx, dy);
        }

        /// <summary>
        /// 应用矩阵变换（使用SKMatrix）
        /// </summary>
        /// <param name="matrix">变换矩阵</param>
        public void ConcatMatrix(SKMatrix matrix)
        {
            _canvas?.Concat(ref matrix);
        }

        /// <summary>
        /// 旋转画布
        /// </summary>
        /// <param name="angle">旋转角度（弧度）</param>
        public void Rotate(float angle)
        {
            _canvas?.RotateRadians(angle);
        }

        /// <summary>
        /// 缩放画布
        /// </summary>
        /// <param name="sx">X轴缩放因子</param>
        /// <param name="sy">Y轴缩放因子</param>
        public void Scale(float sx, float sy)
        {
            _canvas?.Scale(sx, sy);
        }

        /// <summary>
        /// 设置渲染质量
        /// </summary>
        /// <param name="quality">渲染质量</param>
        public void SetRenderQuality(RenderQuality quality)
        {
            _config.Quality = quality;

            // 根据渲染质量设置抗锯齿
            lock (_reusablePaintLock)
            {
                switch (quality)
                {
                    case RenderQuality.Performance:
                        _reusablePaint.IsAntialias = false;
                        break;
                    case RenderQuality.HighQuality:
                        _reusablePaint.IsAntialias = true;
                        break;
                }
            }
        }

        /// <summary>
        /// 设置矩形裁剪区
        /// </summary>
        /// <param name="x">左上角X坐标</param>
        /// <param name="y">左上角Y坐标</param>
        /// <param name="width">宽度</param>
        /// <param name="height">高度</param>
        public void SetClipRect(float x, float y, float width, float height)
        {
            if (_canvas == null) return;

            // 创建裁剪矩形
            var clipRect = new SKRect(x, y, x + width, y + height);

            // 设置裁剪区
            _canvas.ClipRect(clipRect, SKClipOperation.Intersect, true);
        }

        /// <summary>
        /// 重置裁剪区
        /// </summary>
        public void ResetClip()
        {
            if (_canvas == null) return;

            // 重置裁剪区为整个画布
            _canvas.ClipRect(new SKRect(0, 0, Width, Height), SKClipOperation.Difference, true);
        }

        /// <summary>
        /// 获取渲染结果（位图数据）
        /// </summary>
        /// <returns>位图数据（PNG格式）</returns>
        public byte[] GetRenderResult()
        {
            if (_bitmap == null) return null;

            using (var ms = new MemoryStream())
            {
                _bitmap.Encode(ms, SKEncodedImageFormat.Png, 100);
                var result = ms.ToArray();

                // 调试：仅在调试环境下保存渲染结果到本地文件，查看图片质量
#if DEBUG_SAVE
                try
                {
                    string debugDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "OFD_Debug");
                    if (!Directory.Exists(debugDir))
                    { 
                        Directory.CreateDirectory(debugDir);
                    }

                    string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
                    string debugFilePath = Path.Combine(debugDir, $"ofd_render_{timestamp}.png");
                    File.WriteAllBytes(debugFilePath, result);

                    // 输出调试信息
                    System.Diagnostics.Debug.WriteLine($"渲染结果已保存到: {debugFilePath}");
                }
                catch (Exception ex)
                {
                    // 忽略保存错误，避免影响正常渲染
                    System.Diagnostics.Debug.WriteLine($"保存调试图片失败: {ex.Message}");
                }
#endif

                return result;
            }
        }



        #endregion

        #region IGraphicRenderer实现

        /// <summary>
        /// 绘制直线
        /// </summary>
        /// <param name="x1">起点X坐标</param>
        /// <param name="y1">起点Y坐标</param>
        /// <param name="x2">终点X坐标</param>
        /// <param name="y2">终点Y坐标</param>
        /// <param name="style">图形样式</param>
        public void DrawLine(float x1, float y1, float x2, float y2, GraphStyle style)
        {
            if (_canvas == null) return;

            using (var paint = CreateFillPaintFromGraphStyle(style))
            {
                _canvas.DrawLine(x1, y1, x2, y2, paint);
            }
        }

        /// <summary>
        /// 绘制矩形
        /// </summary>
        /// <param name="x">左上角X坐标</param>
        /// <param name="y">左上角Y坐标</param>
        /// <param name="width">宽度</param>
        /// <param name="height">高度</param>
        /// <param name="style">图形样式</param>
        public void DrawRectangle(float x, float y, float width, float height, GraphStyle style)
        {
            if (_canvas == null) return;

            var rect = new SKRect(x, y, x + width, y + height);

            using (var paint = CreateFillPaintFromGraphStyle(style))
            {
                if (style.Fill)
                {
                    _canvas.DrawRect(rect, paint);
                }
                if (style.Stroke)
                {
                    using (var strokePaint = CreateStrokePaintFromGraphStyle(style))
                    {
                        _canvas.DrawRect(rect, strokePaint);
                    }
                }
            }
        }

        /// <summary>
        /// 绘制圆形
        /// </summary>
        /// <param name="x">圆心X坐标</param>
        /// <param name="y">圆心Y坐标</param>
        /// <param name="radius">半径</param>
        /// <param name="style">图形样式</param>
        public void DrawCircle(float x, float y, float radius, GraphStyle style)
        {
            if (_canvas == null) return;

            using (var paint = CreateFillPaintFromGraphStyle(style))
            {
                if (style.Fill)
                {
                    _canvas.DrawCircle(x, y, radius, paint);
                }
                if (style.Stroke)
                {
                    using (var strokePaint = CreateStrokePaintFromGraphStyle(style))
                    {
                        _canvas.DrawCircle(x, y, radius, strokePaint);
                    }
                }
            }
        }

        /// <summary>
        /// 绘制椭圆
        /// </summary>
        /// <param name="x">左上角X坐标</param>
        /// <param name="y">左上角Y坐标</param>
        /// <param name="width">宽度</param>
        /// <param name="height">高度</param>
        /// <param name="style">图形样式</param>
        public void DrawEllipse(float x, float y, float width, float height, GraphStyle style)
        {
            if (_canvas == null) return;

            var rect = new SKRect(x, y, x + width, y + height);

            using (var paint = CreateFillPaintFromGraphStyle(style))
            {
                if (style.Fill)
                {
                    _canvas.DrawOval(rect, paint);
                }
                if (style.Stroke)
                {
                    using (var strokePaint = CreateStrokePaintFromGraphStyle(style))
                    {
                        _canvas.DrawOval(rect, strokePaint);
                    }
                }
            }
        }

        /// <summary>
        /// 绘制多边形
        /// </summary>
        /// <param name="points">顶点坐标数组（x1,y1,x2,y2,...）</param>
        /// <param name="style">图形样式</param>
        public void DrawPolygon(float[] points, GraphStyle style)
        {
            if (_canvas == null || points == null || points.Length < 6) return;

            using (var path = new SKPath())
            {
                // 移动到第一个点
                path.MoveTo(points[0], points[1]);

                // 连接其他点
                for (int i = 2; i < points.Length; i += 2)
                {
                    path.LineTo(points[i], points[i + 1]);
                }

                // 闭合路径
                path.Close();

                using (var paint = CreateFillPaintFromGraphStyle(style))
                {
                    if (style.Fill)
                    {
                        _canvas.DrawPath(path, paint);
                    }
                    if (style.Stroke)
                    {
                        using (var strokePaint = CreateStrokePaintFromGraphStyle(style))
                        {
                            _canvas.DrawPath(path, strokePaint);
                        }
                    }
                }
            }
        }

        #endregion

        #region ITextRenderer实现

        /// <summary>
        /// 绘制文本
        /// 优化：使用缓存避免重复创建 SKTypeface 和 SKFont，重用 SKPaint 对象
        /// </summary>
        /// <param name="x">X坐标</param>
        /// <param name="y">Y坐标</param>
        /// <param name="text">文本内容</param>
        /// <param name="style">文本样式</param>
        public void DrawText(float x, float y, string text, TextStyle style)
        {
            if (_canvas == null || string.IsNullOrEmpty(text)) return;

            // 创建缓存键
            string typefaceKey = $"{(ResourceManager as ResourceManager)?.TemplateId}_{style.FontFilePath}_{style.FontFamily}_{style.FontWeight}_{style.Italic}";
            string fontKey = $"{typefaceKey}_{style.FontSize}_{style.HScale}";

            SKTypeface skTypeface = null;
            SKFont skFont = null;

            // 检查缓存
            lock (_skiaCacheLock)
            {
                if (_typefaceCache.TryGetValue(typefaceKey, out var cachedTypeface))
                {
                    skTypeface = cachedTypeface;
                }

                if (_fontCache.TryGetValue(fontKey, out var cachedFont))
                {
                    skFont = cachedFont;
                }
            }

            // 缓存未命中，创建新的 SKTypeface
            if (skTypeface == null)
            {
                //从style.FontResource 加载SKTypeface
                if (!string.IsNullOrEmpty(style.FontFilePath))
                {
                    var fontByte = ResourceManager.GetResourceFile(style.FontFilePath);
                    using (var stream = new MemoryStream(fontByte))
                    {
                        skTypeface = SKTypeface.FromStream(stream);
                    }
                }
                else
                {
                    skTypeface = SKTypeface.FromFamilyName(
                        style.FontFamily,
                        (SKFontStyleWeight)style.FontWeight,
                        SKFontStyleWidth.Normal,
                        style.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
                }

                // 如果指定字体不存在，使用系统默认字体
                if (skTypeface == null)
                {
                    skTypeface = SKTypeface.Default;
                }

                // 缓存 SKTypeface
                lock (_skiaCacheLock)
                {
                    if (!_typefaceCache.ContainsKey(typefaceKey))
                    {
                        _typefaceCache[typefaceKey] = skTypeface;
                    }
                }
            }

            // 缓存未命中，创建新的 SKFont
            if (skFont == null)
            {
                skFont = new SKFont(skTypeface, style.FontSize);
                skFont.ScaleX = style.HScale;

                // 缓存 SKFont
                lock (_skiaCacheLock)
                {
                    if (!_fontCache.ContainsKey(fontKey))
                    {
                        _fontCache[fontKey] = skFont;
                    }
                }
            }

            // 重用 SKPaint 对象（避免频繁创建和销毁）
            lock (_reusablePaintLock)
            {
                _reusablePaint.IsAntialias = true; // 强制启用抗锯齿，提高文字清晰度
                _reusablePaint.Style = style.Stroke ? SKPaintStyle.StrokeAndFill : SKPaintStyle.Fill;
                _reusablePaint.StrokeWidth = style.StrokeWidth;
                _reusablePaint.Color = ConvertToSKColor(style.Color, style.Alpha);
                // 渐变或底纹文字使用当前着色器；绘制纯色文字时传入 null，清除复用画笔上一次的着色器。
                _reusablePaint.Shader = _fillShader;
                _reusablePaint.BlendMode = SKBlendMode.SrcOver; // 设置混合模式，确保文字颜色正确

                // 优化：设置字体渲染质量
                //_reusablePaint.TextEncoding = SKTextEncoding.Utf8;

                // 绘制文本
                _canvas.DrawText(text, x, y, skFont, _reusablePaint);
            }
        }

        /// <summary>
        /// 批量绘制字形
        /// 优化：使用批量绘制提高性能
        /// </summary>
        /// <param name="glyphs">字形信息数组</param>
        /// <param name="style">文本样式</param>
        public void DrawGlyphs(GlyphInfo[] glyphs, TextStyle style)
        {
            if (_canvas == null || glyphs == null || glyphs.Length == 0) return;

            // 创建缓存键
            string typefaceKey = $"{(ResourceManager as ResourceManager)?.TemplateId}_{style.FontFilePath}_{style.FontFamily}_{style.FontWeight}_{style.Italic}";
            string fontKey = $"{typefaceKey}_{style.FontSize}_{style.HScale}";

            SKTypeface skTypeface = null;
            SKFont skFont = null;

            // 检查缓存
            lock (_skiaCacheLock)
            {
                if (_typefaceCache.TryGetValue(typefaceKey, out var cachedTypeface))
                {
                    skTypeface = cachedTypeface;
                }

                if (_fontCache.TryGetValue(fontKey, out var cachedFont))
                {
                    skFont = cachedFont;
                }
            }

            // 缓存未命中，创建新的 SKTypeface
            if (skTypeface == null)
            {
                //从style.FontResource 加载SKTypeface
                if (!string.IsNullOrEmpty(style.FontFilePath))
                {
                    var fontByte = ResourceManager.GetResourceFile(style.FontFilePath);
                    using (var stream = new MemoryStream(fontByte))
                    {
                        skTypeface = SKTypeface.FromStream(stream);
                    }
                }
                else
                {
                    skTypeface = SKTypeface.FromFamilyName(
                        style.FontFamily,
                        (SKFontStyleWeight)style.FontWeight,
                        SKFontStyleWidth.Normal,
                        style.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
                }

                // 如果指定字体不存在，使用系统默认字体
                if (skTypeface == null)
                {
                    skTypeface = SKTypeface.Default;
                }

                // 缓存 SKTypeface
                lock (_skiaCacheLock)
                {
                    if (!_typefaceCache.ContainsKey(typefaceKey))
                    {
                        _typefaceCache[typefaceKey] = skTypeface;
                    }
                }
            }

            // 缓存未命中，创建新的 SKFont
            if (skFont == null)
            {
                skFont = new SKFont(skTypeface, style.FontSize);
                skFont.ScaleX = style.HScale;

                // 缓存 SKFont
                lock (_skiaCacheLock)
                {
                    if (!_fontCache.ContainsKey(fontKey))
                    {
                        _fontCache[fontKey] = skFont;
                    }
                }
            }

            // 重用 SKPaint 对象（避免频繁创建和销毁）
            lock (_reusablePaintLock)
            {
                _reusablePaint.IsAntialias = _config.AntiAlias;
                _reusablePaint.Style = style.Stroke ? SKPaintStyle.StrokeAndFill : SKPaintStyle.Fill;
                _reusablePaint.StrokeWidth = style.StrokeWidth;
                _reusablePaint.Color = ConvertToSKColor(style.Color, style.Alpha);
                _reusablePaint.Shader = _fillShader;

                List<ushort> allGlyphs = new List<ushort>();
                List<SKPoint> allPositions = new List<SKPoint>();

                // 设置每个字形的位置
                foreach (var glyph in glyphs)
                {
                    allGlyphs.Add(ushort.Parse(glyph.Glyph));
                    allPositions.Add(new SKPoint(glyph.X, glyph.Y));
                }

                using var builder = new SKTextBlobBuilder();

                var run = builder.AllocatePositionedRun(skFont, glyphs.Length);
                run.SetGlyphs(allGlyphs.ToArray());
                run.SetPositions(allPositions.ToArray());

                using var positionedTextBlob = builder.Build();

                _canvas.DrawText(positionedTextBlob, 0, 0, _reusablePaint);
            }
        }

        /// <summary>
        /// 测量文本宽度
        /// </summary>
        /// <param name="text">文本内容</param>
        /// <param name="style">文本样式</param>
        /// <returns>文本宽度（像素）</returns>
        public float MeasureTextWidth(string text, TextStyle style)
        {
            if (string.IsNullOrEmpty(text)) return 0;

            // 创建字体
            var typeface = SKTypeface.FromFamilyName(style.FontFamily,
                (SKFontStyleWeight)style.FontWeight,
                SKFontStyleWidth.Normal,
                style.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);

            var font = new SKFont(typeface, style.FontSize);
            font.ScaleX = style.HScale;

            // 测量文本宽度
            return font.MeasureText(text);
        }

        /// <summary>
        /// 测量文本高度
        /// </summary>
        /// <param name="text">文本内容</param>
        /// <param name="style">文本样式</param>
        /// <returns>文本高度（像素）</returns>
        public float MeasureTextHeight(string text, TextStyle style)
        {
            if (string.IsNullOrEmpty(text)) return 0;

            // 创建字体
            var typeface = SKTypeface.FromFamilyName(style.FontFamily,
                (SKFontStyleWeight)style.FontWeight,
                SKFontStyleWidth.Normal,
                style.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);

            var font = new SKFont(typeface, style.FontSize);
            font.ScaleX = style.HScale;

            // 测量文本高度
            var fontMetrics = font.Metrics;
            return fontMetrics.Descent - fontMetrics.Ascent;
        }

        #endregion

        #region IImageRenderer实现

        /// <summary>
        /// 绘制图像
        /// </summary>
        /// <param name="x">X坐标</param>
        /// <param name="y">Y坐标</param>
        /// <param name="width">宽度</param>
        /// <param name="height">高度</param>
        /// <param name="imageData">图像数据</param>
        /// <param name="style">图像样式</param>
        public void DrawImage(float x, float y, float width, float height, byte[] imageData, ImageStyle style)
        {
            if (_canvas == null || imageData == null || imageData.Length == 0) return;
            if (imageData.Length > _config.MaxEncodedImageBytes) return;

            DrawEncodedImage(x, y, width, height, imageData, style);
        }

        /// <summary>
        /// 绘制图像
        /// </summary>
        /// <param name="x">X坐标</param>
        /// <param name="y">Y坐标</param>
        /// <param name="width">宽度</param>
        /// <param name="height">高度</param>
        /// <param name="stream">图像数据流</param>
        /// <param name="style">图像样式</param>
        public void DrawImage(float x, float y, float width, float height, Stream stream, ImageStyle style)
        {
            if (_canvas == null || stream == null) return;

            try
            {
                byte[]? encodedImage = ReadEncodedImageWithinLimit(stream);
                if (encodedImage == null) return;

                DrawEncodedImage(x, y, width, height, encodedImage, style);
            }
            catch (IOException)
            {
                // 损坏或不可读的图像资源按“跳过当前图像”处理，不影响其余页面对象。
            }
        }

        /// <summary>
        /// 将编码图像绘制到目标矩形中，有蒙版时按蒙版亮度控制主图的可见性。
        /// </summary>
        /// <param name="x">目标矩形左边缘在当前画布坐标系中的位置。</param>
        /// <param name="y">目标矩形上边缘在当前画布坐标系中的位置。</param>
        /// <param name="width">目标矩形的宽度。</param>
        /// <param name="height">目标矩形的高度。</param>
        /// <param name="encodedImage">主图的编码字节，例如 PNG 或 JPEG 文件内容。</param>
        /// <param name="style">图像的不透明度和可选蒙版。</param>
        private void DrawEncodedImage(float x, float y, float width, float height, byte[] encodedImage, ImageStyle style)
        {
            // 将主图字节复制到 Skia 的数据缓冲区，using var 会在方法退出时释放它。
            using var imageData = SKData.CreateCopy(encodedImage);
            // 创建解码器，先从图像头读取原始像素尺寸。
            using var codec = SKCodec.Create(imageData);
            if (codec == null) return; // 无法识别主图格式，跳过当前图像。

            // 先转为 long 再相乘，避免大尺寸图像的像素数在 32 位乘法中溢出。
            long pixelCount = (long)codec.Info.Width * codec.Info.Height;
            // 主图的宽高都必须为正，且总像素数必须在配置的解码上限内。
            if (codec.Info.Width <= 0 || codec.Info.Height <= 0 ||
                pixelCount > _config.MaxDecodedImagePixels)
            {
                return; // 尺寸检查未通过，提前退出，避免继续解码。
            }

            // 从编码数据创建可绘制的主图，Skia 可在实际绘制时解码像素。
            using var skImage = SKImage.FromEncodedData(imageData);
            if (skImage == null) return; // 主图创建失败，跳过绘制。

            // SKRect 接收左、上、右、下四个边界，因此右边界和下边界需加上宽高。
            var rect = new SKRect(x, y, x + width, y + height);
            // 画笔的 Alpha 控制整张主图的不透明度，255 表示保留原图的不透明度。
            using var paint = new SKPaint { Color = SKColors.White.WithAlpha(style.Alpha) };
            // 无蒙版时可直接画到当前画布。
            if (style.Mask == null)
            {
                _canvas.DrawImage(skImage, rect, paint); // 将整张主图缩放到目标矩形。
                return; // 主图已画完，无需创建临时图层。
            }
            // 先检查蒙版的编码字节数，超过上限时跳过当前图像。
            if (style.Mask.Length > _config.MaxEncodedImageBytes) return;
            // 复制蒙版字节，供 Skia 读取。
            using var maskData = SKData.CreateCopy(style.Mask);
            // 创建蒙版解码器，读取蒙版自身的宽高。
            using var maskCodec = SKCodec.Create(maskData);
            // 蒙版也要独立检查格式和像素数，小文件解码后仍可能占用大量内存。
            if (maskCodec == null || (long)maskCodec.Info.Width * maskCodec.Info.Height > _config.MaxDecodedImagePixels)
                return; // 蒙版不可用时跳过整张图像，避免露出本应遮住的内容。
            // 从通过检查的编码数据创建可绘制的蒙版图像。
            using var mask = SKImage.FromEncodedData(maskData);
            if (mask == null) return; // 蒙版创建失败，此时主图尚未画到画布。
            // 将蒙版亮度转换为 Alpha，白色对应不透明，黑色对应透明。
            using var luminance = SKColorFilter.CreateLumaColor();
            // DstIn 用蒙版的 Alpha 乘以已绘制的主图像素，保留主图颜色。
            using var maskPaint = new SKPaint { ColorFilter = luminance, BlendMode = SKBlendMode.DstIn };
            // 为主图和蒙版创建临时图层，记录保存层级，使蒙版只作用于这张主图。
            int state = _canvas.SaveLayer(rect, null);
            // 将两次绘制放在 try 内，绘制异常时也会执行下面的图层恢复。
            try
            {
                // 先画主图，作为 DstIn 的目标图像（Dst）。
                _canvas.DrawImage(skImage, rect, paint);
                // 再将蒙版画到同一矩形，白色区域保留主图，黑色区域透出下层。
                _canvas.DrawImage(mask, rect, maskPaint);
            }
            // 正常完成和抛出异常都会执行此块。
            finally
            {
                // 结束临时图层，将当前图层内容合成到下层，并恢复先前的画布状态。
                _canvas.RestoreToCount(state);
            }
        }

        private byte[]? ReadEncodedImageWithinLimit(Stream stream)
        {
            if (_config.MaxEncodedImageBytes <= 0 || _config.MaxDecodedImagePixels <= 0)
                return null;

            if (stream.CanSeek && stream.Length - stream.Position > _config.MaxEncodedImageBytes)
                return null;

            using var encodedImage = new MemoryStream();
            byte[] buffer = new byte[81920];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (read > _config.MaxEncodedImageBytes - encodedImage.Length)
                    return null;

                encodedImage.Write(buffer, 0, read);
            }

            return encodedImage.ToArray();
        }

        #endregion

        #region IPathRenderer实现

        /// <summary>
        /// 开始绘制路径
        /// </summary>
        public void BeginPath()
        {
            _currentPath?.Dispose();
            _currentPath = new SKPath();
        }

        /// <summary>
        /// 移动到指定点
        /// </summary>
        /// <param name="x">X坐标</param>
        /// <param name="y">Y坐标</param>
        public void MoveTo(float x, float y)
        {
            _currentPath?.MoveTo(x, y);
        }

        /// <summary>
        /// 绘制直线到指定点
        /// </summary>
        /// <param name="x">X坐标</param>
        /// <param name="y">Y坐标</param>
        public void LineTo(float x, float y)
        {
            _currentPath?.LineTo(x, y);
        }

        /// <summary>
        /// 绘制贝塞尔曲线
        /// </summary>
        /// <param name="cp1x">控制点1 X坐标</param>
        /// <param name="cp1y">控制点1 Y坐标</param>
        /// <param name="cp2x">控制点2 X坐标</param>
        /// <param name="cp2y">控制点2 Y坐标</param>
        /// <param name="x">终点X坐标</param>
        /// <param name="y">终点Y坐标</param>
        public void CubicTo(float cp1x, float cp1y, float cp2x, float cp2y, float x, float y)
        {
            _currentPath?.CubicTo(cp1x, cp1y, cp2x, cp2y, x, y);
        }

        /// <summary>
        /// 绘制二次贝塞尔曲线
        /// </summary>
        /// <param name="cpx">控制点X坐标</param>
        /// <param name="cpy">控制点Y坐标</param>
        /// <param name="x">终点X坐标</param>
        /// <param name="y">终点Y坐标</param>
        public void QuadTo(float cpx, float cpy, float x, float y)
        {
            _currentPath?.QuadTo(cpx, cpy, x, y);
        }

        /// <summary>
        /// 绘制圆弧
        /// </summary>
        /// <param name="rx">椭圆的长轴长度</param>
        /// <param name="ry">椭圆的短轴长度</param>
        /// <param name="angle">椭圆旋转角度（度）</param>
        /// <param name="largeArc">是否为大弧（>180度）</param>
        /// <param name="sweep">是否为顺时针方向</param>
        /// <param name="x">终点X坐标</param>
        /// <param name="y">终点Y坐标</param>
        public void ArcTo(float rx, float ry, float angle, bool largeArc, bool sweep, float x, float y)
        {
            if (_currentPath == null) return;

            // SkiaSharp的ArcTo参数与OFD的A命令参数有所不同
            // 需要进行参数转换
            _currentPath.ArcTo(rx, ry, angle,
                largeArc ? SKPathArcSize.Large : SKPathArcSize.Small,
                sweep ? SKPathDirection.Clockwise : SKPathDirection.CounterClockwise,
                x, y);
        }

        /// <summary>
        /// 闭合路径
        /// </summary>
        public void ClosePath()
        {
            _currentPath?.Close();
        }

        /// <summary>
        /// 填充路径
        /// </summary>
        /// <param name="style">图形样式</param>
        public void FillPath(GraphStyle style)
        {
            if (_canvas == null || _currentPath == null) return;

            using (var paint = CreateFillPaintFromGraphStyle(style))
            {
                _canvas.DrawPath(_currentPath, paint);
            }
        }

        /// <summary>
        /// 描边路径
        /// </summary>
        /// <param name="style">图形样式</param>
        public void StrokePath(GraphStyle style)
        {
            if (_canvas == null || _currentPath == null) return;

            using (var paint = CreateStrokePaintFromGraphStyle(style))
            {
                _canvas.DrawPath(_currentPath, paint);
            }
        }

        /// <summary>
        /// 填充并描边路径
        /// </summary>
        /// <param name="style">图形样式</param>
        public void FillAndStrokePath(GraphStyle style)
        {
            if (_canvas == null || _currentPath == null) return;

            if (_fillShader != null)
            {
                FillPath(style);
                StrokePath(style);
                return;
            }
            // 填充和描边合并为一个绘制调用，提升性能
            using (var fillPaint = CreatePaintFromGraphStyle(style))
            {
                _canvas.DrawPath(_currentPath, fillPaint);
            }

        }

        /// <summary>
        /// 对当前路径进行归一化处理
        /// </summary>
        public void NormalizePath()
        {
            if (_currentPath == null)
                return;

            // 获取路径边界
            SKRect pathRect = new SKRect();
            _currentPath.GetBounds(out pathRect);

            // 检查边界是否有效
            if (pathRect.Width <= 0 || pathRect.Height <= 0)
                return;

            // 计算归一化矩阵
            float translateX = -pathRect.Left;
            float translateY = -pathRect.Top;
            float scaleX = 1.0f / pathRect.Width;
            float scaleY = 1.0f / pathRect.Height;
            SKMatrix normalizeMatrix = new SKMatrix
            {
                ScaleX = scaleX,
                ScaleY = scaleY,
                TransX = translateX * scaleX,
                TransY = translateY * scaleY,
                Persp0 = 0,
                Persp1 = 0,
                Persp2 = 1
            };

            // 应用归一化矩阵到路径
            _currentPath.Transform(normalizeMatrix);
        }

        #endregion

        #region 私有辅助方法

        /// <summary>
        /// 从GraphicStyle创建填充样式的SKPaint
        /// </summary>
        /// <param name="style">图形样式</param>
        /// <returns>SKPaint对象</returns>
        private SKPaint CreateFillPaintFromGraphStyle(GraphStyle style)
        {
            var paint = new SKPaint();
            paint.IsAntialias = _config.AntiAlias;
            paint.Style = SKPaintStyle.Fill;
            paint.Color = ConvertToSKColor(style.Color, style.Alpha);

            // 设置渐变样式（如果有）
            paint.Shader = _fillShader;

            return paint;
        }

        /// <summary>
        /// 从GraphicStyle创建描边样式的SKPaint
        /// </summary>
        /// <param name="style">图形样式</param>
        /// <returns>SKPaint对象</returns>
        private SKPaint CreateStrokePaintFromGraphStyle(GraphStyle style)
        {
            var paint = new SKPaint();
            paint.IsAntialias = _config.AntiAlias;
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = style.StrokeWidth * this.MmToPixel;
            paint.Color = ConvertToSKColor(style.StrokeColor, style.StrokeAlpha);

            // 设置虚线样式
            if (style.DashPattern != null && style.DashPattern.Length > 0)
            {
                paint.PathEffect = SKPathEffect.CreateDash(style.DashPattern, 0);
            }

            return paint;
        }


        /// <summary>
        /// 从GraphicStyle创建描边和填充样式的SKPaint
        /// </summary>
        /// <param name="style">图形样式</param>
        /// <returns>SKPaint对象</returns>
        private SKPaint CreatePaintFromGraphStyle(GraphStyle style)
        {
            var paint = new SKPaint();
            paint.IsAntialias = _config.AntiAlias;
            paint.Style = SKPaintStyle.StrokeAndFill;
            paint.StrokeWidth = style.StrokeWidth * this.MmToPixel;
            paint.Color = ConvertToSKColor(style.StrokeColor, style.StrokeAlpha);

            // 设置虚线样式
            if (style.DashPattern != null && style.DashPattern.Length > 0)
            {
                paint.PathEffect = SKPathEffect.CreateDash(style.DashPattern, 0);
            }

            return paint;
        }

        /// <summary>
        /// 从TextStyle创建SKPaint
        /// </summary>
        /// <param name="style">文本样式</param>
        /// <returns>SKPaint对象</returns>
        private SKPaint CreatePaintFromTextStyle(TextStyle style)
        {
            var paint = new SKPaint();
            paint.IsAntialias = _config.AntiAlias;
            paint.Style = SKPaintStyle.Fill;
            paint.Color = ConvertToSKColor(style.Color, style.Alpha);

            return paint;
        }

        /// <summary>
        /// 将ARGB颜色转换为SKColor
        /// </summary>
        /// <param name="color">ARGB颜色值</param>
        /// <param name="alpha">透明度</param>
        /// <returns>SKColor对象</returns>
        private SKColor ConvertToSKColor(ColorARGB color, byte alpha)
        {
            // 使用传入的alpha值（如果alpha为255则使用颜色中的alpha）
            if (alpha == 255)
            {
                return new SKColor(color.R, color.G, color.B, color.A);
            }
            else
            {
                return new SKColor(color.R, color.G, color.B, alpha);
            }
        }

        #endregion

        #region 样式映射

        /// <summary>
        /// 创建渐变着色器
        /// </summary>
        /// <param name="style">图形样式</param>
        /// <returns>渐变着色器</returns>
        // private SKShader CreateGradientShader(GraphicStyle style)
        // {
        //     // 实现渐变样式转换逻辑
        //     // 这里可以根据GraphicStyle中的渐变配置创建SKGradientShader
        //     return null;
        // }

        /// <summary>
        /// 创建虚线效果
        /// </summary>
        /// <param name="dashPattern">虚线模式</param>
        /// <returns>虚线效果</returns>
        private SKPathEffect CreateDashEffect(float[] dashPattern)
        {
            if (dashPattern == null || dashPattern.Length == 0)
            {
                return null;
            }
            return SKPathEffect.CreateDash(dashPattern, 0);
        }

        #endregion

        #region IDisposable实现

        /// <summary>
        /// 释放资源
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// 释放资源
        /// </summary>
        /// <param name="disposing">是否手动释放</param>
        protected virtual void Dispose(bool disposing)
        {
            if (_disposed) return;

            if (disposing)
            {
                // 释放托管资源
                _canvas?.Dispose();
                _bitmap?.Dispose();
                _currentPath?.Dispose();
                _reusablePaint?.Dispose();

                // 清空字体缓存
                lock (_skiaCacheLock)
                {
                    if (_typefaceCache != null)
                    {
                        foreach (var typeface in _typefaceCache.Values)
                        {
                            typeface?.Dispose();
                        }
                        _typefaceCache.Clear();
                    }

                    if (_fontCache != null)
                    {
                        foreach (var font in _fontCache.Values)
                        {
                            font?.Dispose();
                        }
                        _fontCache.Clear();
                    }
                }
            }

            _disposed = true;
        }

        #endregion
    }
}
