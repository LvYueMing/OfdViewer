using OfdViewer.ESeal.Abstractions.Models;
using System.Formats.Asn1;

namespace OfdViewer.ESeal.Parsers.Common;

/// <summary>
/// 解析 OFD 签名描述所引用的 DER 编码签名值，支持整数对签名和 V4 电子签章。
/// </summary>
/// <remarks>
/// DER 是 ASN.1 数据的一种二进制编码规则。解析器按字段的标签、长度和嵌套层次读取数据，
/// 在每个已知序列结束时检查剩余内容。解析结果描述文件中记录的字段，签名有效性由验签流程判定。
/// </remarks>
internal static class DerSignedValueParser
{
    /// <summary>
    /// 上下文专用的显式标签 [0]，在待签章数据中包裹扩展列表，在外层签章记录中包裹时间戳。
    /// </summary>
    private static readonly Asn1Tag ExplicitZero = new(TagClass.ContextSpecific, 0, true);

    /// <summary>
    /// 根据最外层序列的首个字段识别签名结构，并完整读取一条签名记录。
    /// </summary>
    /// <param name="data">当前签名描述引用的签名值文件的完整原始字节。</param>
    /// <returns>
    /// 首字段为整数时，读取两个正整数 r、s，返回 <see cref="IntegerPairSignature"/>。
    /// 首字段为待签章序列且版本为 4 时，返回 <see cref="V4Signature"/>。
    /// </returns>
    /// <remarks>
    /// V4 的内层待签章数据包含电子印章、签署时间、原文摘要、原文属性和可选扩展；
    /// 外层另存签章者证书、算法标识、签名值和可选时间戳。
    /// 结果保留待签章序列的完整 DER 编码（含标签和长度），供后续按签署时的字节核验。
    /// </remarks>
    /// <exception cref="FormatException">输入为空、DER 编码损坏、字段值无效或已知结构中有多余数据。</exception>
    /// <exception cref="NotSupportedException">未知格式或尚未支持的签章版本。</exception>
    public static SignedValue Parse(ReadOnlyMemory<byte> data)
    {
        if (data.IsEmpty)
            throw new FormatException("签名值为空。");
        // DER 序列的起始标签为 0x30
        if (data.Span[0] != 0x30)
            throw new NotSupportedException("无法识别签名值格式。");

        try
        {
            // 创建 ASN.1 读取器，按 DER 编码规则解释输入字节。
            var reader = new AsnReader(data, AsnEncodingRules.DER);
            // 读取最外层 SEQUENCE，用 record 读取该序列内部的字段。
            var record = reader.ReadSequence();
            // 检查最外层序列之后是否还有字节，有则抛出异常。
            // reader.ReadSequence()后，合法输入则reader.HasData 会变成 false。这里的“空”是指 reader 已经读到末尾，原始字节仍然存在
            reader.ThrowIfNotEmpty();

            // 查看序列内第一个字段的标签，读取位置保持不变。
            var tag = record.PeekTag();
            // 首字段是 INTEGER 时，按整数对签名读取。
            if (tag == Asn1Tag.Integer)
            {
                // 读取第一个整数分量 r。
                var r = record.ReadInteger();
                // 读取第二个整数分量 s。
                var s = record.ReadInteger();
                // 检查整数对是否已读完，出现第三个字段就报错。
                record.ThrowIfNotEmpty();
                // Sign 表示整数的符号，检查 r 或 s 是否为零或负数。
                if (r.Sign <= 0 || s.Sign <= 0)
                    // 有非正分量时，将这条签名报告为格式错误。
                    throw new FormatException("签名整数必须为正数。");
                // 用 r 和 s 构造整数对签名并返回，结束本次解析。
                return new IntegerPairSignature(r, s);
            }

            // 进入电子签章分支时，首字段应是待签章数据序列。
            if (tag != Asn1Tag.Sequence)
                // 首字段类型无法识别，通知上层尝试其他解析器。
                throw new NotSupportedException("未知的签名记录结构。");

            // 取得待签章序列的完整原始编码（含标签和长度），保留读取位置。
            var encoded = record.PeekEncodedValue();
            // 读取同一序列，用 toSign 读取其内部字段；record 移至下一个外层字段。
            var toSign = record.ReadSequence();
            // 查看待签章数据的首字段是否为表示版本号的 INTEGER。
            if (toSign.PeekTag() != Asn1Tag.Integer)
                // 首字段类型不符，通知上层该待签章结构尚未支持。
                throw new NotSupportedException("未知的待签章数据结构。");
            // 读取版本号并转换为 32 位整数。
            var version = ReadInt32(toSign);
            // 检查版本号是否为当前支持的 V4。
            if (version != 4)
                // 将不支持的版本号写入异常，供上层分派或报告。
                throw new NotSupportedException($"尚未支持的签章版本 {version}。");

            // 读取内嵌的电子印章序列，解析章面、属性及制章签名等信息。
            var seal = ReadSeal(toSign.ReadSequence());
            // 从 GeneralizedTime 字段读取本次签署时间。
            var time = toSign.ReadGeneralizedTime();
            // 从 BIT STRING 字段取出签章记录中保存的原文摘要字节。
            var hash = ReadBits(toSign);
            // 从 IA5String 字段读取原文属性，例如签名描述文件的包内路径。
            var property = ReadIA5(toSign);
            // 默认使用空列表，表示待签章数据没有扩展项。
            IReadOnlyList<SealExtension> extensions = [];
            // 若待签章序列还有内容，按可选扩展字段读取。
            if (toSign.HasData)
            {
                // 进入上下文标签 [0] 的显式包装层。
                var wrapper = toSign.ReadSequence(ExplicitZero);
                // 从包装层中取出扩展列表序列，逐项解析。
                extensions = ReadExtensions(wrapper.ReadSequence());
                // 检查包装层内是否还含有扩展列表之外的字段。
                wrapper.ThrowIfNotEmpty();
            }
            // 确认待签章序列的所有字段都已读完。
            toSign.ThrowIfNotEmpty();
            // 回到外层签章记录，从 OCTET STRING 中读取签章者的证书字节。
            var certificate = record.ReadOctetString();
            // 读取本次签章所用签名算法的对象标识符（OID）。
            var algorithm = record.ReadObjectIdentifier();
            // 从 BIT STRING 中读取签章者生成的数字签名值。
            var signature = ReadBits(record);
            // 时间戳是可选字段，缺省时用 null 表示。
            byte[]? stamp = null;
            // 若外层签章记录还有字段，按可选时间戳读取。
            if (record.HasData)
            {
                // 进入时间戳字段的 [0] 显式包装层。
                var wrapper = record.ReadSequence(ExplicitZero);
                // 从包装层内的 BIT STRING 中取出时间戳字节。
                stamp = ReadBits(wrapper);
                // 确认包装层中只有一个时间戳字段。
                wrapper.ThrowIfNotEmpty();
            }
            // 确认整条签章记录已读完，拒绝多余字段。
            record.ThrowIfNotEmpty();
            // 复制待签章数据的完整 DER 编码，并与内层解析结果一起传入构造函数。
            return new V4Signature(encoded.ToArray(), seal, time, hash, property, extensions,
                // 传入外层的签章者证书、算法、签名值和可选时间戳，返回完整 V4 记录。
                certificate, algorithm, signature, stamp);
        }
        catch (AsnContentException ex)
        {
            throw new FormatException("签名值中的 DER 字段、长度或边界无效。", ex);
        }
    }

