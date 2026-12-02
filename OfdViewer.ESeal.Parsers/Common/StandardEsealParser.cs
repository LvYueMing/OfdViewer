using OfdViewer.ESeal.Abstractions.Interfaces;
using OfdViewer.ESeal.Abstractions.Models;
using OfdViewer.ESeal.Parsers.Base;
using Org.BouncyCastle.X509;

namespace OfdViewer.ESeal.Parsers.Common;

/// <summary>
/// 通过现有电子签章接口读取和验证标准 V4 签章记录。
/// </summary>
public sealed class StandardEsealParser : BaseEsealParser
{
    private readonly SignatureVerificationOptions options;

    /// <summary>
    /// 创建解析器；缺省使用系统信任根，吊销验证所需 CRL 由调用方提供。
    /// </summary>
    /// <param name="options">当前解析器使用的信任材料，不接管调用方的文件或流。</param>
    public StandardEsealParser(SignatureVerificationOptions? options = null) =>
        this.options = options ?? new SignatureVerificationOptions();

    /// <summary>
    /// 解析器名称。
    /// </summary>
    public override string ParserName => "StandardV4";

    /// <summary>
    /// 支持的签章值文件扩展名，实际识别以 DER 结构为准。
    /// </summary>
    public override IEnumerable<string> SupportedFormats => [".dat", ".der"];

    /// <summary>
    /// 无副作用地识别完整 V4 记录，不把识别成功视为验签成功。
    /// </summary>
    /// <param name="sealData">完整 SignedValue 文件内容。</param>
    /// <returns>标准解析器能完整读取 V4 记录时为 true。</returns>
    public override bool CanParse(byte[] sealData)
    {
        ThrowIfDisposed();
        try { return DerSignedValueParser.Parse(sealData) is V4Signature; }
        catch (Exception ex) when (ex is FormatException or NotSupportedException) { return false; }
    }

    /// <summary>
    /// 读取印章基本信息及原始章面，不将毫米尺寸写入像素字段。
    /// </summary>
    protected override Task<IEsealInfo> LoadSealInfoInternalAsync(byte[] sealData)
    {
        var seal = Read(sealData).Seal;
        return Task.FromResult<IEsealInfo>(new SealInfo
        {
            SealId = seal.SealId, SealName = seal.Properties.Name, SealType = seal.Properties.Type.ToString(),
            ValidFrom = seal.Properties.ValidFrom.UtcDateTime, ValidTo = seal.Properties.ValidUntil.UtcDateTime,
            ImageData = seal.Picture.Data, ImageFormat = seal.Picture.Type, CreateTime = seal.Properties.Created.UtcDateTime
        });
    }

    /// <summary>
    /// sealData 为完整 V4 SignedValue，signedData 为签名描述文件的原始字节。
    /// 缺少原文时返回未验证；包内引用摘要由 OFDDocument.VerifySignatures 负责。
    /// </summary>
    /// <param name="sealData">完整 V4 签章值编码，包含印章与文档签章信息。</param>
    /// <param name="signedData">被签署的签名描述原始字节，不能传入预先计算的摘要。</param>
    /// <returns>兼容既有接口的结果；各环节诊断保存在 ExtendedResults 的 Checks 项。</returns>
    protected override Task<IEsealValidationResult> ValidateSealInternalAsync(byte[] sealData, byte[] signedData)
    {
        // 只有签章封装无法核对其与当前文档的绑定，缺少原文必须停止并报告未验证。
        if (signedData == null)
            return Task.FromResult<IEsealValidationResult>(ValidationResult.Failure(
                ValidationStatusCodes.DataIntegrityFailure, "未验证：缺少签名描述文件的原始字节。"));
        // 与包级验签共用密码学实现，避免接口入口之间产生不同的安全判定。
        var verification = SignedValueVerifier.Verify(sealData, signedData, options);
        // 将细粒度结果映射到既有状态码；信任失败单列，能力缺失保留未验证语义。
        var result = verification.IsValid ? ValidationResult.Success() : ValidationResult.Failure(
            verification.Checks.Any(c => c.Stage == "证书信任" && c.Status == VerificationStatus.Invalid)
                ? ValidationStatusCodes.CertificateChainInvalid
                : verification.Checks.Any(c => c.Status == VerificationStatus.NotVerified)
                    ? ValidationStatusCodes.UnsupportedAlgorithm : ValidationStatusCodes.DataIntegrityFailure,
            verification.Checks.Any(c => c.Status == VerificationStatus.NotVerified) ? "未验证：部分必要环节未完成。" : "签章验证失败。");
        // 先要求至少存在一项再使用 All，避免空集合被误判为已经验证证书链。
        result.CertificateChainValid = verification.Checks.Any(c => c.Stage == "证书信任") &&
            verification.Checks.Where(c => c.Stage == "证书信任").All(c => c.Status == VerificationStatus.Valid);
        // 制章者和签章者的吊销检查均须通过，缺少任意一方材料都不能置为 true。
        result.CertificateNotRevoked = verification.Checks.Any(c => c.Stage == "证书吊销") &&
            verification.Checks.Where(c => c.Stage == "证书吊销").All(c => c.Status == VerificationStatus.Valid);
        // 传统调用方通过错误列表查看失败环节，保留角色与具体原因便于定位。
        result.Errors.AddRange(verification.Checks.Where(c => c.Status != VerificationStatus.Valid)
            .Select(c => $"{c.Stage}（{c.Target}）：{c.Message}"));
        // 保留完整的类型化诊断，供新调用方区分已通过、无效和未验证。
        result.ExtendedResults["Checks"] = verification.Checks;
        // 验签没有真实异步 I/O，直接返回已完成任务，不为接口形式引入后台线程。
        return Task.FromResult<IEsealValidationResult>(result);
    }

