using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using OfdViewer.ESeal.Abstractions.Models;
using Org.BouncyCastle.Asn1.Cms;
using Org.BouncyCastle.Cms;
using Org.BouncyCastle.Pkix;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Utilities.Collections;
using Org.BouncyCastle.X509;
using Org.BouncyCastle.X509.Store;

namespace OfdViewer.ESeal.Parsers.Common;

/// <summary>
/// 验证 CMS 普通签名、外置证书的原始签名及 GB/T 38540 V4 签章。
/// </summary>
public static class SignedValueVerifier
{
    /// <summary>
    /// 按原始字节验签；不重排 XML，不将签署者声明的时间作为可信核验时间。
    /// 原始签名需同时提供算法和证书，CMS 及 V4 从封装中取得算法及证书。
    /// </summary>
    /// <param name="signedValue">签名值文件的完整二进制内容，不能传入章图或摘要代替。</param>
    /// <param name="original">被签名原文的原始字节；OFD 场景中为签名描述 XML 文件。</param>
    /// <param name="options">外部证书、信任根、CRL 和核验时间；为空时采用默认策略。</param>
    /// <param name="signatureMethod">签名描述声明的算法 OID，原始签名模式下必须提供。</param>
    /// <returns>包含各核验环节诊断的结果；部分检查通过不代表整体验签成功。</returns>
    /// <exception cref="ArgumentNullException">签名值或原文字节数组为 null。</exception>
    public static SignatureVerificationResult Verify(byte[] signedValue, byte[] original,
        SignatureVerificationOptions? options = null, string? signatureMethod = null)
    {
        ArgumentNullException.ThrowIfNull(signedValue);
        ArgumentNullException.ThrowIfNull(original);
        options ??= new SignatureVerificationOptions();
        var result = new SignatureVerificationResult();
        try
        {
            // CMS 具有独立的 ContentInfo OID，避免将它误判为整数对或电子签章。
            if (IsCms(signedValue))
            {
                VerifyCms(signedValue, original, options, result);
            }
            else
            {
                // 先探测封装格式，防止提供外置证书后将完整 V4 记录误当作原始签名值。
                SignedValue? parsed = null;
                // 保存探测异常；原始 RSA 签名本身并不要求满足 ASN.1 结构。
                Exception? parseError = null;
                // 标准解析成功时保留原始 DER 字段，供后续逐字节验签。
                try { parsed = SignedValueParser.Parse(signedValue); }
                // 暂缓报告格式错误，允许随后使用外部证书验证无封装的签名值。
                catch (Exception ex) when (ex is FormatException or NotSupportedException) { parseError = ex; }
                // V4 内嵌的制章证书与签章证书承担不同职责，需要分别核验。
                if (parsed is V4Signature signature)
                    VerifyV4(signature, original, options, signatureMethod, result);
                else if (options.SignerCertificate != null && !string.IsNullOrWhiteSpace(signatureMethod))
                {
                    // 签名值正确只证明公钥与原文匹配，不能替代证书信任校验。
                    VerifySignature(original, signedValue, options.SignerCertificate, signatureMethod, "签名值", result);
                    // 原始签名没有内嵌证书集合，中间证书只能由外部选项提供。
                    VerifyCertificate(options.SignerCertificate, [], options, "签名者", result);
                }
                else if (parseError != null) throw parseError;
                else Add(result, "签名值", "", VerificationStatus.NotVerified, "原始签名缺少算法或签名者证书。");
            }
        }
        catch (NotSupportedException ex)
        {
            Add(result, "格式", "", VerificationStatus.NotVerified, ex.Message);
        }
        catch (SecurityUtilityException ex)
        {
            Add(result, "算法", "", VerificationStatus.NotVerified, ex.Message);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or System.IO.IOException
            or CmsException or CryptographicException or Org.BouncyCastle.Security.GeneralSecurityException)
        {
            Add(result, "格式", "", VerificationStatus.Invalid, $"签名或证书格式无效：{ex.Message}");
        }
        return result;
    }