    /// <summary>
    /// 读取 V4 待签章数据中内嵌的电子印章及制章者的签名信息。
    /// </summary>
    /// <param name="seal">电子印章序列的内容读取器，当前位置应为印章信息序列的起始处。</param>
    /// <returns>包含印章信息原始 DER、厂商与印章标识、属性、章面、扩展及制章签名信息的电子印章。</returns>
    /// <remarks>
    /// 印章头须包含标识 ES 和版本 4。章面按其声明的类型保留原始字节，显示宽高以毫米计。
    /// 制章者证书、算法和签名值位于印章信息序列之后，制章签名覆盖的印章信息编码单独保存。
    /// </remarks>
    /// <exception cref="FormatException">印章头、属性、章面数据或尺寸等字段值无效。</exception>
    /// <exception cref="AsnContentException">字段的 DER 编码或序列边界无效，由解析入口转换为格式异常。</exception>
    private static ElectronicSealV4 ReadSeal(AsnReader seal)
    {
        // 先取得印章信息序列的完整 DER 编码（含标签和长度），seal 的读取位置保持不变。
        var encoded = seal.PeekEncodedValue();
        // 用 info 读取印章信息的内部字段；外层 seal 越过整个序列，停在制章者证书之前。
        var info = seal.ReadSequence();
        // 用 header 读取印章头的内部字段；info 移到印章标识之前。
        var header = info.ReadSequence();
        // 先读取固定标识并与 ES 比较；标识匹配时，再读取版本号并检查是否为 4。
        if (ReadIA5(header) != "ES" || header.ReadInteger() != 4)
            // 固定标识或版本号不符合 V4 印章头的要求，终止解析。
            throw new FormatException("V4 签章中的电子印章头无效。");
        // 从印章头读取厂商标识，例如 GOMAIN。
        var vendor = ReadIA5(header);
        // 固定标识、版本号和厂商标识已读完，检查印章头是否还有多余字段。
        header.ThrowIfNotEmpty();
        // 回到印章信息序列，读取这枚电子印章自身的标识。
        var sealId = ReadIA5(info);
        // 读取属性序列，解析印章名称、用章授权列表和有效期等字段。
        var properties = ReadProperties(info.ReadSequence());
        // 取出章面序列，用 picture 读取其格式、数据和尺寸。
        var picture = info.ReadSequence();
        // 先读取章面格式标识和原始字节，作为 SealPicture 的前两个参数。
        var image = new SealPicture(ReadIA5(picture), picture.ReadOctetString(),
            // 再依次读取显示宽度和高度，单位均为毫米。
            ReadInt32(picture), ReadInt32(picture));
        // 章面的四个字段已读完，检查其序列内是否还有多余数据。
        picture.ThrowIfNotEmpty();
        // 检查宽高是否为正数，以及章面数据是否至少有一个字节。
        if (image.WidthMm <= 0 || image.HeightMm <= 0 || image.Data.Length == 0)
            // 任一尺寸无效或数据为空时，报告章面格式错误。
            throw new FormatException("电子印章章面为空或尺寸无效。");
        // 印章信息还有内容时，按可选扩展序列读取；否则使用空列表。
        IReadOnlyList<SealExtension> extensions = info.HasData ? ReadExtensions(info.ReadSequence()) : [];
        // 检查印章信息序列是否已读完，防止遗漏扩展之后的额外字段。
        info.ThrowIfNotEmpty();
        // 复制制章签名所覆盖的印章信息原始编码，并传入已解析的标识、属性和章面。
        var result = new ElectronicSealV4(encoded.ToArray(), vendor, sealId, properties, image,
            // 传入扩展列表，再从外层 seal 依次读取制章者证书、签名算法 OID 和制章签名值。
            extensions, seal.ReadOctetString(), seal.ReadObjectIdentifier(), ReadBits(seal));
        // 检查整个电子印章序列是否已读完，制章签名值之后应无剩余字段。
        seal.ThrowIfNotEmpty();
        // 返回包含印章信息和制章签名信息的 V4 电子印章对象。
        return result;
    }

