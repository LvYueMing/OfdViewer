using System.IO.Compression;
using OFDViewer.Models.Annotation;
using OFDViewer.Models.Attachment;
using OFDViewer.Models.BaseStructure.Pages;
using OFDViewer.Models.BaseStructure.Pages.PageBlockItems;
using OFDViewer.Models.BaseStructure.Resources;
using OFDViewer.Models.BaseStructure.Resources.ResItems;
using OFDViewer.Models.BaseType;
using OFDViewer.Models.CustomTag;
using OFDViewer.Models.Enums;
using OFDViewer.Models.PageDesc.Colors;
using OFDViewer.Parse;
using OFDViewer.Render;
using SkiaSharp;
using Xunit;

namespace OFDViewer.Tests;

public class PackagePreservationTests
{
    /// <summary>
    /// 验证 OFD 和 OFD-H 的模板分层渲染，以及创建和另存时的包内条目保真。
    /// </summary>
    /// <param name="type">本次测试使用的文档类型。</param>
    [Theory]
    [InlineData(DocumentType.OFD)]
    [InlineData(DocumentType.OFD_H)]
    public void CreateAndSaveAsPreservesPartsAndRendersTemplateLayers(DocumentType type)
    {
        var root = new OFDRootDocument();
        root.RootOfd.DocType = type;
        var doc = root.DefaultOFDDocument;
        doc.NewPageDoc();
        var page = doc.PageDocs.Single();
        page.Page.Template = [];

        // 三层模板各自引用绘制参数，并将矩形依次右移，使相邻矩形部分重叠。
        int index = 0;
        foreach (var (order, rgb) in new[] { (LayerType.Background, "255 0 0"), (LayerType.Body, "0 255 0"), (LayerType.Foreground, "0 0 255") })
        {
            doc.NewTemplateDoc();
            var template = doc.TemplateDocs.Last();
            page.Page.Template.Add(new PageTemplate { TemplateID = new ST_RefID(template.TemplateId), ZOrder = order });
            template.TemplatePage.PageRes = ["TemplateRes.xml"];
            uint drawId = (uint)(100 + index);
            template.TemplateRes = new Res { BaseLoc = "Res", ResItems = [
                new DrawParams { drawParams = [new DrawParam { ID = drawId, FillColor = new CT_Color { ValueString = rgb } }] }
            ] };
            template.TemplatePage.Content = [new Layer { ID = (uint)(200 + index), PageBlockItems = [
                new PathObject { ID = (uint)(300 + index), Boundary = new ST_Box(index * 5, 0, 10, 10),
                    Fill = true, Stroke = false, DrawParam = new ST_RefID(drawId), AbbreviatedData = "M 0 0 L 10 0 L 10 10 L 0 10 C" }
            ] }];
            index++;
        }
        // 设置最大对象 ID，使其覆盖样本中手动分配的 ID。
        doc.Document.CommonData.MaxUnitID = 500u;

        // 同时准备索引和正文，覆盖附件、自定义标引以及使用自定义目录的注释。
        doc.Document.Attachments = "Attachs/Attachments.xml";
        doc.Attachments = new Attachments { AttachmentList = [new CT_Attachment { ID = 400u, Name = "data", FileLoc = "data.bin" }] };
        root.AdditionalFiles["Doc_0/Attachs/data.bin"] = [0, 1, 255];
        doc.Document.CustomTags = "Tags/CustomTags.xml";
        doc.CustomTags = new CustomTags { Tags = [new CustomTag { NameSpace = "urn:test", FileLoc = "content.xml" }] };
        root.AdditionalFiles["Doc_0/Tags/content.xml"] = "<data/>"u8.ToArray();
        doc.Document.Annotations = "Notes/list.xml";
        doc.Annotations = new Annotations { Pages = [new Models.Annotation.Page { PageID = new ST_RefID(page.PageId), FileLoc = "one.xml" }] };
        doc.AddPageAnnotDoc(new PageAnnotDocument("Doc_0/Notes/one.xml") {
            PageId = new ST_RefID(page.PageId), PageAnnot = new PageAnnot { Annotations = [new Annot { ID = 401u, Remark = "review" }] }
        });

        // 检查首次保存是否写入注释正文、标引正文及原始附件字节。
        using var created = Save(root);
        var files = Entries(created);
        Assert.Contains("Doc_0/Notes/one.xml", files.Keys);
        Assert.Contains("Doc_0/Tags/content.xml", files.Keys);
        Assert.Equal(new byte[] { 0, 1, 255 }, files["Doc_0/Attachs/data.bin"]);
        // 模拟第三方生成器留下的 XML 注释和换行，用于检查另存时是否保留原始字节。
        using (var archive = new ZipArchive(created, ZipArchiveMode.Update, true))
        {
            var entry = archive.GetEntry("OFD.xml")!;
            using var stream = entry.Open();
            stream.Seek(0, SeekOrigin.End);
            stream.Write("\n<!--producer-->\n"u8);
        }
        var original = Entries(created);
        created.Position = 0;
        OFDRootDocument imported;
        // 先关闭读取器，再另存，验证关闭源归档后仍能逐条目保留原始内容。
        using (var reader = new OFDReader(created, true)) imported = reader.ParseOFDDocument();
        Assert.Equal("review", imported.DefaultOFDDocument.PageAnnotDocs.Single().PageAnnot.Annotations.Single().Remark);
        using var saved = Save(imported);
        var actual = Entries(saved);
        Assert.Equal(original.Keys.Order(), actual.Keys.Order());
        foreach (var (path, bytes) in original) Assert.Equal(bytes, actual[path]);

        saved.Position = 0;
        using var renderer = new OfdRenderer(saved);
        using var bitmap = SKBitmap.Decode(renderer.RenderPageToBitmap());
        // 在 96 DPI 下取样三个像素，依次检查背景颜色、正文覆盖背景、前景覆盖正文。
        Assert.Equal(SKColors.Red, bitmap.GetPixel(8, 8));
        Assert.Equal(SKColors.Lime, bitmap.GetPixel(26, 8));
        Assert.Equal(SKColors.Blue, bitmap.GetPixel(45, 8));

        // 修改入口文件中的标题，重开确认修改生效，再逐字节检查其他条目。
        imported.RootOfd.DocBodies[0].DocInfo.Title = "Edited";
        using var edited = Save(imported);
        using var reopened = new OFDReader(edited, true);
        Assert.Equal("Edited", reopened.ParseOFDDocument().RootOfd.DocBodies[0].DocInfo.Title);
        var changed = Entries(edited);
        Assert.All(original.Keys.Where(path => path != "OFD.xml"), path => Assert.Equal(original[path], changed[path]));
    }

    // 写入器释放后保留内存流，并将位置归零以便后续读取。
    private static MemoryStream Save(OFDRootDocument root)
    {
        var stream = new MemoryStream();
        using (var writer = new OFDWriter(stream, true))
        {
            writer.WriteDocument(root);
            writer.Save();
        }
        stream.Position = 0;
        return stream;
    }

    // 按包内路径提取每个 ZIP 条目的解压字节，供保存前后逐项比较。
    private static Dictionary<string, byte[]> Entries(MemoryStream stream)
    {
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, true);
        return zip.Entries.ToDictionary(entry => entry.FullName, entry =>
        {
            using var source = entry.Open();
            using var result = new MemoryStream();
            source.CopyTo(result);
            return result.ToArray();
        });
    }
}