    /// <summary>
    /// 按 ContentInfo 的首个 OID 探测 CMS，仅负责分流，不判断签名有效性。
    /// </summary>
    /// <param name="value">完整签名值文件的字节。</param>
    /// <returns>具有 SignedData 内容类型时为 true；不完整编码交给后续格式分支处理。</returns>
    private static bool IsCms(byte[] value)
    {
        try
        {
            // CMS 允许 BER 不定长编码，不能沿用 V4 解析器的严格 DER 规则。
            var sequence = new System.Formats.Asn1.AsnReader(value, System.Formats.Asn1.AsnEncodingRules.BER).ReadSequence();
            // 同为 SEQUENCE 的整数对和 V4 结构均不以 SignedData OID 开头。
            return sequence.PeekTag() == System.Formats.Asn1.Asn1Tag.ObjectIdentifier &&
                sequence.ReadObjectIdentifier() == CmsObjectIdentifiers.SignedData.Id;
        }
        catch (System.Formats.Asn1.AsnContentException) { return false; }
    }

    /// <summary>
    /// 计算 OFD 引用摘要，支持规范默认 MD5、SHA1 及行业常用 SHA256、SM3。
    /// </summary>
    /// <param name="algorithm">摘要算法名称或支持的 OID。</param>
    /// <param name="original">从当前位置读至末尾的原始内容流；调用方负责释放，不会在此关闭。</param>
    /// <returns>未经 Base64 编码的二进制摘要。</returns>
    /// <exception cref="NotSupportedException">摘要算法未支持。</exception>
    public static byte[] ComputeDigest(string algorithm, Stream original)
    {
        ArgumentNullException.ThrowIfNull(original);
        // 将 XML 中的算法名称和 OID 映射为同一摘要实现，未知标识不能降级为默认算法。
        string name = algorithm switch
        {
            "MD5" or "1.2.840.113549.2.5" => "MD5",
            "SHA1" or "SHA-1" or "1.3.14.3.2.26" => "SHA-1",
            "SHA256" or "SHA-256" or "2.16.840.1.101.3.4.2.1" => "SHA-256",
            "SM3" or "1.2.156.10197.1.401" => "SM3",
            _ => throw new NotSupportedException($"未验证：不支持摘要算法 {algorithm}。")
        };
        // 每次调用独立创建摘要状态，避免不同文件或并发调用共享计算状态。
        var digest = DigestUtilities.GetDigest(name);
        // 分块读取使额外内存占用保持固定，不把整个被引用文件再次复制到内存。
        byte[] buffer = new byte[8192];
        int read;
        while ((read = original.Read(buffer, 0, buffer.Length)) > 0)
            // 最后一块可能不足缓冲区长度，仅将实际读取的字节纳入摘要。
            digest.BlockUpdate(buffer, 0, read);
        byte[] output = new byte[digest.GetDigestSize()];
        // 完成摘要计算，返回值保持二进制形式，便于与解码后的 CheckValue 比较。
        digest.DoFinal(output, 0);
        return output;
    }