    /// <summary>
    /// 读取印章类型、名称、用章授权列表、制作时间和有效期。
    /// </summary>
    /// <param name="properties">印章属性序列的内容读取器，当前位置应为印章类型。</param>
    /// <returns>印章属性及按原顺序保存的授权记录。列表类型 1 保存完整证书字节，类型 2 保存摘要类型和摘要值。</returns>
    /// <exception cref="FormatException">授权列表类型未知，或整数值超出支持范围。</exception>
    /// <exception cref="AsnContentException">属性、授权记录或时间字段的编码与预期结构不符。</exception>
    private static SealProperties ReadProperties(AsnReader properties)
    {
        // 读取印章类型代码，对应印章属性序列的第一个 INTEGER 字段。
        var type = ReadInt32(properties);
        // 按 UTF8String 读取印章名称。
        var name = properties.ReadCharacterString(UniversalTagNumber.UTF8String);
        // 读取授权列表类型，它决定列表中每条记录的编码结构。
        var listType = ReadInt32(properties);
        // 类型 1 表示完整证书，类型 2 表示证书摘要；检查该值是否在两者之外。
        if (listType is not (1 or 2))
            // 未知类型无法确定后续条目的结构，报告格式错误。
            throw new FormatException("电子印章授权证书列表类型无效。");
        // 用 list 读取授权列表内部的条目；properties 越过整个列表，停在制作时间字段之前。
        var list = properties.ReadSequence();
        // 创建结果集合，按文件中的顺序保存各条用章授权记录。
        var certificates = new List<AuthorizedCertificate>();
        // 只要授权列表内还有未读字段，就继续读取下一条记录。
        while (list.HasData)
        {
            // 类型 1 的每个条目都是包含完整证书的 OCTET STRING。
            if (listType == 1)
                // 将证书原始字节加入列表；第一个参数 null 表示该条目没有摘要类型。
                certificates.Add(new(null, list.ReadOctetString()));
            // 类型 2 的每个条目都是由摘要类型和摘要值组成的序列。
            else
            {
                // 用 digest 读取当前摘要条目，list 同时移到该条目之后。
                var digest = list.ReadSequence();
                // 先按 PrintableString 读取摘要类型，作为授权记录的第一个参数。
                certificates.Add(new(digest.ReadCharacterString(UniversalTagNumber.PrintableString),
                    // 再读取摘要值的原始字节，完成这条授权记录并加入列表。
                    digest.ReadOctetString()));
                // 检查当前摘要条目是否已读完，拒绝类型和摘要值之后的多余字段。
                digest.ThrowIfNotEmpty();
            }
        }
        // 回到印章属性序列，读取第一个 GeneralizedTime 字段作为印章制作时间。
        var result = new SealProperties(type, name, listType, certificates, properties.ReadGeneralizedTime(),
            // 依次读取有效期起始时间和截止时间，完成印章属性对象的构造。
            properties.ReadGeneralizedTime(), properties.ReadGeneralizedTime());
        // 检查整个属性序列是否已读完，有效期之后应无剩余字段。
        properties.ThrowIfNotEmpty();
        // 返回包含印章基本属性、授权记录和有效期的结果。
        return result;
    }

