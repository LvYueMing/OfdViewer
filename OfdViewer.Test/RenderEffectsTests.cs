using System.IO.Compression;
using System.Text;
using OFDViewer.Render;
using OFDViewer.Render.DataModels;
using SkiaSharp;
using Xunit;

namespace OFDViewer.Tests;

/// <summary>
/// 通过 OFD 文档渲染后的像素验证复杂填充、对象裁剪和图像效果。
/// </summary>
public class RenderEffectsTests
{
    private const string Segments = """
        <Segment><Color Value="255 0 0"/></Segment>
        <Segment><Color Value="0 255 0"/></Segment>
        <Segment><Color Value="0 0 255"/></Segment>
        """;
    private const string Triangle = """
        <Point X="0" Y="0"><Color Value="255 0 0"/></Point>
        <Point X="10" Y="0"><Color Value="0 255 0"/></Point>
        <Point X="0" Y="10"><Color Value="0 0 255"/></Point>
        """;

    /// <summary>
    /// 验证轴向和径向渐变在图元坐标系中补齐省略的颜色段位置。
    /// </summary>
    [Theory]
    [InlineData("AxialShd", "StartPoint='0 5' EndPoint='10 5'")]
    [InlineData("RadialShd", "StartPoint='0 5' EndPoint='0 5' EndRadius='10'")]
    public void GradientsInterpolateOmittedStopsInObjectCoordinates(string element, string attributes)
    {
        using var page = Render(PathWithFill($"<{element} {attributes}>{Segments}</{element}>"));
        Assert.True(page.GetPixel(22, 60).Red > 220);
        Assert.True(page.GetPixel(70, 60).Green > 240, $"start={page.GetPixel(22,60)}, middle={page.GetPixel(70,60)}, end={page.GetPixel(116,60)}");
        Assert.True(page.GetPixel(116, 60).Blue > 220);
    }

    /// <summary>
    /// 验证自由网格和格构网格在三角形内插值顶点颜色。
    /// </summary>
    [Theory]
    [InlineData("GouraudShd", "", "")]
    [InlineData("LaGourandShd", "VerticesPerRow='2'", "<Point X='10' Y='10'><Color Value='0 255 0'/></Point>")]
    [InlineData("LaGouraudShd", "VerticesPerRow='2'", "<Point X='10' Y='10'><Color Value='0 255 0'/></Point>")]
    public void MeshColorsInterpolateWithinTriangles(string element, string attributes, string last)
    {
        using var page = Render(PathWithFill($"<{element} {attributes}>{Triangle}{last}</{element}>"));
        var pixel = page.GetPixel(45, 35);
        Assert.InRange(pixel.Red, (byte)110, (byte)145);
        Assert.InRange(pixel.Green, (byte)50, (byte)80);
        Assert.InRange(pixel.Blue, (byte)50, (byte)80);
        var corner = page.GetPixel(119, 109);
        if (last.Length == 0) Assert.Equal(SKColors.White, corner);
        else Assert.True(corner.Green > 245 && corner.Red < 10 && corner.Blue < 10);
    }

    /// <summary>
    /// 验证底纹单元按指定步长重复，单元之间保留透明间距。
    /// </summary>
    [Fact]
    public void PatternRepeatsWithTransparentSpacing()
    {
        using var page = Render(PathWithFill("""
            <Pattern Width="2" Height="2" XStep="4"><CellContent>
              <PathObject ID="10" Boundary="0 0 2 2" Fill="true" Stroke="false">
                <FillColor Value="255 0 0"/><AbbreviatedData>M 0 0 L 2 0 L 2 2 L 0 2 C</AbbreviatedData>
              </PathObject>
            </CellContent></Pattern>
            """));
        Assert.Equal(SKColors.Red, page.GetPixel(30, 20));
        Assert.Equal(SKColors.White, page.GetPixel(50, 20));
        Assert.Equal(SKColors.Red, page.GetPixel(70, 20));
    }

    /// <summary>
    /// 验证经变换的区域在同一裁剪区内取并集，连续裁剪区取交集。
    /// </summary>
    [Fact]
    public void TransformedClipAreasFormUnionAndSuccessiveClipsIntersect()
    {
        const string triangle = "<Path Boundary='0 0 4 4' Fill='true' Stroke='false'><AbbreviatedData>M 0 0 L 4 0 L 0 4 C</AbbreviatedData></Path>";
        string clips = $"<Clips><Clip><Area>{triangle}</Area><Area CTM='1 0 0 1 5 0'>{triangle}</Area></Clip>" +
            "<Clip><Area><Path Boundary='0 0 10 2' Fill='true' Stroke='false'><AbbreviatedData>M 0 0 L 10 0 L 10 2 L 0 2 C</AbbreviatedData></Path></Area></Clip></Clips>";
        using var page = Render(PathWithFill("", clips));
        Assert.Equal(SKColors.Red, page.GetPixel(25, 15));
        Assert.Equal(SKColors.Red, page.GetPixel(75, 15));
        Assert.Equal(SKColors.White, page.GetPixel(57, 26));
        Assert.Equal(SKColors.White, page.GetPixel(25, 36));
    }