    /// <summary>
    /// 分别核验 V4 的两层签名、原文绑定、用章授权、证书及有效期。
    /// </summary>
    /// <param name="signature">保留待签 DER 原始字节的标准 V4 记录。</param>
    /// <param name="original">签名描述文件的原始字节。</param>
    /// <param name="options">外部信任材料及核验时间。</param>
    /// <param name="signatureMethod">签名描述声明的算法 OID，缺省时使用封装内算法。</param>
    /// <param name="result">累计各环节结果，任何失败或未验证项都会使整体不通过。</param>
    private static void VerifyV4(V4Signature signature, byte[] original, SignatureVerificationOptions options,
        string? signatureMethod, SignatureVerificationResult result)
    {
        // 同一签署操作的 XML 声明与二进制封装必须使用一致的算法标识。
        if (!string.IsNullOrEmpty(signatureMethod) && signatureMethod != signature.AlgorithmOid)
            Add(result, "算法", "文档签章", VerificationStatus.Invalid, "签名描述与签章值中的算法不一致。");
        // 制章签名只覆盖印章信息 DER，证明印章属性和章面没有被替换。
        VerifySignature(signature.Seal.SealInfoDer, signature.Seal.MakerSignature,
            signature.Seal.MakerCertificate, signature.Seal.MakerAlgorithmOid, "制章签名", result);
        // 文档签章值覆盖 TBS_Sign DER，绑定印章、签署时间及签名描述摘要。
        VerifySignature(signature.ToSignDer, signature.Signature, signature.Certificate,
            signature.AlgorithmOid, "文档签章值", result);
        // 原文摘要算法须与签名算法配套，不能根据摘要长度猜测。
        string digestAlgorithm = signature.AlgorithmOid switch
        {
            "1.2.156.10197.1.501" => "SM3",
            "1.2.840.113549.1.1.11" or "1.2.840.10045.4.3.2" => "SHA256",
            _ => throw new NotSupportedException($"未验证：签章算法 {signature.AlgorithmOid} 的摘要规则未支持。")
        };
        // 只读包装原文，确保计算使用的是调用方提供的原始字节而非重建 XML。
        using var originalStream = new MemoryStream(original, false);
        // 固定时间比较避免按首个差异字节提前结束；摘要不匹配单独报告。
        bool hashValid = CryptographicOperations.FixedTimeEquals(signature.DataHash, ComputeDigest(digestAlgorithm, originalStream));
        Add(result, "原文摘要", "签名描述", hashValid ? VerificationStatus.Valid : VerificationStatus.Invalid,
            hashValid ? "签名描述原始字节摘要匹配。" : "签名描述原始字节摘要不匹配。");

        // 印章授权列表可以保存完整证书，也可以只保存证书摘要。
        bool authorized = signature.Seal.Properties.Certificates.Any(authorization =>
        {
            // 完整证书条目按编码字节比较，不能仅比较主题名称或序列号。
            if (authorization.DigestType == null)
                return CryptographicOperations.FixedTimeEquals(authorization.Value, signature.Certificate);
            // 摘要条目必须按条目声明的算法计算，未知算法会终止为未验证。
            using var certificateStream = new MemoryStream(signature.Certificate, false);
            return CryptographicOperations.FixedTimeEquals(authorization.Value,
                ComputeDigest(authorization.DigestType, certificateStream));
        });
        Add(result, "用章授权", signature.Seal.SealId, authorized ? VerificationStatus.Valid : VerificationStatus.Invalid,
            authorized ? "签章者证书在印章授权列表中。" : "签章者证书不在印章授权列表中。");

        // 同时约束制作时间、声明的签署时间与当前核验时间，不仅检查印章截止日期。
        var properties = signature.Seal.Properties;
        bool sealValid = properties.Created <= signature.SigningTime &&
            properties.ValidFrom <= signature.SigningTime && signature.SigningTime <= properties.ValidUntil &&
            properties.ValidFrom <= options.VerificationTime && options.VerificationTime <= properties.ValidUntil &&
            signature.SigningTime <= options.VerificationTime;
        Add(result, "印章有效期", signature.Seal.SealId, sealValid ? VerificationStatus.Valid : VerificationStatus.Invalid,
            sealValid ? "签署时间及核验时间在印章有效期内。" : "印章有效期或声明的签署时间无效。");
        // 制章证书可信并不能推导签章证书可信，两者独立建链和检查吊销材料。
        VerifyCertificate(signature.Seal.MakerCertificate, [], options, "制章者", result);
        VerifyCertificate(signature.Certificate, [], options, "签章者", result);
        // 声明的签署时间还必须位于签章证书有效期内，但不因此获得可信时间证明。
        var signer = ReadCertificate(signature.Certificate);
        bool signingTimeValid = signer.IsValid(signature.SigningTime.UtcDateTime);
        Add(result, "签署时间", "签章者", signingTimeValid ? VerificationStatus.Valid : VerificationStatus.Invalid,
            signingTimeValid ? "声明的签署时间在证书有效期内。" : "声明的签署时间不在证书有效期内。");
        // 关键扩展包含必须理解的安全语义，未实现时不能忽略后宣告成功。
        if (signature.Extensions.Concat(signature.Seal.Extensions).Any(extension => extension.Critical))
            Add(result, "关键扩展", "V4", VerificationStatus.NotVerified, "存在尚未支持的关键扩展。");
        // 携带时间戳时必须验证时间戳本身，当前实现保留未验证状态。
        if (signature.TimeStamp != null)
            Add(result, "时间戳", "V4", VerificationStatus.NotVerified, "尚未支持签章时间戳验证。");
    }

