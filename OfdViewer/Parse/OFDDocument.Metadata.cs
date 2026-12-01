using System.Xml;
using System.Xml.Linq;
using OFDViewer.Models.Attachment;
using OFDViewer.Models.BaseStructure.Pages;
using OFDViewer.Models.BaseStructure.Pages.PageBlockItems;
using OFDViewer.Models.BaseType;
using OFDViewer.Models.CustomTag;
using OFDViewer.Models.Extension;
using OFDViewer.Models.Extension.ExtensionItems;
using OFDViewer.Models.PageDesc;

namespace OFDViewer.Parse;

/// <summary>
/// 提供附件、标引和扩展数据的包内读取与定位。
/// </summary>
public partial class OFDDocument
{
    /// <summary>
    /// 返回附件索引中的记录，供调用方选择要提取的附件。
    /// </summary>
    public IReadOnlyList<CT_Attachment> GetAttachments()
    {
        if (Attachments == null && HasFileLocation(Document?.Attachments))
            throw new FileNotFoundException($"找不到附件索引：{AttachmentsFilePath}", AttachmentsFilePath);
        return Attachments?.AttachmentList ?? [];
    }

    /// <summary>
    /// 打开附件记录所引用的原始内容流，调用方负责释放。
    /// </summary>
    public Stream OpenAttachment(CT_Attachment attachment)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        return OpenMetadataFile(ResolveMetadataPath(AttachmentsFilePath, attachment.FileLoc));
    }

    /// <summary>
    /// 返回文档的自定义标引记录。
    /// </summary>
    public IReadOnlyList<CustomTag> GetCustomTags()
    {
        if (CustomTags == null && HasFileLocation(Document?.CustomTags))
            throw new FileNotFoundException($"找不到自定义标引索引：{CustomTagsFilePath}", CustomTagsFilePath);
        return CustomTags?.Tags ?? [];
    }

    /// <summary>
    /// 打开自定义标引正文的原始内容流，调用方负责释放。
    /// </summary>
    public Stream OpenCustomTag(CustomTag tag)
    {
        ArgumentNullException.ThrowIfNull(tag);
        return OpenMetadataFile(ResolveMetadataPath(CustomTagsFilePath, tag.FileLoc));
    }

    /// <summary>
    /// 从标引正文读取 OFD 对象引用，返回标引名称、从零开始的页码及实际页面图元。
    /// </summary>
    public IReadOnlyList<(string TagName, int PageIndex, CT_GraphicUnit Object)> LocateCustomTagObjects(CustomTag tag)
    {
        ArgumentNullException.ThrowIfNull(tag);
        string path = ResolveMetadataPath(CustomTagsFilePath, tag.FileLoc);
        using var stream = OpenMetadataFile(path);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = OFDArchiveReadLimits.Default.MaxXmlCharacters
        });

        try
        {
            var references = new List<(string, int, CT_GraphicUnit)>();
            var tags = XDocument.Load(reader);
            var pages = new Dictionary<int, SortedDictionary<uint, CT_GraphicUnit>>();
            foreach (var reference in tags.Root!.DescendantsAndSelf(XName.Get("ObjectRef", Constants.OFD_NAMESPACE_URI)))
            {
                if (!ST_ID.TryParse((string?)reference.Attribute("PageRef"), out var pageId) || !pageId.IsValid)
                    throw new InvalidDataException($"标引对象引用无效：{path}");

                int pageIndex = PageDocs.FindIndex(page => page.PageId == pageId.RawValue);
                if (pageIndex < 0)
                    throw new InvalidDataException($"标引 {path} 引用的页面 {pageId} 不存在。");

                var page = PageDocs[pageIndex];
                if (!pages.TryGetValue(pageIndex, out var targets))
                {
                    targets = new SortedDictionary<uint, CT_GraphicUnit>();
                    CollectTaggedObjects(page.Page?.Content ?? [], targets);
                    foreach (var template in page.Page?.Template ?? [])
                        CollectTaggedObjects(GetTemplatePage(template.TemplateID.ReferencedId)?.Content ?? [], targets);
                    pages.Add(pageIndex, targets);
                }

                string tagName = reference.Parent?.Name.LocalName ?? reference.Name.LocalName;
                foreach (string term in reference.Value.Split(',', StringSplitOptions.TrimEntries))
                {
                    int separator = term.IndexOf('-');
                    if (separator < 0 && ST_ID.TryParse(term, out var id) && targets.TryGetValue(id.RawValue, out var target))
                    {
                        references.Add((tagName, pageIndex, target));
                        continue;
                    }
                    if (separator >= 0 && TryReadObjectRange(term, separator, out uint start, out uint end))
                    {
                        int previousCount = references.Count;
                        foreach (var (objectId, graphic) in targets)
                        {
                            if (objectId > end) break;
                            if (objectId >= start) references.Add((tagName, pageIndex, graphic));
                        }
                        if (references.Count > previousCount) continue;
                    }
                    throw new InvalidDataException($"标引 {path} 无法定位页面对象 {term}：{page.PageFilePath}");
                }
            }
            return references;
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException($"无法解析自定义标引正文：{path}。{ex.Message}", ex);
        }
    }

    /// <summary>
    /// 返回扩展索引中的记录，保留内联数据和外部正文引用。
    /// </summary>
    public IReadOnlyList<CT_Extension> GetExtensions()
    {
        if (Extensions == null && HasFileLocation(Document?.Extensions))
            throw new FileNotFoundException($"找不到扩展索引：{ExtensionsFilePath}", ExtensionsFilePath);
        return Extensions?.ExtensionList ?? [];
    }

    /// <summary>
    /// 打开扩展索引中 ExtendData 所引用的原始内容流，调用方负责释放。
    /// </summary>
    public Stream OpenExtensionData(ExtendData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return OpenMetadataFile(ResolveMetadataPath(ExtensionsFilePath, data.Loc.GetValueOrDefault()));
    }

    /// <summary>
    /// 以索引文件所在目录或 OFD 包根目录为基准，解析被引用条目的包内路径。
    /// </summary>
    private static string ResolveMetadataPath(string indexPath, ST_Loc location)
    {
        if (!HasFileLocation(location))
            throw new InvalidDataException($"索引中缺少目标路径：{indexPath}");
        string? directory = Path.GetDirectoryName(indexPath.Replace('\\', '/'));
        string path = location.IsPackageRooted || string.IsNullOrEmpty(directory)
            ? location.Path
            : new ST_Loc($"{directory}/{location.Path}").Path;
        if (path is "." or ".." || path.StartsWith("../", StringComparison.Ordinal))
            throw new InvalidDataException($"索引中的目标路径超出 OFD 包：{indexPath} → {location.XmlPath}");
        return path;
    }

    /// <summary>
    /// 判断可选路径是否引用了文件。
    /// </summary>
    private static bool HasFileLocation(ST_Loc? location) =>
        !string.IsNullOrWhiteSpace(location?.Path) && location.Value.Path != ".";

    /// <summary>
    /// 优先从分离的原始条目读取，否则按需打开源归档条目。
    /// </summary>
    private Stream OpenMetadataFile(string path)
    {
        if (DetachedFiles?.TryGetValue(path, out var bytes) == true)
            return new MemoryStream(bytes, writable: false);
        if (ResourceArchive?.FileExists(path) == true)
            return ResourceArchive.OpenFileStream(path);
        throw new FileNotFoundException($"找不到 OFD 包内条目：{path}", path);
    }

    /// <summary>
    /// 收集图层及其嵌套页面块中的图元，按对象 ID 建立索引。
    /// </summary>
    private static void CollectTaggedObjects(IEnumerable<BasePageBlock> blocks, IDictionary<uint, CT_GraphicUnit> targets)
    {
        foreach (var block in blocks)
        {
            if (block is CT_PageBlock container)
            {
                CollectTaggedObjects(container.PageBlockItems ?? [], targets);
                continue;
            }
            ST_ID id = block switch
            {
                TextObject text => text.ID,
                PathObject path => path.ID,
                ImageObject image => image.ID,
                CompositeObject composite => composite.ID,
                _ => ST_ID.Invalid
            };
            if (id.IsValid && block is CT_GraphicUnit graphic) targets.TryAdd(id.RawValue, graphic);
        }
    }

    /// <summary>
    /// 解析对象 ID 范围，允许省略起点或终点。
    /// </summary>
    private static bool TryReadObjectRange(string term, int separator, out uint start, out uint end)
    {
        var lower = term.AsSpan(0, separator).Trim();
        var upper = term.AsSpan(separator + 1).Trim();
        start = 1;
        end = uint.MaxValue;
        return (!lower.IsEmpty || !upper.IsEmpty) &&
            (lower.IsEmpty || uint.TryParse(lower, out start)) &&
            (upper.IsEmpty || uint.TryParse(upper, out end)) && start > 0 && start <= end;
    }
}