    /// <summary>
    /// 验证路径裁剪使用裁剪区域引用的绘制参数来确定线宽。
    /// </summary>
    [Fact]
    public void ClipStrokeUsesAreaLineWidth()
    {
        const string clips = """
            <Clips><Clip><Area DrawParam="8"><Path Boundary="0 0 10 10" Stroke="true" Fill="false">
            <AbbreviatedData>M 1 5 L 9 5</AbbreviatedData></Path></Area></Clip></Clips>
            """;
        using var page = Render(PathWithFill("", clips));
        Assert.Equal(SKColors.Red, page.GetPixel(70, 67));
        Assert.Equal(SKColors.White, page.GetPixel(70, 74));
    }

    /// <summary>
    /// 验证文字裁剪保留字形笔画覆盖的区域。
    /// </summary>
    [Fact]
    public void ClipTextUsesGlyphShape()
    {
        const string clips = """
            <Clips><Clip><Area><Text Boundary="0 0 10 10" Font="9" Size="8">
            <TextCode X="0" Y="8">O</TextCode></Text></Area></Clip></Clips>
            """;
        using var page = Render(PathWithFill("", clips));
        Assert.Equal(SKColors.White, page.GetPixel(25, 15));
        int ink = 0;
        for (int y = 10; y < 110; y++)
        for (int x = 20; x < 120; x++)
            if (page.GetPixel(x, y) == SKColors.Red) ink++;
        Assert.InRange(ink, 100, 4000);
    }

    /// <summary>
    /// 验证轴向渐变只在延伸标志指定的一侧继续填充。
    /// </summary>
    [Theory]
    [InlineData(1, true, false)]
    [InlineData(2, false, true)]
    public void GradientExtendsOnlyOnRequestedSide(int extend, bool before, bool after)
    {
        using var page = Render(PathWithFill($"<AxialShd StartPoint='2 0' EndPoint='8 0' Extend='{extend}'>{Segments}</AxialShd>"));
        Assert.Equal(before ? SKColors.Red : SKColors.White, page.GetPixel(25, 60));
        Assert.Equal(after ? SKColors.Blue : SKColors.White, page.GetPixel(115, 60));
    }

    /// <summary>
    /// 验证不同分辨率下的主图和替代图像选择、资源缺失回退与蒙版效果。
    /// </summary>
    [Theory]
    [InlineData(254, 5, false)]
    [InlineData(508, 5, true)]
    [InlineData(508, 99, false)]
    public void MaskAndSubstituteRespectResolution(float dpi, int substitute, bool blue)
    {
        string image = $"<ImageObject ID='7' Boundary='2 1 10 10' ResourceID='4' Substitution='{substitute}' ImageMask='6'/>";
        using var page = Render(image, dpi);
        float scale = dpi / 25.4f;
        Assert.Equal(blue ? SKColors.Blue : SKColors.Red, page.GetPixel((int)(4 * scale), (int)(5 * scale)));
        Assert.Equal(SKColors.White, page.GetPixel((int)(10 * scale), (int)(5 * scale)));
    }

    /// <summary>
    /// 验证嵌入字体的显式字形映射在单段和多段文字中生效，且替换后的字形与后续字符落在预期位置。
    /// </summary>
    /// <param name="codeCount">映射所消耗的源字符数。</param>
    /// <param name="source">映射前的字符，例如 W 或 WW。</param>
    /// <param name="expectedGlyphs">用于构造对照页的字符，例如 I 或 II。</param>
    /// <param name="multipleSegments">是否在映射所在段之前插入独立的文字段。</param>
    [Theory]
    [InlineData(1, "W", "I", false)]
    [InlineData(1, "W", "I", true)]
    [InlineData(2, "WW", "I", true)]
    [InlineData(1, "W", "II", true)]
    public void TextCodeSegmentsUseEmbeddedGlyphIds(int codeCount, string source, string expectedGlyphs, bool multipleSegments)
    {
        // 读取字体文件字节，三个 OFD 样本都嵌入这份字体。
        using var typeface = SKTypeface.FromFamilyName("Arial");
        using var fontStream = typeface.OpenStream();
        using var fontData = SKData.Create(fontStream);
        using var embeddedTypeface = SKTypeface.FromData(fontData);
        // 从实际嵌入的字体中取得 I 的字形编号，确认它存在且与源字符 W 的字形编号不同。
        ushort glyph = embeddedTypeface.GetGlyph('I');
        Assert.NotEqual((ushort)0, glyph);
        Assert.NotEqual(embeddedTypeface.GetGlyph('W'), glyph);

        // 按预期字形数重复 I 的编号。源字符数和目标字形数可以不同，例如 WW 映射为 I。
        string ids = string.Join(" ", Enumerable.Repeat(glyph, expectedGlyphs.Length));
        // 多段用例先画一段 A，映射位置从整个对象的第 1 个零基索引开始。
        string first = multipleSegments ? """<TextCode X="1" Y="5">A</TextCode>""" : "";
        int codePosition = multipleSegments ? 1 : 0;
        const string start = """<TextObject ID="3" Boundary="1 1 13 13" Font="9" Size="3">""";
        // 映射所在段有自己的起点。末尾的 A 保留原字形，用来检查映射后的累计偏移。
        const string second = """<TextCode X="2" Y="10" DeltaX="3 3" DeltaY="1 1">""";
        // 实际页保留源字符，由 CGTransform 指定应绘制的字形。
        using var actual = Render($"""
            {start}<CGTransform CodePosition="{codePosition}" CodeCount="{codeCount}" GlyphCount="{expectedGlyphs.Length}">
            <Glyphs>{ids}</Glyphs></CGTransform>{first}{second}{source}A</TextCode></TextObject>
            """, fontData: fontData);
        // 预期页直接写入目标字符，用普通文字路径得到正确外观。
        using var expected = Render($"{start}{first}{second}{expectedGlyphs}A</TextCode></TextObject>", fontData: fontData);
        // 未映射页直接绘制源字符，用于确认字形替换确实改变了输出。
        using var unmapped = Render($"{start}{first}{second}{source}A</TextCode></TextObject>", fontData: fontData);
        // 整页逐像素比较，同时检查字形、段起点和末尾 A 的位置。
        Assert.Equal(expected.Pixels, actual.Pixels);
        Assert.False(unmapped.Pixels.SequenceEqual(actual.Pixels));
    }