    /// <summary>
    /// 返回光栅章面；OFD 等章面应交给对应文档渲染器处理。
    /// </summary>
    protected override Task<byte[]> ExtractImageDataInternalAsync(byte[] sealData)
    {
        var picture = Read(sealData).Seal.Picture;
        if (picture.Type.Equals("ofd", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("OFD 章面须通过 OFD 渲染器绘制。");
        return Task.FromResult(picture.Data);
    }

    /// <summary>
    /// 读取签章者证书中的身份信息。
    /// </summary>
    protected override Task<SignerInfo> GetSignerInfoInternalAsync(byte[] sealData)
    {
        var certificate = new X509CertificateParser().ReadCertificate(Read(sealData).Certificate);
        return Task.FromResult(new SignerInfo
        {
            Name = certificate.SubjectDN.ToString(), CertSerialNumber = certificate.SerialNumber.ToString(),
            CertIssuer = certificate.IssuerDN.ToString()
        });
    }

    /// <summary>
    /// 返回标准结构及有效期信息。
    /// </summary>
    protected override Task<EsealMetadata> GetMetadataInternalAsync(byte[] sealData)
    {
        var seal = Read(sealData).Seal;
        var metadata = new EsealMetadata
        {
            SealId = seal.SealId, Version = "4", SealType = seal.Properties.Type.ToString(),
            SealName = seal.Properties.Name, ImageType = seal.Picture.Type,
            CreateTime = seal.Properties.Created.UtcDateTime, ValidFrom = seal.Properties.ValidFrom.UtcDateTime,
            ValidTo = seal.Properties.ValidUntil.UtcDateTime
        };
        return Task.FromResult(metadata);
    }

    /// <summary>
    /// 读取签章者证书基本属性。
    /// </summary>
    protected override Task<CertificateInfo> GetCertificateInfoInternalAsync(byte[] sealData)
    {
        var certificate = new X509CertificateParser().ReadCertificate(Read(sealData).Certificate);
        return Task.FromResult(new CertificateInfo
        {
            SerialNumber = certificate.SerialNumber.ToString(), Subject = certificate.SubjectDN.ToString(),
            Issuer = certificate.IssuerDN.ToString(), ValidFrom = certificate.NotBefore, ValidTo = certificate.NotAfter
        });
    }

    /// <summary>
    /// 章面受制章签名保护；不存在独立的图片哈希字段。
    /// </summary>
    protected override Task<bool> VerifyImageHashInternalAsync(byte[] sealData) =>
        throw new NotSupportedException("V4 章面完整性通过制章签名核验，请调用 ValidateAsync。");

    /// <summary>
    /// 复用标准 DER 解析器，并拒绝把整数对等其他格式作为 V4 印章读取。
    /// </summary>
    /// <param name="sealData">完整 V4 签章值原始字节。</param>
    /// <returns>包含原始待签字段的 V4 模型，不代表验签通过。</returns>
    /// <exception cref="NotSupportedException">记录格式或版本不属于已支持的 V4。</exception>
    /// <exception cref="FormatException">DER 结构损坏或必要字段无效。</exception>
    private static V4Signature Read(byte[] sealData) => DerSignedValueParser.Parse(sealData) as V4Signature
        ?? throw new NotSupportedException("仅支持标准 V4 签章记录。");
}
