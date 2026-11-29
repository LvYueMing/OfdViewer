using OfdViewer.ESeal.Abstractions.Models;
using OfdViewer.ESeal.Abstractions.Interfaces;
using System.Formats.Asn1;
using System.IO.Compression;
using OfdViewer.ESeal.Parsers.Common;
using OFDViewer.Parse;
using Xunit;

namespace OFDViewer.Tests;

/// <summary>
/// 验证 OFD 签名值的格式识别、适配器分派、字段提取和错误分类。
/// </summary>
public class SignedValueParserTests
{
    /// <summary>
    /// 测试适配器专用的返回类型，用于确认签名值由该适配器处理。
    /// </summary>
    private sealed record AdapterResult : SignedValue;

    /// <summary>
    /// 通过字节前缀模拟厂商格式识别的测试适配器。
    /// </summary>
    /// <param name="format">用于匹配输入数据的前缀。</param>
    private sealed class SampleAdapter(byte[] format) : ISignedValueParser
    {
        /// <summary>
        /// 前缀匹配时返回测试结果，否则返回空值以继续尝试其他适配器。
        /// </summary>
        public SignedValue? TryParse(ReadOnlyMemory<byte> data) =>
            data.Span.StartsWith(format) ? new AdapterResult() : null;
    }

    /// <summary>
    /// 验证文档入口能使用已注册的适配器，重复注册返回 false，注销后恢复为不支持该格式。
    /// </summary>
    [Theory]
    [InlineData("30053003020103")]
    [InlineData("4F464453")]
    public void RegisteredAdapterExtendsDocumentEntryPoint(string hex)
    {
        var bytes = Convert.FromHexString(hex);
        var document = new SignDocument { SignedValue = bytes };
        var adapter = new SampleAdapter(bytes);
        Assert.True(SignedValueParser.Register(adapter));
        try
        {
            Assert.False(SignedValueParser.Register(adapter));
            Assert.IsType<AdapterResult>(document.ParseSignedValue());
        }
        finally
        {
            SignedValueParser.Unregister(adapter);
        }
        Assert.Throws<NotSupportedException>(() => document.ParseSignedValue());
    }

    /// <summary>
    /// 即使适配器匹配 DER 序列前缀，标准 V4 也应由内置解析器读取，截断的序列应报告格式错误。
    /// </summary>
    [Fact]
    public void StandardFormatTakesPrecedenceOverVendorProbe()
    {
        var adapter = new SampleAdapter([0x30]);
        SignedValueParser.Register(adapter);
        try
        {
            Assert.IsType<V4Signature>(ReadSign("signedFile.ofd").ParseSignedValue());
            Assert.Throws<FormatException>(() => SignedValueParser.Parse(new byte[] { 0x30 }));
        }
        finally
        {
            SignedValueParser.Unregister(adapter);
        }
    }

    /// <summary>
    /// 从测试输出目录的 OFD 样本中读取默认文档，并断言其中恰有一条签章记录。
    /// </summary>
    private static SignDocument ReadSign(string sample)
    {
        using var reader = new OFDReader(Path.Combine(AppContext.BaseDirectory, "Samples", sample));
        return Assert.Single(reader.ParseOFDDocument().DefaultOFDDocument.SignDocs);
    }

    /// <summary>
    /// 核对发票样本的待签章原始字节、内嵌 OFD 章面、证书及签署信息。
    /// </summary>
    [Fact]
    public void InvoicePreservesSignedBytesAndEmbeddedOfd()
    {
        var document = ReadSign("signedFile.ofd");
        var signature = Assert.IsType<V4Signature>(document.ParseSignedValue());
        var record = new AsnReader(document.SignedValue, AsnEncodingRules.DER).ReadSequence();
        Assert.Equal(record.ReadEncodedValue().ToArray(), signature.ToSignDer);
        Assert.Equal("GOMAIN", signature.Seal.VendorId);
        Assert.Equal("ofd", signature.Seal.Picture.Type);
        Assert.Equal(30, signature.Seal.Picture.WidthMm);
        Assert.Equal(20, signature.Seal.Picture.HeightMm);
        using var ofd = new ZipArchive(new MemoryStream(signature.Seal.Picture.Data));
        Assert.NotNull(ofd.GetEntry("OFD.xml"));
        Assert.Equal(signature.Certificate, Assert.Single(signature.Seal.Properties.Certificates).Value);
        Assert.NotEqual(signature.Certificate, signature.Seal.MakerCertificate);
        Assert.Equal("1.2.156.10197.1.501", signature.AlgorithmOid);
        Assert.Equal(new DateTimeOffset(2020, 10, 4, 7, 28, 55, TimeSpan.Zero), signature.SigningTime);
        Assert.Equal("/Doc_0/Signs/Sign_0/Signature.xml", signature.PropertyInfo);
        Assert.Equal(32, signature.DataHash.Length);
        Assert.Null(signature.TimeStamp);
    }

