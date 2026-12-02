using System.Security.Cryptography;
using OFDViewer.Models.BaseType;
using OFDViewer.Utils;

namespace OFDViewer.Parse;

/// <summary>
/// 按 OFD 包内路径登记待序列化的对象和二进制文件，供新建文档和另存使用。
/// 新建时，例如将页面对象写入 Doc_0/Pages/Page_0/Content.xml，将图片写入资源目录。
/// 另存时，检查待序列化的对象是否有修改。未修改的 XML 沿用原始字节，已修改的对象重新生成 XML。
/// 附件文件、自定义标引文件等其他原包条目也会一并写回。
/// </summary>
internal sealed class PackageParts
{
    /// <summary>
    /// 按 OFD 包内路径登记 XML 序列化委托。例如，OFD.xml 对应 RootOFD 对象的序列化委托。
    /// </summary>
    /// <remarks>
    /// 字典的键是相对于包根目录的路径，使用正斜杠并区分大小写。
    /// 字典的值是委托列表。每个委托接收一个布尔参数，指定是否校验对象的必填项，并返回序列化后的 XML 字节。
    /// 登记时只保存委托，计算摘要或写出时才执行。委托捕获待序列化对象的引用，
    /// 因此执行时读取的是该对象当时的属性值。每次保存都会按当前文档重新登记委托。
    /// 多个页面可以引用同一个资源描述文件，因此同一路径可以登记多个委托。
    /// 写出前逐字节比较各委托的结果。内容一致时只写一个条目，内容不一致时报错。
    /// </remarks>
    private readonly Dictionary<string, List<Func<bool, byte[]>>> xmlSerializersByPath = new(StringComparer.Ordinal);
    // 按包内路径保存资源文件、印章文件和签名值等二进制内容。
    private readonly Dictionary<string, byte[]> binaries = new(StringComparer.Ordinal);

    /// <summary>
    /// 登记对象对应的 XML 条目，在计算摘要或写出时再序列化。
    /// </summary>
    /// <typeparam name="T">待序列化对象的类型。</typeparam>
    /// <param name="path">XML 文件的包内路径。</param>
    /// <param name="model">待序列化的对象，为空时跳过。</param>
    private void Xml<T>(string path, T model) where T : class
    {
        if (model == null) return;
        string key = Key(path);
        if (!xmlSerializersByPath.TryGetValue(key, out var serializerDelegates))
            xmlSerializersByPath.Add(key, serializerDelegates = []);
        // 把一个委托（可以稍后调用的代码）加入列表
        // 委托里的代码用到了外层方法的 model 参数，C# 会让这个委托捕获外部变量 model 并持有 model 变量(对象引用)，
        // 即使 Xml<T> 方法已经执行完，列表里的委托稍后仍然可以访问它。这种写法叫闭包
        serializerDelegates.Add(validate =>
        {
            using var buffer = new MemoryStream();
            XmlHelper.SerializeToStream(model, buffer, validate);
            return buffer.ToArray();
        });
    }

    /// <summary>
    /// 将路径分隔符统一为正斜杠，并去掉开头的斜杠，作为条目查找键。
    /// </summary>
    /// <param name="path">原始包内路径。</param>
    /// <returns>相对于包根目录的条目键。</returns>
    private static string Key(string path) => path.Replace('\\', '/').TrimStart('/');

    /// <summary>
    /// 根据基准目录解析文件路径并登记二进制条目。同一路径可以重复引用相同内容。
    /// </summary>
    /// <param name="directory">解析文件路径所用的包内基准目录。</param>
    /// <param name="files">文件路径与对应字节内容。</param>
    /// <exception cref="InvalidDataException">同一包内路径对应不同的文件内容。</exception>
    private void Files(string directory, Dictionary<string, byte[]> files)
    {
        if (files == null) return;
        foreach (var (name, content) in files)
        {
            if (string.IsNullOrWhiteSpace(name) || content == null) continue;
            string path = Key(ST_Loc.GetAbsolutePath(name, directory).Path);
            if (!binaries.TryAdd(path, content) && !binaries[path].AsSpan().SequenceEqual(content))
                throw new InvalidDataException($"Conflicting resource contents at {path}");
        }
    }

    /// <summary>
    /// 登记包入口文件 OFD.xml，并收集各子文档的条目。
    /// </summary>
    /// <param name="root">OFD 包的根文档对象。</param>
    internal void Add(OFDRootDocument root)
    {
        Xml(root.RootOfdFile, root.RootOfd);
        foreach (var doc in root.Docs)
            if (doc != null) Add(doc);
    }