    /// <summary>
    /// 验证 CMS 中的每个签名者，并确保实际核验内容与 OFD 签名描述一致。
    /// </summary>
    /// <param name="encoded">完整 CMS SignedData 编码，支持内嵌内容和分离内容。</param>
    /// <param name="original">作为验证依据的签名描述原始字节。</param>
    /// <param name="options">外部证书链及吊销验证材料。</param>
    /// <param name="result">接收每个签名者的签名值与信任诊断。</param>
    private static void VerifyCms(byte[] encoded, byte[] original, SignatureVerificationOptions options,
        SignatureVerificationResult result)
    {
        // 先保留封装自带的内容，防止使用内嵌的另一份文档替代实际 OFD 原文。
        var embedded = new CmsSignedData(encoded);
        if (embedded.SignedContent != null)
        {
            // 临时流仅用于取得内嵌内容字节，由当前作用域释放。
            using var content = new MemoryStream();
            // CMS 内容接口以流写出，取得其实际载荷后再与原文比较。
            embedded.SignedContent.Write(content);
            // 即使内嵌内容的签名正确，只要与当前签名描述不同仍应记为失败。
            if (!CryptographicOperations.FixedTimeEquals(content.ToArray(), original))
                Add(result, "原文摘要", "CMS", VerificationStatus.Invalid, "CMS 内嵌内容与签名描述原始字节不一致。");
        }
        // 显式绑定外部原文，分离式 CMS 也通过同一条验签路径处理。
        var cms = new CmsSignedData(new CmsProcessableByteArray(original), encoded);
        // 封装内证书只参与匹配和建链，不能直接加入可信根集合。
        var certificates = cms.GetCertificates();
        // 多签名者必须全部处理，不能只核验第一个便宣布整体验签成功。
        var signers = cms.GetSignerInfos().GetSigners();
        // 没有签名者的内容封装不具备任何可核验的数字签名。
        if (signers.Count == 0)
            throw new FormatException("CMS 中没有签名者。");
        foreach (SignerInformation signer in signers)
        {
            // 使用 CMS 的签名者标识定位证书，拒绝缺失或存在歧义的匹配。
            var matches = certificates.EnumerateMatches(signer.SignerID).ToList();
            if (matches.Count != 1)
                throw new FormatException("CMS 无法唯一定位签名者证书。");
            var certificate = matches[0];
            bool valid;
            // 此处只验证密码学关系；证书有效期与信任关系在下一步单独报告。
            try { valid = signer.Verify(certificate.GetPublicKey()); }
            // CMS 内容摘要或签名属性校验异常同样表示该签名值未通过。
            catch (CmsException) { valid = false; }
            Add(result, "签名值", certificate.SubjectDN.ToString(), valid ? VerificationStatus.Valid : VerificationStatus.Invalid,
                valid ? "CMS 签名值及内容摘要正确。" : "CMS 签名值或内容摘要无效。");
            // 允许使用封装内的中间证书补全链路，但信任锚仍来自外部策略。
            VerifyCertificate(certificate.GetEncoded(), certificates.EnumerateMatches(null).Select(c => c.GetEncoded()).ToList(),
                options, "签名者", result);
            // 未知签名属性可能携带额外安全语义，不作未经实现的成功承诺。
            if (signer.UnsignedAttributes != null && signer.UnsignedAttributes.Count > 0)
                Add(result, "未签名属性", "CMS", VerificationStatus.NotVerified, "尚未验证 CMS 时间戳或其他未签名属性。");
        }
    }