    /// <summary>
    /// 逐项读取电子印章或待签章数据中的扩展。
    /// </summary>
    /// <param name="list">扩展列表序列的内容读取器。调用方负责读取列表外层的可选显式标签。</param>
    /// <returns>按原顺序排列的扩展项，每项包含对象标识符、关键标志和原始扩展值。关键标志缺省时取 false。</returns>
    /// <exception cref="AsnContentException">扩展项字段缺失、类型错误、编码损坏或存在多余字段。</exception>
    private static List<SealExtension> ReadExtensions(AsnReader list)
    {
        var extensions = new List<SealExtension>();
        while (list.HasData)
        {
            var item = list.ReadSequence();
            var oid = item.ReadObjectIdentifier();
            bool critical = item.PeekTag() == Asn1Tag.Boolean && item.ReadBoolean();
            extensions.Add(new(oid, critical, item.ReadOctetString()));
            item.ThrowIfNotEmpty();
        }
        return extensions;
    }

    /// <summary>
    /// 读取一个 IA5String 字段，用于印章标识、章面类型或原文属性等 ASCII 文本。
    /// </summary>
    /// <param name="reader">定位到该字符串字段的读取器。</param>
    /// <returns>解码后的文本，读取器随即指向下一字段。</returns>
    /// <exception cref="AsnContentException">字段缺失，或其标签、长度或字符编码无效。</exception>
    private static string ReadIA5(AsnReader reader) => reader.ReadCharacterString(UniversalTagNumber.IA5String);

    /// <summary>
    /// 读取一个可用 32 位有符号整数表示的 ASN.1 INTEGER 字段。
    /// </summary>
    /// <param name="reader">定位到版本、类型或章面尺寸等整数字段的读取器。</param>
    /// <returns>字段的整数值，具体取值约束由调用方按字段用途检查。</returns>
    /// <exception cref="FormatException">整数值超出 <see cref="int"/> 的表示范围。</exception>
    /// <exception cref="AsnContentException">字段缺失，或整数标签、长度或编码无效。</exception>
    private static int ReadInt32(AsnReader reader) => reader.TryReadInt32(out var value)
        ? value : throw new FormatException("电子印章整数字段超出范围。");

    /// <summary>
    /// 读取以 BIT STRING 保存的摘要、签名值或时间戳，并检查其内容是否按字节对齐。
    /// </summary>
    /// <param name="reader">定位到 BIT STRING 字段的读取器。</param>
    /// <returns>字段的有效载荷字节，已去除 DER 标签、长度和未使用位计数。</returns>
    /// <exception cref="FormatException">有效载荷为空，或末字节含有未使用位。</exception>
    /// <exception cref="AsnContentException">字段缺失，或 BIT STRING 的标签、长度或编码无效。</exception>
    private static byte[] ReadBits(AsnReader reader)
    {
        var bytes = reader.ReadBitString(out int unused);
        if (unused != 0 || bytes.Length == 0)
            throw new FormatException("签名值或摘要应为非空的完整字节。");
        return bytes;
    }
}
