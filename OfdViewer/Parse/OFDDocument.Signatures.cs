using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using OfdViewer.ESeal.Abstractions.Models;
using OfdViewer.ESeal.Parsers.Common;
using OFDViewer.Models.BaseType;

namespace OFDViewer.Parse;

/// <summary>
/// 提供基于 OFD 包内原始条目的电子签名和电子签章核验能力。
/// </summary>
public partial class OFDDocument
{
    /// <summary>
    /// 分离读取模式的原始条目视图；不可用重新序列化的模型替代已签署字节。
    /// </summary>
    internal IReadOnlyDictionary<string, byte[]>? SignatureSourceFiles { get; set; }
    /// <summary>
    /// 读取时声明的签名索引路径；即使索引缺件也保留，以免误判为无签名。
    /// </summary>
    internal string? SignatureIndexPath { get; set; }

    /// <summary>
    /// 验证当前文档签名索引中的全部签名。只验证读取时的包内原始字节，
    /// 不验证尚未保存的内存模型修改；修改后须保存并重新打开再验签。
    /// 按需读取模式下须保持读取器打开，释放后调用会抛出异常。
    /// </summary>
    /// <param name="options">信任根、候选中间证书、CRL 和核验时间，缺省使用默认策略。</param>
    /// <returns>每条签名的独立结果；无签名时为空列表，不能据此认定签名有效。</returns>
    /// <exception cref="ObjectDisposedException">按需读取模式对应的归档已释放。</exception>
    public IReadOnlyList<SignatureVerificationResult> VerifySignatures(SignatureVerificationOptions? options = null)
    {
        // 同时检查读取时的索引声明和内存集合；仅凭集合为空无法区分无签名与索引缺失。
        if (SignatureIndexPath == null && Signatures == null && (SignDocs == null || SignDocs.Count == 0)) return [];
        // 优先采用读取时的路径，保留非标准目录结构，避免重新推导 Doc_0 等约定路径。
        string indexPath = SignatureIndexPath ?? SignsFilePath;
        var results = new List<SignatureVerificationResult>();
        try
        {
            // 从快照或仍打开的源包读取索引，所有临时流均在本层释放。
            using var indexStream = OpenSignatureFile(new ST_Loc(indexPath).Path);
            // 使用受限 XML 读取器，不允许索引触发外部实体读取。
            var index = ReadSignatureXml(indexStream);
            XNamespace ns = Constants.OFD_NAMESPACE_URI;
            // 仅遍历 OFD 命名空间下的签名登记，按索引顺序保留结果。
            foreach (var entry in index.Root?.Elements(ns + "Signature") ?? [])
            {
                // 相对 BaseLoc 以索引所在目录为基准，包根路径直接定位，并检查路径越界。
                string path = ResolveMetadataPath(indexPath, new ST_Loc((string?)entry.Attribute("BaseLoc") ?? ""));
                // 单条签名的内容错误转成该条诊断，不覆盖已经取得的其他签名结果。
                results.Add(VerifyPackageSignature(path, options));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException or ArgumentException)
        {
            var failure = new SignatureVerificationResult { SignaturePath = indexPath };
            failure.Checks.Add(new("签名索引", indexPath, VerificationStatus.Invalid, ex.Message));
            results.Add(failure);
        }
        return results;
    }

    /// <summary>
    /// 验证一份签名描述的文件引用摘要，并将其原始字节交给密码学验证器。
    /// </summary>
    /// <param name="path">签名描述文件相对于包根的规范化路径。</param>
    /// <param name="options">密码学验证所需的外部信任材料。</param>
    /// <returns>包含引用来源、目标路径及密码学检查的累计诊断。</returns>
    private SignatureVerificationResult VerifyPackageSignature(string path, SignatureVerificationOptions? options)
    {
        var result = new SignatureVerificationResult { SignaturePath = path };
        try
        {
            // 原始描述字节既用于解析引用，也用于验签，两者必须对应同一份内容。
            using var description = OpenSignatureFile(path);
            // 暂存原始 XML，避免解析后再序列化改变空白、前缀或属性顺序。
            using var bytes = new MemoryStream();
            // 源包流已受归档大小限制；分离模式使用读取时保留的条目。
            description.CopyTo(bytes);
            // CopyTo 后位于流尾，解析前必须回到起点。
            bytes.Position = 0;
            // XML 树只用于取得引用及算法，不作为签名原文重新输出。
            var xml = ReadSignatureXml(bytes);
            XNamespace ns = Constants.OFD_NAMESPACE_URI;
            var root = xml.Root;
            // 拒绝缺少或重复的关键节点，防止解析依据与实际签名对象发生歧义。
            if (root?.Name != ns + "Signature" || root.Elements(ns + "SignedInfo").Count() != 1 ||
                root.Elements(ns + "SignedValue").Count() != 1)
                throw new InvalidDataException("签名描述缺少唯一的 SignedInfo 或 SignedValue。");
            // SignedInfo 记录文件保护范围；SignedValue 则指向独立的签名值文件。
            var info = root.Element(ns + "SignedInfo");
            var references = info?.Element(ns + "References");
            // 缺少保护文件列表属于描述损坏，不能把“没有可比较项”视为全部通过。
            if (references == null || !references.Elements(ns + "Reference").Any())
                throw new InvalidDataException("签名描述缺少引用摘要列表。");
            // OFD Signature.xsd 规定 CheckMethod 省略时为 MD5；只在缺省时应用该值。
            string algorithm = (string?)references.Attribute("CheckMethod") ?? "MD5";
            foreach (var reference in references.Elements(ns + "Reference"))
            {
                // 先保留声明的目标，路径解析失败时也能在诊断中指出原始 FileRef。
                string target = (string?)reference.Attribute("FileRef") ?? "";
                try
                {
                    // 统一正反斜杠和相对目录后检查边界，不将包内路径拼接为宿主机路径。
                    target = ResolveMetadataPath(path, new ST_Loc(target));
                    // 每个引用独立打开原始条目，检查完成即释放，不依赖页面模型内容。
                    using var stream = OpenSignatureFile(target);
                    // 摘要按流读取，保留原文件的 BOM、换行及二进制内容。
                    byte[] actual = SignedValueVerifier.ComputeDigest(algorithm, stream);
                    // CheckValue 保存 Base64 文本，必须解码后比较二进制摘要。
                    byte[] expected = Convert.FromBase64String((string?)reference.Element(ns + "CheckValue") ?? "");
                    // 不根据摘要文本格式或前缀判断匹配，避免忽略实际字节差异。
                    bool valid = CryptographicOperations.FixedTimeEquals(actual, expected);
                    result.Checks.Add(new("引用摘要", target, valid ? VerificationStatus.Valid : VerificationStatus.Invalid,
                        valid ? "包内原始字节摘要匹配。" : $"引用摘要不匹配，来源：{path}"));
                }
                catch (NotSupportedException ex)
                {
                    // 算法未实现意味着尚未验证，并不能证明被引用文件已被篡改。
                    result.Checks.Add(new("引用摘要", target, VerificationStatus.NotVerified, ex.Message));
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or FormatException)
                {
                    // 缺件、路径越界和非法摘要编码均带上引用来源，并继续检查其余条目。
                    result.Checks.Add(new("引用摘要", target, VerificationStatus.Invalid, $"来源：{path}。{ex.Message}"));
                }
            }
            // 签名值路径同样以描述文件为基准，兼容独立签章目录和包根绝对路径。
            string valuePath = ResolveMetadataPath(path, new ST_Loc(root.Element(ns + "SignedValue")?.Value ?? ""));
            // 签名值必须来自原包，不能读取可编辑 SignDocument 中可能已经替换的数组。
            using var signedValue = OpenSignatureFile(valuePath);
            using var valueBytes = new MemoryStream();
            signedValue.CopyTo(valueBytes);
            // ToArray 获取完整缓冲内容，与 XML 解析器当前停在何处无关。
            var crypto = SignedValueVerifier.Verify(valueBytes.ToArray(), bytes.ToArray(), options,
                info?.Element(ns + "SignatureMethod")?.Value);
            // 保留此前的摘要失败；密码学验证通过也不能覆盖文件引用错误。
            result.Checks.AddRange(crypto.Checks);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException or ArgumentException)
        {
            result.Checks.Add(new("签名描述", path, VerificationStatus.Invalid, ex.Message));
        }
        return result;
    }

    /// <summary>
    /// 使用禁止 DTD、外部解析和无界文本读取的设置解析签名相关 XML。
    /// </summary>
    /// <param name="stream">待读取的原始内容流；读取器关闭时保留该流，由调用方释放。</param>
    private static XDocument ReadSignatureXml(Stream stream)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            // 签名文件属于不可信输入，不允许实体展开或访问包外资源。
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            // 限制解析后的字符规模，避免体积受限的 ZIP 条目触发无界 XML 内存分配。
            MaxCharactersInDocument = OFDArchiveReadLimits.Default.MaxXmlCharacters
        });
        return XDocument.Load(reader);
    }

    /// <summary>
    /// 从同一次读取保留的原始快照或源归档打开验签条目。
    /// </summary>
    /// <param name="path">已规范化、区分大小写的包内路径，不包含宿主机目录。</param>
    /// <returns>调用方负责释放的只读流。</returns>
    /// <exception cref="FileNotFoundException">快照或归档中不存在目标条目。</exception>
    /// <exception cref="InvalidOperationException">文档没有原始包可供验证。</exception>
    /// <exception cref="ObjectDisposedException">按需读取模式的源归档已经释放。</exception>
    private Stream OpenSignatureFile(string path)
    {
        // 分离模式即使缺件也不回退到其他来源，防止混用两份文档的字节。
        if (SignatureSourceFiles != null)
        {
            if (SignatureSourceFiles.TryGetValue(path, out var data))
                // 只读包装快照数组，不复制内容，也不允许调用方通过该流修改它。
                return new MemoryStream(data, false);
            throw new FileNotFoundException($"找不到 OFD 包内条目：{path}", path);
        }
        // 直接打开归档流，让归档保留释放后调用的异常及单条目大小限制。
        if (ResourceArchive != null) return ResourceArchive.OpenFileStream(path);
        throw new InvalidOperationException("文档没有可用于验签的原始归档，请保存后重新打开。");
    }
}