    /// <summary>
    /// 使用指定证书公钥验证一层原始签名，不在此推导证书是否可信。
    /// </summary>
    /// <param name="original">该层签名实际覆盖的原始字节。</param>
    /// <param name="signature">与签名算法匹配的签名值编码。</param>
    /// <param name="certificate">提供验签公钥的 DER 证书。</param>
    /// <param name="algorithm">支持的签名算法 OID。</param>
    /// <param name="stage">区分普通签名、制章签名和文档签章值的诊断名称。</param>
    /// <param name="result">接收密码学验证结果。</param>
    private static void VerifySignature(byte[] original, byte[] signature, byte[] certificate, string algorithm,
        string stage, SignatureVerificationResult result)
    {
        // 仅映射明确支持的算法，避免库的别名解析意外接受未约定的算法。
        string name = algorithm switch
        {
            "1.2.156.10197.1.501" => "SM3withSM2",
            "1.2.840.113549.1.1.11" => "SHA256withRSA",
            "1.2.840.10045.4.3.2" => "SHA256withECDSA",
            _ => throw new NotSupportedException($"未验证：不支持签名算法 {algorithm}。")
        };
        // 每层签名单独创建验签器，防止制章和文档签章的计算状态混用。
        var verifier = SignerUtilities.GetSigner(name);
        // 读取的是证书公钥，不需要私钥，也不修改外部信任配置。
        var cert = ReadCertificate(certificate);
        // false 表示验证模式；SM2 使用库的默认用户标识，不在这里猜测厂商自定义值。
        verifier.Init(false, cert.GetPublicKey());
        // 输入完整原文，由算法实现完成配套摘要，避免调用方预先摘要造成重复计算。
        verifier.BlockUpdate(original, 0, original.Length);
        // 对签名值进行最终验证后，仅记录当前环节的结果。
        bool valid = verifier.VerifySignature(signature);
        Add(result, stage, "", valid ? VerificationStatus.Valid : VerificationStatus.Invalid,
            valid ? "签名值正确。" : "签名值无效。");
    }

