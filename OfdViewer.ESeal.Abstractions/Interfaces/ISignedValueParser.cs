using OfdViewer.ESeal.Abstractions.Models;

namespace OfdViewer.ESeal.Abstractions.Interfaces;

/// <summary>
/// 解析特定签章版本或厂商封装的签名值。
/// </summary>
public interface ISignedValueParser
{
    /// <summary>
    /// 识别并解析原始签名值。格式不匹配时返回空，供后续解析器继续识别。
    /// </summary>
    /// <param name="data">签名描述引用的完整签名值。</param>
    /// <exception cref="FormatException">已识别格式，但数据损坏。</exception>
    SignedValue? TryParse(ReadOnlyMemory<byte> data);
}