    /// <summary>
    /// 登记子文档描述、资源和各类索引，并收集页面、模板、页面注释及签章条目。
    /// </summary>
    /// <param name="doc">要收集条目的子文档。</param>
    private void Add(OFDDocument doc)
    {
        Xml(doc.DocumentFilePath, doc.Document);
        Xml(doc.PublicResourceFilePath, doc.PublicResource);
        Xml(doc.DocumentResourceFilePath, doc.DocumentResource);
        Xml(doc.SignsFilePath, doc.Signatures);
        Xml(doc.AnnotationsFilePath, doc.Annotations);
        Xml(doc.AttachmentsFilePath, doc.Attachments);
        Xml(doc.CustomTagsFilePath, doc.CustomTags);
        Xml(doc.ExtensionsFilePath, doc.Extensions);
        Files(doc.ResDirectoryPath, doc.ResFiles);
        foreach (var annotation in doc.PageAnnotDocs ?? [])
            Xml(annotation.PageAnnotFilePath, annotation.PageAnnot);
        foreach (var template in doc.TemplateDocs ?? [])
        {
            Xml(template.TemplateFilePath, template.TemplatePage);
            Xml(template.TemplateResFilePath, template.TemplateRes);
            Files(ResourceDirectory(template.TemplateResFilePath, template.TemplateRes?.BaseLocString), template.TemplateResFiles);
        }
        foreach (var page in doc.PageDocs ?? [])
            if (page != null) Add(page);
        foreach (var sign in doc.SignDocs ?? [])
            if (sign != null) Add(sign);
    }

    /// <summary>
    /// 以资源描述文件所在目录为基准解析 BaseLoc。未指定 BaseLoc 时使用 Res 子目录。
    /// </summary>
    /// <param name="indexPath">资源描述文件的包内路径。</param>
    /// <param name="baseLoc">资源描述文件中的 BaseLoc 属性值。</param>
    /// <returns>资源文件所在的包内目录。</returns>
    internal static string ResourceDirectory(string indexPath, string baseLoc) =>
        ST_Loc.GetAbsolutePath(baseLoc ?? "Res", Path.GetDirectoryName(indexPath)).Path;

    /// <summary>
    /// 登记页面内容、页面资源描述文件和页面私有资源。
    /// </summary>
    /// <param name="page">要收集条目的页面。</param>
    private void Add(PageDocument page)
    {
        Xml(page.PageFilePath, page.Page);
        Xml(page.PageResFilePath, page.PageRes);
        Files(ResourceDirectory(page.PageResFilePath, page.PageRes?.BaseLocString), page.PageResFiles);
    }

    /// <summary>
    /// 登记签名描述文件，并按其引用路径收集已有的电子印章文件和签名值文件。
    /// </summary>
    /// <param name="sign">要收集条目的签名或签章对象。</param>
    private void Add(SignDocument sign)
    {
        Xml(sign.SignFilePath, sign.Signature);

        var files = new Dictionary<string, byte[]>();
        if (sign.Seal != null)
            files.Add(sign.Signature?.SignedInfo?.Seal?.BaseLoc.Path ?? "Seal.esl", sign.Seal);
        if (sign.SignedValue != null)
            files.Add(sign.Signature?.SignedValue.Path ?? "SignedValue.dat", sign.SignedValue);
        Files(sign.SignDirectoryPath, files);
    }

    /// <summary>
    /// 将刚读入的对象重新序列化并记录 SHA-256 摘要，供另存时判断对象内容是否修改。
    /// 根据读取模式复制源条目的原始字节，或保留源归档供后续按需读取。
    /// </summary>
    /// <param name="root">用于保存摘要和原始条目数据的根文档。</param>
    /// <param name="archive">文档的源归档。</param>
    /// <param name="detachFiles">为 true 时复制所需内容，关闭读取器后仍可访问和另存。</param>
    /// <exception cref="InvalidDataException">复制内容超过解压总量上限，或条目大小与实际内容不符。</exception>
    internal void CaptureOriginals(OFDRootDocument root, OFDArchive archive, bool detachFiles)
    {
        // 按需读取时保留源归档，预览需要资源文件时再读取。
        if (!detachFiles) root.SourceArchive = archive;
        long total = 0;
        foreach (var (path, length) in archive.Files)
        {
            string key = Key(path);
            bool modeled = xmlSerializersByPath.TryGetValue(key, out var serializerDelegates);
            if (modeled) root.OriginalModelHashes.Add(key, SHA256.HashData(serializerDelegates![0](false)));
            if (!detachFiles) continue;
            if (length > archive.MaxExtractedBytes - total)
                throw new InvalidDataException($"OFD snapshot exceeds its size limit at {path}");
            total += length;
            if (binaries.ContainsKey(key)) continue;
            using var input = archive.OpenFileStream(path);
            var content = new byte[checked((int)length)];
            input.ReadExactly(content);
            if (input.ReadByte() != -1)
                throw new InvalidDataException($"Incorrect uncompressed length for {path}");
            var entries = modeled ? root.OriginalXml : root.AdditionalFiles;
            entries.Add(key, content);
        }
        if (detachFiles)
        {
            // 验签需要全部原始条目，包括已建模 XML 和已加载的签名值。
            // 字典独立于可编辑模型；二进制数组复制后不受 SignDocument 的修改影响。
            Dictionary<string, byte[]>? signatureSource = null;
            // 无签名文档不创建额外视图，避免预览普通文件时无谓保留二进制副本。
            if (root.Docs.Any(doc => doc.SignatureIndexPath != null))
            {
                // 已建模 XML 仍使用原始编码字节，路径比较与 ZIP 条目一致，区分大小写。
                signatureSource = new Dictionary<string, byte[]>(root.OriginalXml, StringComparer.Ordinal);
                // 附加条目可能被签名引用，只保留数组引用，不再复制其完整内容。
                foreach (var (path, data) in root.AdditionalFiles) signatureSource.TryAdd(path, data);
                // 模型暴露的二进制数组可被就地编辑，复制后保证验签视图不随模型修改。
                foreach (var (path, data) in binaries) signatureSource.TryAdd(path, (byte[])data.Clone());
            }
            foreach (var doc in root.Docs)
            {
                doc.ResourceArchive = null;
                doc.DetachedFiles = root.AdditionalFiles;
                // 多个子文档共享同一原包视图，允许签名引用跨文档条目且不重复占用内存。
                doc.SignatureSourceFiles = signatureSource;
            }
        }
    }

