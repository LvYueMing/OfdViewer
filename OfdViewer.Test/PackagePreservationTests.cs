using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using OFDViewer.Models.Annotation;
using OFDViewer.Models.Attachment;
using OFDViewer.Models.BaseStructure.Pages;
using OFDViewer.Models.BaseStructure.Pages.PageBlockItems;
using OFDViewer.Models.BaseStructure.Resources;
using OFDViewer.Models.BaseStructure.Resources.ResItems;
using OFDViewer.Models.BaseType;
using OFDViewer.Models.CustomTag;
using OFDViewer.Models.Enums;
using OFDViewer.Models.Extension;
using OFDViewer.Models.Extension.ExtensionItems;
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

    /// <summary>
    /// 验证附件提取、标引定位及扩展内容在两种读取模式下的另存行为。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadsIndexedContentAndPreservesExtensionsOnSaveAs(bool detachFiles)
    {
        var root = new OFDRootDocument();
        var doc = root.DefaultOFDDocument;
        doc.NewPageDoc();
        var page = doc.PageDocs.Single();
        doc.Document.CommonData.MaxUnitID = 30u;
        var path = new PathObject { ID = 22u, Boundary = new ST_Box(1, 2, 3, 4), AbbreviatedData = "M 0 0 L 3 4" };
        var secondPath = new PathObject { ID = 26u, Boundary = new ST_Box(1, 2, 3, 4), AbbreviatedData = "M 0 0 L 3 4" };
        page.Page.Content = [new Layer { ID = 21u, PageBlockItems = [new PageBlock { PageBlockItems = [path, secondPath] }] }];

        doc.Document.Attachments = "Meta/attachments.xml";
        doc.Attachments = new Attachments { AttachmentList = [
            new CT_Attachment { ID = 23u, Name = "relative", FileLoc = "../Payload/data.bin" },
            new CT_Attachment { ID = 24u, Name = "rooted", FileLoc = "/Shared/external.bin" },
            new CT_Attachment { ID = 25u, Name = "missing", FileLoc = "missing.bin" }
        ] };
        root.AdditionalFiles["Doc_0/Payload/data.bin"] = [0, 1, 255];
        root.AdditionalFiles["Shared/external.bin"] = [2, 3, 254];
        doc.Document.CustomTags = "/Indexes/tags.xml";
        doc.CustomTags = new CustomTags { Tags = [
            new CustomTag { NameSpace = "urn:test", TypeID = "test", FileLoc = "body.xml" },
            new CustomTag { NameSpace = "urn:missing", FileLoc = "missing.xml" }
        ] };
        root.AdditionalFiles["Indexes/body.xml"] = Encoding.UTF8.GetBytes($"""
            <index xmlns="urn:test" xmlns:ofd="http://www.ofdspec.org/2016">
              <Title><ofd:ObjectRef PageRef="{page.PageId}">22</ofd:ObjectRef></Title>
              <Range><ofd:ObjectRef PageRef="{page.PageId}">22-26,26-</ofd:ObjectRef></Range>
              <Other><ObjectRef PageRef="1">999</ObjectRef></Other>
            </index>
            """);
        doc.Document.Extensions = "Meta/extensions.xml";
        doc.Extensions = new OFDViewer.Models.Extension.Extensions { ExtensionList = [
            new CT_Extension { AppName = "sample", RefId = new ST_RefID(22u), ExtensionItems = [
                new Property { Name = "version", Value = "1" },
                new ExtendData { Path = "/Shared/extension.xml" }
            ] }
        ] };
        root.AdditionalFiles["Shared/extension.xml"] = "<payload xmlns='urn:custom'>原始正文</payload>"u8.ToArray();

        using var source = Save(root);
        // 模拟外部生产者写入混合内容和自定义命名空间的内联扩展数据。
        using (var zip = new ZipArchive(source, ZipArchiveMode.Update, true))
        {
            var index = zip.GetEntry("Doc_0/Meta/extensions.xml")!;
            using var stream = index.Open();
            var xml = XDocument.Load(stream);
            xml.Root!.SetAttributeValue(XNamespace.Xmlns + "custom", "urn:custom");
            xml.Root!.Elements().Single().Add(new XElement(xml.Root.Name.Namespace + "Data",
                new XAttribute("Kind", "custom:sample"),
                "前缀", new XElement(XName.Get("value", "urn:custom"), "扩展"), "后缀"));
            stream.SetLength(0);
            xml.Save(stream);
        }
        var original = Entries(source);
        source.Position = 0;
        using var reader = new OFDReader(source, true);
        var parsed = reader.ParseOFDDocument(detachFiles);
        if (detachFiles) reader.Dispose();
        doc = parsed.DefaultOFDDocument;

        var attachments = doc.GetAttachments();
        using var relative = doc.OpenAttachment(attachments[0]);
        using var rooted = doc.OpenAttachment(attachments[1]);
        Assert.Equal(original["Doc_0/Payload/data.bin"], ReadBytes(relative));
        Assert.Equal(original["Shared/external.bin"], ReadBytes(rooted));
        var missing = Assert.Throws<FileNotFoundException>(() => doc.OpenAttachment(attachments[2]));
        Assert.Equal("Doc_0/Meta/missing.bin", missing.FileName);
        var tags = doc.GetCustomTags();
        Assert.Equal("test", tags[0].TypeID);
        var locations = doc.LocateCustomTagObjects(tags[0]);
        var tagged = Assert.Single(locations.Where(location => location.TagName == "Title"));
        Assert.Equal("Title", tagged.TagName);
        Assert.Equal(0, tagged.PageIndex);
        Assert.Equal(22u, Assert.IsType<PathObject>(tagged.Object).ID.RawValue);
        Assert.Equal(new[] { 22u, 26u, 26u }, locations.Where(location => location.TagName == "Range")
            .Select(location => Assert.IsType<PathObject>(location.Object).ID.RawValue));
        Assert.Equal("Indexes/missing.xml", Assert.Throws<FileNotFoundException>(() => doc.LocateCustomTagObjects(tags[1])).FileName);

        var extension = Assert.Single(doc.GetExtensions());
        using var body = doc.OpenExtensionData(Assert.Single(extension.ExtensionItems.OfType<ExtendData>()));
        Assert.Equal(original["Shared/extension.xml"], ReadBytes(body));
        using var unchanged = Save(parsed);
        var unchangedEntries = Entries(unchanged);
        Assert.All(original, part => Assert.Equal(part.Value, unchangedEntries[part.Key]));

        // 修改同一个索引内的属性，触发重新序列化并复核混合 XML 与引用正文。
        Assert.Single(extension.ExtensionItems.OfType<Property>()).Value = "2";
        using var edited = Save(parsed);
        var editedEntries = Entries(edited);
        Assert.Equal(original["Shared/extension.xml"], editedEntries["Shared/extension.xml"]);
        var updatedIndex = XDocument.Parse(Encoding.UTF8.GetString(editedEntries["Doc_0/Meta/extensions.xml"]).TrimStart('\uFEFF'));
        var inline = updatedIndex.Descendants(XName.Get("Data", Constants.OFD_NAMESPACE_URI)).Single();
        Assert.Equal("前缀扩展后缀", inline.Value);
        Assert.Equal("扩展", inline.Element(XName.Get("value", "urn:custom"))?.Value);
        Assert.Equal("custom:sample", (string?)inline.Attribute("Kind"));
        Assert.Equal("urn:custom", inline.GetNamespaceOfPrefix("custom")?.NamespaceName);
        edited.Position = 0;
        using var reopened = new OFDReader(edited, true);
        var savedDoc = reopened.ParseOFDDocument().DefaultOFDDocument;
        var savedExtension = Assert.Single(savedDoc.Extensions.ExtensionList);
        Assert.Equal("2", Assert.Single(savedExtension.ExtensionItems.OfType<Property>()).Value);
        using var savedBody = savedDoc.OpenExtensionData(Assert.Single(savedExtension.ExtensionItems.OfType<ExtendData>()));
        Assert.Equal(original["Shared/extension.xml"], ReadBytes(savedBody));
    }

    /// <summary>
    /// 将包内条目流读为字节，供回归测试比较。
    /// </summary>
    private static byte[] ReadBytes(Stream input)
    {
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>
    /// 核验发票样本附件的原始字节，并确认标引 XML 损坏时报告包内路径。
    /// </summary>
    [Fact]
    public void InvoiceAttachmentIsExtractedAndMalformedTagReportsItsPath()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Samples", "signedFile.ofd");
        using var reader = new OFDReader(path);
        var doc = reader.ParseOFDDocument(detachFiles: false).DefaultOFDDocument;
        var attachment = Assert.Single(doc.GetAttachments());
        using var actual = doc.OpenAttachment(attachment);
        using var zip = ZipFile.OpenRead(path);
        using var expected = zip.GetEntry("Doc_0/Attachs/original_invoice.xml")!.Open();
        Assert.Equal(ReadBytes(expected), ReadBytes(actual));

        var tag = Assert.Single(doc.GetCustomTags());
        var failure = Assert.Throws<InvalidDataException>(() => doc.LocateCustomTagObjects(tag));
        Assert.Contains("Doc_0/Tags/CustomTag.xml", failure.Message);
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