    /// <summary>
    /// 验证解析器能依据所在层次，区分同样用显式标签 [0] 包裹的扩展列表和时间戳。
    /// </summary>
    [Fact]
    public void ExplicitExtensionsAndTimestampAreReadWithinTheirBoundaries()
    {
        var document = ReadSign("signedFile.ofd");
        var original = new AsnReader(document.SignedValue, AsnEncodingRules.DER).ReadSequence();
        var fields = original.ReadSequence();
        var writer = new AsnWriter(AsnEncodingRules.DER);
        var explicitZero = new Asn1Tag(TagClass.ContextSpecific, 0, true);
        using (writer.PushSequence())
        {
            using (writer.PushSequence())
            {
                while (fields.HasData)
                    writer.WriteEncodedValue(fields.ReadEncodedValue().Span);
                // 在内层待签章数据末尾写入扩展列表，其中包含一个关键扩展项。
                using (writer.PushSequence(explicitZero))
                using (writer.PushSequence())
                using (writer.PushSequence())
                {
                    writer.WriteObjectIdentifier("1.2.3");
                    writer.WriteBoolean(true);
                    writer.WriteOctetString([42]);
                }
            }
            while (original.HasData)
                writer.WriteEncodedValue(original.ReadEncodedValue().Span);
            // 在外层签章记录末尾写入时间戳，使用已知字节便于核对解析结果。
            using (writer.PushSequence(explicitZero))
                writer.WriteBitString([1, 2, 3]);
        }
        var signature = Assert.IsType<V4Signature>(SignedValueParser.Parse(writer.Encode()));
        var extension = Assert.Single(signature.Extensions);
        Assert.True(extension.Critical);
        Assert.Equal("1.2.3", extension.Oid);
        Assert.Equal(new byte[] { 42 }, extension.Value);
        Assert.Equal(new byte[] { 1, 2, 3 }, signature.TimeStamp);
    }

    /// <summary>
    /// 将普通签名的 r、s 两个整数重新编码为 DER，验证得到的字节与样本完全一致。
    /// </summary>
    [Fact]
    public void OrdinarySignatureContainsOnlyTheTwoIntegers()
    {
        var document = ReadSign("DigitalSign.ofd");
        var pair = Assert.IsType<IntegerPairSignature>(document.ParseSignedValue());
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            writer.WriteInteger(pair.R);
            writer.WriteInteger(pair.S);
        }
        Assert.Equal(document.SignedValue, writer.Encode());
    }

    /// <summary>
    /// 验证空输入、尾随字节、截断、错误标签、非正整数或缺少必需字段时均报告格式错误。
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("3006020101020101FF")]
    [InlineData("30060201010201")]
    [InlineData("3006020101040101")]
    [InlineData("3006020100020101")]
    [InlineData("30053003020104")]
    public void DamagedRecordsRaiseFormatError(string hex) =>
        Assert.Throws<FormatException>(() => SignedValueParser.Parse(Convert.FromHexString(hex)));

    /// <summary>
    /// 验证未知文件格式、未支持的签章版本和无法识别的记录结构均报告为不支持。
    /// </summary>
    [Theory]
    [InlineData("504B0304")]
    [InlineData("30053003020103")]
    [InlineData("300306012A")]
    public void UnknownFormatOrVersionIsReportedSeparately(string hex) =>
        Assert.Throws<NotSupportedException>(() => SignedValueParser.Parse(Convert.FromHexString(hex)));
}