    /// <summary>
    /// 将已登记的条目写入目标归档。另存时复用未修改 XML 的原始字节，并补写其他源条目。
    /// </summary>
    /// <remarks>
    /// 已登记的 XML 和二进制条目优先写入。余下的原始条目从内存或仍打开的源归档补齐。
    /// </remarks>
    /// <param name="targetArchive">接收条目的目标归档。</param>
    /// <param name="root">要写入的根文档，另存时用于获取源条目数据。</param>
    /// <exception cref="InvalidDataException">条目重复写入，或同一路径的对象生成了不同的 XML 内容。</exception>
    internal void WriteTo(OFDArchive targetArchive, OFDRootDocument root)
    {
        // 记录已占用的包内路径。OFD 路径区分大小写，比较规则与登记条目时一致。
        var written = new HashSet<string>(StringComparer.Ordinal);

        // 写入单个条目的完整字节。路径已被占用时直接报错，避免 ZIP 中出现同名文件。
        void Write(string path, byte[] bytes)
        {
            if (!written.Add(path)) throw new InvalidDataException($"Duplicate OFD entry: {path}");
            using var target = targetArchive.CreateFileStream(path);
            target.Write(bytes);
        }

        // 1. 写入已登记的 XML，例如入口、页面和资源描述文件。
        foreach (var (path, serializerDelegates) in xmlSerializersByPath)
        {
            // OriginalModelHashes 保存的是读取时将对象重新序列化后计算的摘要。
            root.OriginalModelHashes.TryGetValue(path, out var originalHash);
            // 执行第一个序列化委托，得到当前对象的 XML 字节。
            // 同路径的其他委托与这些字节比较。判断对象是否修改时，再计算这些字节的摘要与 originalHash 比较。
            // 已有条目先跳过必填项校验，以便按读取时的方式计算摘要。新条目直接执行校验。
            var currentXmlBytes = serializerDelegates[0](originalHash == null);

            // 多个页面或文档引用同一份资源描述文件时，读取后可能各自持有一个资源描述对象。
            // 同一个包内路径只能写入一份 XML，因此要检查这些对象生成的字节是否一致。
            foreach (var serializeDelegate in serializerDelegates.Skip(1))
                if (!currentXmlBytes.AsSpan().SequenceEqual(serializeDelegate(originalHash == null)))
                    throw new InvalidDataException($"Conflicting XML models at {path}");

            if (originalHash != null && SHA256.HashData(currentXmlBytes).AsSpan().SequenceEqual(originalHash))
            {
                // 对象当前的序列化摘要与读取时一致，直接使用原 XML 字节，保留原文件的注释和格式。
                if (root.OriginalXml.TryGetValue(path, out var original))
                    Write(path, original);
                // 按需读取模式没有把原 XML 存入内存，此路径留给第 4 步从源归档复制。
                continue;
            }

            // 新条目已在上面完成校验。已有条目对应的对象发生变化时，校验后重新序列化并写入。
            Write(path, originalHash == null ? currentXmlBytes : serializerDelegates[0](true));
        }

        // 2. 写入从文档、页面和签章等对象收集的二进制条目，例如图片、字体、印章和签名值。
        foreach (var (path, bytes) in binaries) Write(path, bytes);

        // 3. 补写内存中保留的其他条目，例如 CT_Attachment.FileLoc 指向的附件文件，
        //    以及 CustomTag.FileLoc 指向的自定义标引文件。
        // 同一路径已经写入时，以前面写入的条目为准。
        foreach (var (path, bytes) in root.AdditionalFiles)
            if (!written.Contains(Key(path))) Write(Key(path), bytes);

        // 4. 按需读取模式下，从仍打开的源归档流式复制剩余条目。
        if (root.SourceArchive == null) return;
        foreach (var (path, _) in root.SourceArchive.Files)
        {
            // 比较时统一路径写法，实际复制时沿用源条目的路径。
            if (!written.Add(Key(path))) continue;

            // 读取时记录过摘要、保存时未登记对应对象的 XML，已从当前写入清单移除。
            if (root.OriginalModelHashes.ContainsKey(Key(path)) && !xmlSerializersByPath.ContainsKey(Key(path))) continue;
            using var source = root.SourceArchive.OpenFileStream(path);
            using var target = targetArchive.CreateFileStream(path);
            source.CopyTo(target);
        }
    }
}