    /// <summary>
    /// 构造可指定填充和裁剪区域的矩形路径 XML。
    /// </summary>
    private static string PathWithFill(string effect, string clips = "") => $"""
        <PathObject ID="3" Boundary="2 1 10 10" Fill="true" Stroke="false">
          {clips}<FillColor Value="255 0 0">{effect}</FillColor>
          <AbbreviatedData>M 0 0 L 10 0 L 10 10 L 0 10 C</AbbreviatedData>
        </PathObject>
        """;

    /// <summary>
    /// 构造包含指定页面内容的内存 OFD 包，并按给定分辨率渲染为位图。
    /// </summary>
    private static SKBitmap Render(string content, float dpi = 254, SKData? fontData = null)
    {
        const string ns = "http://www.ofdspec.org/2016";
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            // 将 XML 文本按 UTF-8 编码写入指定的包内条目。
            void Xml(string path, string xml)
            {
                using var entry = archive.CreateEntry(path).Open();
                entry.Write(Encoding.UTF8.GetBytes(xml));
            }
            Xml("OFD.xml", $"""
                <OFD xmlns="{ns}" Version="1.0" DocType="OFD"><DocBody><DocInfo><DocID>12345678123456781234567812345678</DocID></DocInfo>
                <DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>
                """);
            Xml("Doc_0/Document.xml", $"""
                <Document xmlns="{ns}"><CommonData><MaxUnitID>10</MaxUnitID>
                <PageArea><PhysicalBox>0 0 15 15</PhysicalBox></PageArea><DocumentRes>DocumentRes.xml</DocumentRes>
                </CommonData><Pages><Page ID="1" BaseLoc="Pages/Page_0/Content.xml"/></Pages></Document>
                """);
            Xml("Doc_0/Pages/Page_0/Content.xml", $"<Page xmlns='{ns}'><Content><Layer ID='2'>{content}</Layer></Content></Page>");
            string media = "";
            foreach (var (id, left, right) in new[] { (4, SKColors.Red, SKColors.Red), (5, SKColors.Blue, SKColors.Blue), (6, SKColors.White, SKColors.Black) })
            {
                using var bitmap = new SKBitmap(2, 1);
                bitmap.SetPixel(0, 0, left);
                bitmap.SetPixel(1, 0, right);
                using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
                using var entry = archive.CreateEntry($"Doc_0/Res/{id}.png").Open();
                encoded.SaveTo(entry);
                media += $"<MultiMedia ID='{id}' Type='Image' Format='PNG'><MediaFile>{id}.png</MediaFile></MultiMedia>";
            }
            string fontFile = "";
            if (fontData != null)
            {
                using var entry = archive.CreateEntry("Doc_0/Res/test.ttf").Open();
                fontData.SaveTo(entry);
                fontFile = "<FontFile>test.ttf</FontFile>";
            }
            Xml("Doc_0/DocumentRes.xml", $"<Res xmlns='{ns}' BaseLoc='Res'><DrawParams><DrawParam ID='8' LineWidth='2'/></DrawParams><Fonts><Font ID='9' FontName='Arial'>{fontFile}</Font></Fonts><MultiMedias>{media}</MultiMedias></Res>");
        }
        stream.Position = 0;
        using var renderer = new OfdRenderer(stream, new RenderConfig(dpi));
        return SKBitmap.Decode(renderer.RenderPageToBitmap());
    }
}
