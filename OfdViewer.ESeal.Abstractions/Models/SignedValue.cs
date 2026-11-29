using System.Numerics;

namespace OfdViewer.ESeal.Abstractions.Models
{
    /// <summary>
    /// 签名值的结构化内容。解析成功仅表示识别了编码结构。
    /// </summary>
    public abstract record SignedValue;

    /// <summary>
    /// 以 DER 整数对编码的签名值。
    /// </summary>
    /// <param name="R">签名的第一个整数分量 r。</param>
    /// <param name="S">签名的第二个整数分量 s。</param>
    public sealed record IntegerPairSignature(BigInteger R, BigInteger S) : SignedValue;

    /// <summary>
    /// GB/T 38540—2020 V4 电子签章记录，描述签章者使用电子印章签署文档的这次操作。
    /// </summary>
    /// <param name="ToSignDer">本次待签章数据的原始 DER 编码，供核验文档签章值时使用。</param>
    /// <param name="Seal">本次签署使用的电子印章。</param>
    /// <param name="SigningTime">签章记录中声明的签署时间。</param>
    /// <param name="DataHash">签章记录中保存的原文摘要。</param>
    /// <param name="PropertyInfo">原文属性，在 OFD 中可指向签名描述文件。</param>
    /// <param name="Extensions">待签章数据中的扩展项。</param>
    /// <param name="Certificate">本次签章所用的签章者证书原始字节。</param>
    /// <param name="AlgorithmOid">本次签章所用签名算法的对象标识符。</param>
    /// <param name="Signature">签章者对待签章数据生成的数字签名值。</param>
    /// <param name="TimeStamp">可选时间戳的原始字节，缺省时为 <see langword="null"/>。</param>
    public sealed record V4Signature(
        byte[] ToSignDer, ElectronicSealV4 Seal, DateTimeOffset SigningTime,
        byte[] DataHash, string PropertyInfo, IReadOnlyList<SealExtension> Extensions,
        byte[] Certificate, string AlgorithmOid, byte[] Signature, byte[]? TimeStamp) : SignedValue;

    /// <summary>
    /// V4 电子印章，包含制章者签署的印章信息及对应的制章签名。
    /// </summary>
    /// <param name="SealInfoDer">印章信息的原始 DER 编码，供核验制章签名时使用。</param>
    /// <param name="VendorId">印章头中的厂商标识。</param>
    /// <param name="SealId">电子印章标识。</param>
    /// <param name="Properties">印章属性，包括授权证书信息和有效期。</param>
    /// <param name="Picture">印章的可视章面。</param>
    /// <param name="Extensions">印章信息中的扩展项。</param>
    /// <param name="MakerCertificate">制章者证书的原始字节。</param>
    /// <param name="MakerAlgorithmOid">制章签名算法的对象标识符。</param>
    /// <param name="MakerSignature">制章者对印章信息生成的数字签名值。</param>
    public sealed record ElectronicSealV4(
        byte[] SealInfoDer, string VendorId, string SealId, SealProperties Properties,
        SealPicture Picture, IReadOnlyList<SealExtension> Extensions,
        byte[] MakerCertificate, string MakerAlgorithmOid, byte[] MakerSignature);

    /// <summary>
    /// 电子印章的基本属性、用章授权信息和有效期。
    /// </summary>
    /// <param name="Type">印章类型代码。</param>
    /// <param name="Name">印章名称。</param>
    /// <param name="CertificateListType">授权列表类型，1 表示完整证书，2 表示证书摘要。</param>
    /// <param name="Certificates">获准使用该印章的签章者证书或其摘要。</param>
    /// <param name="Created">印章制作时间。</param>
    /// <param name="ValidFrom">印章有效期的起始时间。</param>
    /// <param name="ValidUntil">印章有效期的截止时间。</param>
    public sealed record SealProperties(
        int Type, string Name, int CertificateListType, IReadOnlyList<AuthorizedCertificate> Certificates,
        DateTimeOffset Created, DateTimeOffset ValidFrom, DateTimeOffset ValidUntil);

    /// <summary>
    /// 用章授权列表中的一条证书记录。
    /// </summary>
    /// <param name="DigestType">证书摘要类型，存储完整证书时为 <see langword="null"/>。</param>
    /// <param name="Value">证书原始字节或按指定摘要类型计算出的摘要。</param>
    public sealed record AuthorizedCertificate(string? DigestType, byte[] Value);

    /// <summary>
    /// 印章章面的格式、原始内容和物理尺寸。
    /// </summary>
    /// <param name="Type">章面格式标识，例如 ofd 或 png。</param>
    /// <param name="Data">按章面格式编码的原始字节。</param>
    /// <param name="WidthMm">章面显示宽度，单位为毫米。</param>
    /// <param name="HeightMm">章面显示高度，单位为毫米。</param>
    public sealed record SealPicture(string Type, byte[] Data, int WidthMm, int HeightMm);

    /// <summary>
    /// 电子印章信息或待签章数据中的扩展项。
    /// </summary>
    /// <param name="Oid">标识扩展类型的对象标识符。</param>
    /// <param name="Critical">是否为关键扩展。</param>
    /// <param name="Value">扩展值的原始字节，具体含义由扩展类型定义。</param>
    public sealed record SealExtension(string Oid, bool Critical, byte[] Value);

}
