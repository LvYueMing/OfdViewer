namespace OfdViewer.ESeal.Abstractions.Models;

/// <summary>
/// 单项核验状态；未验证不能视为有效。
/// </summary>
public enum VerificationStatus
{
    /// <summary>
    /// 已完成验证且通过。
    /// </summary>
    Valid,
    /// <summary>
    /// 已发现数据或信任错误。
    /// </summary>
    Invalid,
    /// <summary>
    /// 缺少材料或暂不支持，未能完成验证。
    /// </summary>
    NotVerified
}

/// <summary>
/// 带来源路径或核验环节的诊断。
/// </summary>
/// <param name="Stage">核验环节。</param>
/// <param name="Target">包内路径或证书角色。</param>
/// <param name="Status">核验状态。</param>
/// <param name="Message">结果原因。</param>
public sealed record VerificationCheck(string Stage, string Target, VerificationStatus Status, string Message);

/// <summary>
/// 普通签名和电子签章共用的核验结果。
/// </summary>
public sealed class SignatureVerificationResult
{
    /// <summary>
    /// 签名描述文件的包内路径；独立验签时为空。
    /// </summary>
    public string SignaturePath { get; set; } = string.Empty;

    /// <summary>
    /// 按核验环节排列的诊断，不将证书不受信任等同于签名值错误。
    /// </summary>
    public List<VerificationCheck> Checks { get; } = [];

    /// <summary>
    /// 仅当所有必要环节均已验证通过时为 true。
    /// </summary>
    public bool IsValid => Checks.Count > 0 && Checks.All(check => check.Status == VerificationStatus.Valid);
}

/// <summary>
/// 验签使用的外部信任材料。数组均为 DER 编码，不接管调用方资源。
/// </summary>
public sealed class SignatureVerificationOptions
{
    // 只有显式指定核验时间才固定该值；复用默认选项时仍应按调用时的当前时间核验。
    private DateTimeOffset? verificationTime;

    /// <summary>
    /// 仅含原始签名值时由调用方提供的签名者证书；CMS 和 V4 使用内嵌证书。
    /// </summary>
    public byte[]? SignerCertificate { get; init; }

    /// <summary>
    /// 显式信任的根证书；为空时使用操作系统信任根，绝不信任签名内自带的根。
    /// </summary>
    public IReadOnlyList<byte[]> TrustedRoots { get; init; } = [];

    /// <summary>
    /// 构建证书链所用的中间证书，不作为信任根。
    /// </summary>
    public IReadOnlyList<byte[]> IntermediateCertificates { get; init; } = [];

    /// <summary>
    /// 离线吊销验证材料；缺少有效 CRL 时报告未验证，不自动访问网络。
    /// </summary>
    public IReadOnlyList<byte[]> CertificateRevocationLists { get; init; } = [];

    /// <summary>
    /// 证书和印章有效期的核验时刻，默认使用当前 UTC 时间。声明的签署时间不作为可信时间。
    /// </summary>
    public DateTimeOffset VerificationTime
    {
        // 不能在构造时缓存默认时间，否则长生命周期解析器会持续使用过期的核验时刻。
        get => verificationTime ?? DateTimeOffset.UtcNow;
        init => verificationTime = value;
    }
}