    /// <summary>
    /// 先独立验证证书有效期、用途及信任链，再使用 CRL 核验吊销状态。
    /// </summary>
    /// <param name="encoded">待核验证书的 DER 编码。</param>
    /// <param name="embedded">签名封装自带的候选证书，仅用于补全证书链。</param>
    /// <param name="options">外部信任根、中间证书、CRL 及核验时刻。</param>
    /// <param name="role">诊断中的证书角色，例如制章者或签章者。</param>
    /// <param name="result">分别保留信任失败和吊销状态未确认的原因。</param>
    private static void VerifyCertificate(byte[] encoded, IReadOnlyList<byte[]> embedded,
        SignatureVerificationOptions options, string role, SignatureVerificationResult result)
    {
        // 证书解析成功只说明格式可读，有效期、用途和信任仍需分别检查。
        var certificate = ReadCertificate(encoded);
        // 使用核验时间，而非未经时间戳证明的签署者声明时间。
        bool validTime = certificate.IsValid(options.VerificationTime.UtcDateTime);
        Add(result, "证书有效期", role, validTime ? VerificationStatus.Valid : VerificationStatus.Invalid,
            validTime ? "证书在核验时间有效。" : "证书已过期或尚未生效。");
        // KeyUsage 未出现时不施加该扩展的限制；出现时按位检查授权用途。
        bool[]? usage = certificate.GetKeyUsage();
        // 第 0 位为 digitalSignature，第 1 位为 nonRepudiation/contentCommitment。
        bool validUsage = usage == null || usage[0] || usage[1];
        Add(result, "证书用途", role, validUsage ? VerificationStatus.Valid : VerificationStatus.Invalid,
            validUsage ? "证书允许数字签名。" : "证书公钥用途不允许数字签名。");

        // 信任锚只来自调用方明确提供的根，或当前用户的系统根证书存储区。
        var roots = new HashSet<TrustAnchor>();
        if (options.TrustedRoots.Count > 0)
        {
            // 提供自定义根后仅采用该集合，避免系统根扩大调用方指定的信任范围。
            foreach (var root in options.TrustedRoots)
                roots.Add(new TrustAnchor(ReadCertificate(root), null));
        }
        else
        {
            // 以只读方式访问系统证书存储，不安装或修改任何证书。
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly);
            foreach (var root in store.Certificates)
            {
                // 转为纯托管证书后立即释放系统证书对象持有的本机资源。
                using (root) roots.Add(new TrustAnchor(ReadCertificate(root.RawData), null));
            }
        }
        // 无信任锚时不能尝试把签名文件中的自签证书提升为可信根。
        if (roots.Count == 0)
        {
            Add(result, "证书信任", role, VerificationStatus.Invalid, "没有可用的可信根证书。");
            return;
        }
        // 固定建链目标为当前角色的证书，避免从候选集合选中其他可建链证书。
        var selector = new X509CertStoreSelector { Certificate = certificate };
        var parameters = new PkixBuilderParameters(roots, selector)
        {
            // 在同一核验策略下检查路径中的证书有效期。
            Date = options.VerificationTime.UtcDateTime,
            // 第一遍只定位信任链问题；稍后第二遍强制开启吊销检查，并非跳过吊销验证。
            IsRevocationEnabled = false
        };
        // 候选集合允许包含中间证书和封装内证书，但不会因此赋予它们根信任。
        var candidates = options.IntermediateCertificates.Concat(embedded).Select(ReadCertificate)
            .Append(certificate).ToList();
        // 使用离线候选存储区建链，不主动下载缺失的中间证书。
        parameters.AddStoreCert(CollectionUtilities.CreateStore(candidates));
        try
        {
            // PKIX 同时检查路径签名、CA 约束等规则，成功才记录当前阶段通过。
            new PkixCertPathBuilder().Build(parameters);
            Add(result, "证书信任", role, VerificationStatus.Valid, "证书链连接至外部可信根。");
        }
        catch (PkixCertPathBuilderException ex)
        {
            Add(result, "证书信任", role, VerificationStatus.Invalid, $"证书链不受信任或无效：{ex.Message}");
            return;
        }
        // 信任链可构建后开启吊销验证，避免把缺少 CRL 误报告为不受信任。
        parameters.IsRevocationEnabled = true;
        // CRL 必须通过验证器的签名、时间及适用范围检查，不能仅按序列号查表。
        parameters.AddStoreCrl(CollectionUtilities.CreateStore(options.CertificateRevocationLists
            .Select(data => new X509CrlParser().ReadCrl(data)).ToList()));
        try
        {
            new PkixCertPathBuilder().Build(parameters);
            Add(result, "证书吊销", role, VerificationStatus.Valid, "CRL 验证通过，证书未吊销。");
        }
        catch (PkixCertPathBuilderException ex)
        {
            Add(result, "证书吊销", role, VerificationStatus.NotVerified, $"未能确认吊销状态（CRL 验证未通过）：{ex.Message}");
        }
    }

    /// <summary>
    /// 追加单项诊断，整体有效性由结果对象依据全部检查项计算。
    /// </summary>
    private static void Add(SignatureVerificationResult result, string stage, string target,
        VerificationStatus status, string message) => result.Checks.Add(new(stage, target, status, message));

    /// <summary>
    /// 读取 DER 证书，将空输入产生的空结果转换为明确的格式异常。
    /// </summary>
    /// <exception cref="FormatException">输入未提供可读取的证书。</exception>
    private static Org.BouncyCastle.X509.X509Certificate ReadCertificate(byte[] encoded) =>
        new X509CertificateParser().ReadCertificate(encoded) ?? throw new FormatException("签名证书为空。");
}
