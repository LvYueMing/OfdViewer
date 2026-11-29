using System.Collections.Immutable;
using OfdViewer.ESeal.Abstractions.Interfaces;
using OfdViewer.ESeal.Abstractions.Models;

namespace OfdViewer.ESeal.Parsers.Common;

/// <summary>
/// 优先解析内置标准格式，再按注册顺序尝试其他版本和厂商适配器。
/// </summary>
public static class SignedValueParser
{
    private static ImmutableList<ISignedValueParser> adapters = [];

    /// <summary>
    /// 注册可并发使用的适配器实例。重复注册同一实例时返回 false。
    /// </summary>
    public static bool Register(ISignedValueParser parser)
    {
        ArgumentNullException.ThrowIfNull(parser);
        return ImmutableInterlocked.Update(ref adapters,
            list => list.Contains(parser) ? list : list.Add(parser));
    }

    /// <summary>
    /// 注销适配器。正在进行的解析可继续使用已取得的适配器列表。
    /// </summary>
    public static bool Unregister(ISignedValueParser parser) =>
        ImmutableInterlocked.Update(ref adapters, list => list.Remove(parser));

    /// <summary>
    /// 解析一个完整签名值，返回对应格式的模型。
    /// </summary>
    /// <exception cref="FormatException">已识别的签名结构损坏或缺少数据。</exception>
    /// <exception cref="NotSupportedException">没有支持该格式或版本的解析器。</exception>
    public static SignedValue Parse(ReadOnlyMemory<byte> data)
    {
        try
        {
            return DerSignedValueParser.Parse(data);
        }
        catch (NotSupportedException)
        {
            foreach (var adapter in Volatile.Read(ref adapters))
            {
                var result = adapter.TryParse(data);
                // 当前适配器解析成功就返回结果；返回 null 表示格式不匹配，继续尝试下一个。
                if (result != null)
                    return result;
            }
            throw;
        }
    }
}
