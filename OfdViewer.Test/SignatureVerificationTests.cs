using System.Text;
using System.Formats.Asn1;
using System.IO.Compression;
using System.Security.Cryptography;
using OfdViewer.ESeal.Abstractions.Models;
using OfdViewer.ESeal.Parsers.Common;
using OfdViewer.ESeal.Parsers.Factory;
using OFDViewer.Parse;
using OFDViewer.Utils;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.GM;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Cms;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Utilities.Collections;
using Org.BouncyCastle.X509;
using Xunit;

namespace OFDViewer.Tests;

/// <summary>
/// 使用临时密钥验证密码学结果和信任诊断。
/// </summary>
public class SignatureVerificationTests
{
    // 固定测试时刻，使证书、印章和 CRL 的有效期断言不受运行日期影响。
    private static readonly DateTimeOffset Now = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// 可信签名及未吊销证书可通过，RSA 签名由 .NET 独立复核。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Verify_TrustedRawSignature_ReturnsValid(bool sm2)
    {
        var fixture = new SigningFixture(sm2);
        byte[] original = "原始 XML 字节\r\n"u8.ToArray();
        byte[] signed = fixture.Sign(original);
        if (!sm2)
        {
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(fixture.Signer.Public).GetEncoded(), out _);
            Assert.True(rsa.VerifyData(original, signed, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }
        var result = SignedValueVerifier.Verify(signed, original, fixture.Options(), fixture.Oid);
        Assert.True(result.IsValid, Describe(result));
    }

    /// <summary>
    /// 原文和签名值被修改时分别报告签名无效。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Verify_TamperedSignatureOrData_ReturnsInvalid(bool changeData)
    {
        var fixture = new SigningFixture(true);
        byte[] original = "原文"u8.ToArray();
        byte[] signed = fixture.Sign(original);
        if (changeData) original[0] ^= 1;
        else signed[^1] ^= 1;
        var result = SignedValueVerifier.Verify(signed, original, fixture.Options(), fixture.Oid);
        Assert.Contains(result.Checks, c => c.Stage == "签名值" && c.Status == VerificationStatus.Invalid);
    }

    /// <summary>
    /// 签名正确且证书不受信任时保留两个独立结果。
    /// </summary>
    [Fact]
    public void Verify_UntrustedCertificate_ReportsTrustSeparately()
    {
        var fixture = new SigningFixture(false);
        var other = new SigningFixture(false);
        var options = new SignatureVerificationOptions
        {
            SignerCertificate = fixture.Certificate.GetEncoded(),
            TrustedRoots = [other.Root.GetEncoded()], VerificationTime = Now
        };
        var result = SignedValueVerifier.Verify(fixture.Sign([1]), [1], options, fixture.Oid);
        Assert.False(result.IsValid);
        Assert.Contains(result.Checks, c => c.Stage == "签名值" && c.Status == VerificationStatus.Valid);
        Assert.Contains(result.Checks, c => c.Stage == "证书信任" && c.Status == VerificationStatus.Invalid);
    }

    /// <summary>
    /// 缺少 CRL 不得声称证书未吊销。
    /// </summary>
    [Fact]
    public void Verify_MissingCrl_ReturnsNotVerified()
    {
        var fixture = new SigningFixture(false);
        var result = SignedValueVerifier.Verify(fixture.Sign([1]), [1], fixture.Options(includeCrl: false), fixture.Oid);
        Assert.False(result.IsValid);
        Assert.Contains(result.Checks, c => c.Stage == "证书吊销" && c.Status == VerificationStatus.NotVerified);
    }

    /// <summary>
    /// CMS 不需要章图，附带证书仅用于建链。
    /// </summary>
    [Fact]
    public void Verify_DetachedCms_ReturnsValid()
    {
        var fixture = new SigningFixture(false);
        var generator = new CmsSignedDataGenerator();
        generator.AddSigner(fixture.Signer.Private, fixture.Certificate, CmsSignedGenerator.DigestSha256);
        generator.AddCertificates(CollectionUtilities.CreateStore(new[] { fixture.Certificate, fixture.Root }));
        byte[] original = "普通签名"u8.ToArray();
        byte[] encoded = generator.Generate(new CmsProcessableByteArray(original), false).GetEncoded();
        var result = SignedValueVerifier.Verify(encoded, original, fixture.Options());
        Assert.True(result.IsValid, Describe(result));
        original[0] ^= 1;
        Assert.Contains(SignedValueVerifier.Verify(encoded, original, fixture.Options()).Checks,
            c => c.Stage == "签名值" && c.Status == VerificationStatus.Invalid);
    }

    /// <summary>
    /// 制章和文档签章分别验证，原文摘要也必须一致。
    /// </summary>
    [Theory]
    [InlineData("valid")]
    [InlineData("maker")]
    [InlineData("document")]
    [InlineData("hash")]
    [InlineData("authorization")]
    [InlineData("expired")]
    [InlineData("extension")]
    [InlineData("timestamp")]
    public void Verify_V4Seal_ReportsEachStage(string scenario)
    {
        var fixture = new SigningFixture(true);
        byte[] original = "签名描述原始字节"u8.ToArray();
        byte[] value = fixture.CreateV4(original, scenario);
        var result = SignedValueVerifier.Verify(value, original, fixture.Options());
        if (scenario == "valid") Assert.True(result.IsValid, Describe(result));
        else
        {
            Assert.False(result.IsValid);
            string stage = scenario switch
            {
                "maker" => "制章签名", "document" => "文档签章值", "hash" => "原文摘要",
                "authorization" => "用章授权", "expired" => "印章有效期",
                "extension" => "关键扩展", _ => "时间戳"
            };
            Assert.Contains(result.Checks, c => c.Stage == stage && c.Status != VerificationStatus.Valid);
        }
    }

    /// <summary>
    /// 从标准或非标准目录及两种读取模式重开，验证原始引用和签名。
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void VerifySignatures_ReopenedPackage_UsesOriginalBytes(bool detach, bool nonstandard)
    {
        var fixture = new SigningFixture(false);
        using var package = CreatePackage(fixture, nonstandard);
        using var reader = new OFDReader(package, true);
        var document = reader.ParseOFDDocument(detach).DefaultOFDDocument;
        var result = Assert.Single(document.VerifySignatures(fixture.Options()));
        Assert.True(result.IsValid, Describe(result));
    }

    /// <summary>
    /// 文件模式验签及分离快照在读取器释放后仍可工作。
    /// </summary>
    [Fact]
    public void VerifySignatures_FileAndDetachedLifetime_PreservesOwnership()
    {
        var fixture = new SigningFixture(true);
        using var package = CreatePackage(fixture, true, useV4: true);
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.ofd");
        File.WriteAllBytes(path, package.ToArray());
        try
        {
            OFDDocument document;
            using (var reader = new OFDReader(path)) document = reader.ParseOFDDocument().DefaultOFDDocument;
            var result = Assert.Single(document.VerifySignatures(fixture.Options()));
            Assert.True(result.IsValid, Describe(result));
            using var liveReader = new OFDReader(package, true);
            var live = liveReader.ParseOFDDocument(false).DefaultOFDDocument;
            liveReader.Dispose();
            Assert.Throws<ObjectDisposedException>(() => live.VerifySignatures(fixture.Options()));
            Assert.True(package.CanRead);
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// 支持规范默认摘要、行业摘要及不同包内路径写法。
    /// </summary>
    [Theory]
    [InlineData("MD5", "/Doc_0//Pages/./Page_0/Content.xml", true)]
    [InlineData("SHA1", "../../Pages/Page_0/Content.xml", true)]
    [InlineData("SM3", "\\Doc_0\\Pages\\Page_0\\Content.xml", true)]
    [InlineData("SHA256", "/doc_0/Pages/Page_0/Content.xml", false)]
    [InlineData("SHA256", "../../../../outside.xml", false)]
    public void VerifySignatures_ReferencePathsAndAlgorithms_ReportCorrectResult(string algorithm, string fileRef, bool valid)
    {
        var fixture = new SigningFixture(false);
        using var package = CreatePackage(fixture, false, fileRef: fileRef, checkMethod: algorithm);
        using var reader = new OFDReader(package, true);
        var result = Assert.Single(reader.ParseOFDDocument().DefaultOFDDocument.VerifySignatures(fixture.Options()));
        Assert.Equal(valid, result.IsValid);
        if (!valid) Assert.Contains(result.Checks, c => c.Stage == "引用摘要" && c.Status == VerificationStatus.Invalid);
    }

    /// <summary>
    /// 既有异步接口能够验证标准记录，释放后禁止使用。
    /// </summary>
    [Fact]
    public async Task StandardParser_ValidateAndDispose_UsesCryptographicVerifier()
    {
        var fixture = new SigningFixture(true);
        byte[] original = "签名描述"u8.ToArray();
        byte[] value = fixture.CreateV4(original, "valid");
        using var parser = new StandardEsealParser(fixture.Options());
        Assert.True(parser.CanParse(value));
        Assert.True((await parser.ValidateAsync(value, original)).IsValid);
        Assert.False((await parser.ValidateAsync(value)).IsValid);
        using var detected = EsealParserFactory.GetParser(value);
        Assert.IsType<StandardEsealParser>(detected);
        parser.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => parser.ValidateAsync(value, original));
    }

    /// <summary>
    /// 过期证书、错误用途和已吊销证书不能通过。
    /// </summary>
    [Theory]
    [InlineData("expired")]
    [InlineData("usage")]
    [InlineData("revoked")]
    public void Verify_InvalidCertificate_ReturnsFailure(string scenario)
    {
        var fixture = new SigningFixture(false, scenario);
        var result = SignedValueVerifier.Verify(fixture.Sign([1]), [1], fixture.Options(), fixture.Oid);
        Assert.False(result.IsValid);
        string stage = scenario switch { "expired" => "证书有效期", "usage" => "证书用途", _ => "证书吊销" };
        Assert.Contains(result.Checks, c => c.Stage == stage && c.Status != VerificationStatus.Valid);
    }

    /// <summary>
    /// 缺失索引不能被当成没有签名。
    /// </summary>
    [Fact]
    public void VerifySignatures_MissingIndex_ReturnsDiagnostic()
    {
        var fixture = new SigningFixture(false);
        using var package = CreatePackage(fixture, false);
        using (var zip = new ZipArchive(package, ZipArchiveMode.Update, true))
            zip.GetEntry("Doc_0/Signs/Signatures.xml")?.Delete();
        package.Position = 0;
        using var reader = new OFDReader(package, true);
        var result = Assert.Single(reader.ParseOFDDocument().DefaultOFDDocument.VerifySignatures(fixture.Options()));
        Assert.Contains(result.Checks, c => c.Stage == "签名索引" && c.Status == VerificationStatus.Invalid);
    }

    /// <summary>
    /// 不支持的签名算法不应报告有效或误判为摘要不匹配。
    /// </summary>
    [Fact]
    public void Verify_UnsupportedAlgorithm_ReturnsNotVerified()
    {
        var fixture = new SigningFixture(false);
        var result = SignedValueVerifier.Verify(fixture.Sign([1]), [1], fixture.Options(), "1.2.3.4");
        Assert.False(result.IsValid);
        Assert.Contains(result.Checks, c => c.Status == VerificationStatus.NotVerified);
    }

    /// <summary>
    /// 空证书应产生格式诊断，不能出现空引用异常。
    /// </summary>
    [Fact]
    public void Verify_EmptyCertificate_ReturnsInvalid()
    {
        var options = new SignatureVerificationOptions { SignerCertificate = [] };
        var result = SignedValueVerifier.Verify([1], [1], options, "1.2.840.113549.1.1.11");
        Assert.Contains(result.Checks, c => c.Stage == "格式" && c.Status == VerificationStatus.Invalid);
    }

    /// <summary>
    /// 缺件、页面改动和签名值改动均不能通过，并提供定位。
    /// </summary>
    [Theory]
    [InlineData("missing", "引用摘要")]
    [InlineData("page", "引用摘要")]
    [InlineData("signature", "签名值")]
    [InlineData("description", "签名值")]
    public void VerifySignatures_TamperedPackage_ReportsSourceAndTarget(string change, string stage)
    {
        var fixture = new SigningFixture(false);
        using var package = CreatePackage(fixture, false);
        using (var zip = new ZipArchive(package, ZipArchiveMode.Update, true))
        {
            string name = change switch
            {
                "missing" or "page" => "Doc_0/Pages/Page_0/Content.xml",
                "description" => "Doc_0/Signs/Sign_0/Signature.xml",
                _ => "Doc_0/Signs/Sign_0/SignedValue.dat"
            };
            var entry = zip.GetEntry(name) ?? throw new InvalidOperationException();
            using var content = new MemoryStream();
            using (var source = entry.Open()) source.CopyTo(content);
            entry.Delete();
            if (change != "missing")
            {
                byte[] data = content.ToArray();
                if (change == "page" || change == "description") data = [.. data, 0x20];
                else data[^1] ^= 1;
                using var target = zip.CreateEntry(name).Open();
                target.Write(data);
            }
        }
        package.Position = 0;
        // 测试条目仅被签名引用，未登记在页面索引中，以独立检查验签的缺件诊断。
        using var reader = new OFDReader(package, true);
        var result = Assert.Single(reader.ParseOFDDocument().DefaultOFDDocument.VerifySignatures(fixture.Options()));
        Assert.False(result.IsValid);
        Assert.Contains(result.Checks, c => c.Stage == stage && c.Status == VerificationStatus.Invalid);
        Assert.Contains("Signature.xml", result.SignaturePath);
    }

    /// <summary>
    /// 签名文件加载不再执行占位哈希，释放后禁止操作。
    /// </summary>
    [Fact]
    public void SignedValueHandler_LoadAndDispose_PreservesBytesAndGuardsLifetime()
    {
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "SignedValue.dat");
            File.WriteAllBytes(path, [1, 2, 3]);
            using var handler = new SignedValueHandler();
            handler.LoadFromFile(path);
            Assert.Equal(new byte[] { 1, 2, 3 }, handler.GetSignedBytes());
            Assert.False(new FileInfo(path).IsReadOnly);
            handler.Dispose();
            Assert.Throws<ObjectDisposedException>(() => handler.GetSignedBytes());
            Assert.Throws<ObjectDisposedException>(() => handler.LoadFromFile(path));
            Assert.Throws<ObjectDisposedException>(() => handler.Verify([1]));
        }
        finally { Directory.Delete(directory, true); }
    }

    /// <summary>
    /// 将各环节诊断加入断言消息，失败时可直接定位而不只看到 IsValid 为 false。
    /// </summary>
    private static string Describe(SignatureVerificationResult result) => string.Join("; ", result.Checks);

    /// <summary>
    /// 在内存中构造可重开的签名包，避免依赖本机样例或共享临时文件。
    /// </summary>
    /// <param name="fixture">提供临时密钥、证书及签名算法的测试夹具。</param>
    /// <param name="nonstandard">是否使用非标准签章目录及反斜杠索引路径。</param>
    /// <param name="useV4">true 生成 V4 记录，false 生成使用外置证书的原始签名。</param>
    /// <param name="fileRef">替换默认文件引用，用于检查相对路径、大小写和路径越界。</param>
    /// <param name="checkMethod">引用摘要算法，与签名值自身使用的算法分别声明。</param>
    /// <returns>已定位到起点的包流，由调用方释放。</returns>
    private static MemoryStream CreatePackage(SigningFixture fixture, bool nonstandard, bool useV4 = false,
        string? fileRef = null, string checkMethod = "SHA256")
    {
        var package = new MemoryStream();
        // 同一构造器生成两套目录布局，确保验签不依赖固定的 Doc_0/Signs 结构。
        string directory = nonstandard ? "Custom/Approval" : "Doc_0/Signs/Sign_0";
        string indexPath = nonstandard ? "Custom/list.xml" : "Doc_0/Signs/Signatures.xml";
        string baseLoc = nonstandard ? "Approval\\Signature.xml" : "Sign_0/Signature.xml";
        string pagePath = "Doc_0/Pages/Page_0/Content.xml";
        byte[] page = "<ofd:Page xmlns:ofd=\"http://www.ofdspec.org/2016\"/>"u8.ToArray();
        byte[] hash;
        // 先对实际要写入 ZIP 的原始页面字节求摘要，避免序列化差异干扰测试目标。
        using (var data = new MemoryStream(page)) hash = SignedValueVerifier.ComputeDigest(checkMethod, data);
        // 此处生成的精确 UTF-8 字节既写入签名描述条目，也作为待签原文。
        byte[] description = Encoding.UTF8.GetBytes($"""
            <ofd:Signature xmlns:ofd="http://www.ofdspec.org/2016"><ofd:SignedInfo>
            <ofd:Provider ProviderName="test"/><ofd:SignatureMethod>{fixture.Oid}</ofd:SignatureMethod>
            <ofd:SignatureDateTime>2026-11-01T00:00:00Z</ofd:SignatureDateTime>
            <ofd:References CheckMethod="{checkMethod}"><ofd:Reference FileRef="{fileRef ?? "/" + pagePath}"><ofd:CheckValue>{Convert.ToBase64String(hash)}</ofd:CheckValue></ofd:Reference></ofd:References>
            </ofd:SignedInfo><ofd:SignedValue>./SignedValue.dat</ofd:SignedValue></ofd:Signature>
            """);
        using (var zip = new ZipArchive(package, ZipArchiveMode.Create, true))
        {
            // 每个 ZIP 条目写完即关闭，保留包流以供写入完成后重开读取。
            void Write(string path, byte[] value) { using var target = zip.CreateEntry(path).Open(); target.Write(value); }
            Write("OFD.xml", Encoding.UTF8.GetBytes($"""
                <ofd:OFD xmlns:ofd="http://www.ofdspec.org/2016" Version="1.0" DocType="OFD"><ofd:DocBody>
                <ofd:DocInfo><ofd:DocID>test</ofd:DocID></ofd:DocInfo><ofd:DocRoot>Doc_0/Document.xml</ofd:DocRoot><ofd:Signatures>{indexPath}</ofd:Signatures>
                </ofd:DocBody></ofd:OFD>
                """));
            Write("Doc_0/Document.xml", "<ofd:Document xmlns:ofd=\"http://www.ofdspec.org/2016\"><ofd:CommonData><ofd:MaxUnitID>1</ofd:MaxUnitID><ofd:PageArea><ofd:PhysicalBox>0 0 210 297</ofd:PhysicalBox></ofd:PageArea></ofd:CommonData><ofd:Pages/></ofd:Document>"u8.ToArray());
            Write(indexPath, Encoding.UTF8.GetBytes($"<ofd:Signatures xmlns:ofd=\"http://www.ofdspec.org/2016\"><ofd:Signature ID=\"s1\" Type=\"Sign\" BaseLoc=\"{baseLoc}\"/></ofd:Signatures>"));
            Write(pagePath, page);
            Write($"{directory}/Signature.xml", description);
            // 两种签名封装保护同一份描述字节，使包级引用测试能复用相同断言。
            Write($"{directory}/SignedValue.dat", useV4 ? fixture.CreateV4(description, "valid") : fixture.Sign(description));
        }
        // ZIP 写入器释放后才重置位置，保证中央目录完整且读取从包头开始。
        package.Position = 0;
        return package;
    }

    /// <summary>
    /// 每个用例独立生成密钥、证书链和 CRL，不使用生产证书或真实私钥材料。
    /// </summary>
    private sealed class SigningFixture
    {
        /// <summary>
        /// 用于生成原始签名及测试制章签名的临时密钥对。
        /// </summary>
        public AsymmetricCipherKeyPair Signer { get; }
        /// <summary>
        /// 仅由测试选项显式信任的临时根证书。
        /// </summary>
        public X509Certificate Root { get; }
        /// <summary>
        /// 由临时根签发的签名者证书。
        /// </summary>
        public X509Certificate Certificate { get; }
        /// <summary>
        /// 根证书签发、覆盖固定核验时间的 CRL 编码。
        /// </summary>
        public byte[] Crl { get; }
        /// <summary>
        /// 临时签名密钥对应的签名算法 OID。
        /// </summary>
        public string Oid { get; }

        /// <summary>
        /// 生成有效夹具，或按场景生成过期、用途错误、已吊销的证书材料。
        /// </summary>
        /// <param name="sm2">true 使用 SM2 签名者密钥，false 使用 RSA；根始终为 RSA。</param>
        /// <param name="scenario">用于定向改变证书或 CRL 的负面场景名称。</param>
        public SigningFixture(bool sm2, string scenario = "valid")
        {
            // 根密钥仅用于签发测试证书和 CRL，离开作用域即释放 .NET 密钥对象。
            using var rootRsa = RSA.Create(2048);
            // 转为 BouncyCastle 密钥参数，以便统一签发 RSA 和 SM2 公钥证书。
            var rootKey = DotNetUtilities.GetRsaKeyPair(rootRsa);
            if (sm2)
            {
                // 显式采用国密命名曲线，确保公钥编码可被独立实现识别为 SM2。
                var curve = GMNamedCurves.GetByName("sm2p256v1");
                var generator = new ECKeyPairGenerator();
                // 命名域参数保留曲线 OID，随机数源仅用于每次测试生成独立临时密钥。
                generator.Init(new ECKeyGenerationParameters(new ECNamedDomainParameters(GMObjectIdentifiers.sm2p256v1, curve), new SecureRandom()));
                Signer = generator.GenerateKeyPair();
            }
            else
            {
                using var rsa = RSA.Create(2048);
                Signer = DotNetUtilities.GetRsaKeyPair(rsa);
            }
            Oid = sm2 ? "1.2.156.10197.1.501" : "1.2.840.113549.1.1.11";
            var issuer = new X509Name("CN=Temporary Test Root");
            // 使用相同签发者分别创建根证书和终端证书，仅终端证书受负面场景影响。
            X509Certificate CreateCert(AsymmetricKeyParameter key, bool ca)
            {
                var generator = new X509V3CertificateGenerator();
                // 在本次独立链内区分根与终端证书，吊销测试引用终端证书序列号。
                generator.SetSerialNumber(BigInteger.ValueOf(ca ? 1 : 2));
                generator.SetIssuerDN(issuer);
                generator.SetSubjectDN(ca ? issuer : new X509Name("CN=Temporary Signer"));
                generator.SetNotBefore(Now.AddDays(-10).UtcDateTime);
                // 只调整终端证书的截止时间，保证过期用例不会同时破坏测试信任根。
                generator.SetNotAfter(Now.AddDays(!ca && scenario == "expired" ? -1 : 10).UtcDateTime);
                generator.SetPublicKey(key);
                // 明确区分 CA 与终端证书，建链测试需要真实检查基本约束。
                generator.AddExtension(X509Extensions.BasicConstraints, true, new BasicConstraints(ca));
                // CA 允许签发证书和 CRL；错误用途场景只允许加密，不允许签名。
                generator.AddExtension(X509Extensions.KeyUsage, true,
                    new KeyUsage(ca ? KeyUsage.KeyCertSign | KeyUsage.CrlSign : scenario == "usage" ? KeyUsage.KeyEncipherment : KeyUsage.DigitalSignature));
                // 证书签发使用根的 RSA 私钥，与终端证书内公钥的算法相互独立。
                return generator.Generate(new Asn1SignatureFactory("SHA256withRSA", rootKey.Private));
            }
            Root = CreateCert(rootKey.Public, true);
            Certificate = CreateCert(Signer.Public, false);
            // 提供由同一根真实签署的 CRL，验证成功不依赖关闭吊销检查。
            var crl = new X509V2CrlGenerator();
            crl.SetIssuerDN(issuer);
            crl.SetThisUpdate(Now.AddDays(-1).UtcDateTime);
            crl.SetNextUpdate(Now.AddDays(1).UtcDateTime);
            // 吊销时间早于核验时间，让已吊销用例不能通过有效 CRL 的检查。
            if (scenario == "revoked") crl.AddCrlEntry(Certificate.SerialNumber, Now.AddHours(-1).UtcDateTime, CrlReason.KeyCompromise);
            Crl = crl.Generate(new Asn1SignatureFactory("SHA256withRSA", rootKey.Private)).GetEncoded();
        }

        /// <summary>
        /// 建立只信任当前临时根的验证策略，可按用例故意省略 CRL。
        /// </summary>
        /// <param name="includeCrl">false 用于验证缺少吊销材料时不会宣告有效。</param>
        public SignatureVerificationOptions Options(bool includeCrl = true) => new()
        {
            SignerCertificate = Certificate.GetEncoded(), TrustedRoots = [Root.GetEncoded()],
            CertificateRevocationLists = includeCrl ? [Crl] : [], VerificationTime = Now
        };

        /// <summary>
        /// 用临时签名者私钥对原始字节生成配套算法的签名值。
        /// </summary>
        /// <param name="original">完整待签字节，由签名器完成摘要计算。</param>
        /// <returns>RSA 原始签名字节或 SM2 的 DER 整数对签名。</returns>
        public byte[] Sign(byte[] original)
        {
            var signer = SignerUtilities.GetSigner(Oid);
            signer.Init(true, Signer.Private);
            signer.BlockUpdate(original, 0, original.Length);
            return signer.GenerateSignature();
        }

        /// <summary>
        /// 按标准字段层次构造真实签署的 V4 记录，并按场景定向破坏一个验证环节。
        /// </summary>
        /// <param name="original">需要在 TBS_Sign 中绑定摘要的原文字节。</param>
        /// <param name="scenario">控制制章签名、文档签章、摘要、授权、有效期或扩展的场景。</param>
        /// <returns>包含印章、待签数据与签章值的完整 DER 编码。</returns>
        public byte[] CreateV4(byte[] original, string scenario)
        {
            // 先构造 SES_SealInfo；它自身的完整 DER 是制章签名保护的对象。
            var info = new AsnWriter(AsnEncodingRules.DER);
            using (info.PushSequence())
            {
                using (info.PushSequence())
                {
                    // 印章头依次为固定标识、版本和厂商标识，字段类型必须符合标准。
                    info.WriteCharacterString(UniversalTagNumber.IA5String, "ES");
                    info.WriteInteger(4);
                    info.WriteCharacterString(UniversalTagNumber.IA5String, "TEST");
                }
                // 印章标识位于头结构之后，用于检查诊断能关联到具体印章。
                info.WriteCharacterString(UniversalTagNumber.IA5String, "test-seal");
                using (info.PushSequence())
                {
                    info.WriteInteger(1);
                    info.WriteCharacterString(UniversalTagNumber.UTF8String, "临时测试章");
                    info.WriteInteger(1);
                    // 列表类型为 1，保存完整证书；负面场景改放根证书，制造授权不匹配。
                    using (info.PushSequence()) info.WriteOctetString(scenario == "authorization" ? Root.GetEncoded() : Certificate.GetEncoded());
                    info.WriteGeneralizedTime(Now.AddDays(-5));
                    info.WriteGeneralizedTime(Now.AddDays(-4));
                    // 用固定时间构造正常或已过期印章，避免随测试执行日期改变结果。
                    info.WriteGeneralizedTime(scenario == "expired" ? Now.AddDays(-1) : Now.AddDays(4));
                }
                using (info.PushSequence())
                {
                    info.WriteCharacterString(UniversalTagNumber.IA5String, "png");
                    // 此测试只核验结构和签名，不解码章图；宽高字段单位为毫米。
                    info.WriteOctetString([1]); info.WriteInteger(10); info.WriteInteger(10);
                }
                if (scenario == "extension")
                {
                    using (info.PushSequence()) using (info.PushSequence())
                    {
                        // 未知且关键的扩展必须使验证器返回未验证，不能按普通附加数据忽略。
                        info.WriteObjectIdentifier("1.2.3.4"); info.WriteBoolean(true); info.WriteOctetString([1]);
                    }
                }
            }
            // 先完成制章签名，再把印章与签名装入文档待签数据。
            byte[] makerSignature = Sign(info.Encode());
            // 在生成外层签名前破坏制章值，使外层保持有效，能单独定位制章失败。
            if (scenario == "maker") makerSignature[^1] ^= 1;
            // TBS_Sign 覆盖完整印章、签署时间、原文摘要和原文属性。
            var tbs = new AsnWriter(AsnEncodingRules.DER);
            using (tbs.PushSequence())
            {
                tbs.WriteInteger(4);
                using (tbs.PushSequence())
                {
                    // SESeal 的内层是原印章信息 DER，随后为制章证书、算法和签名。
                    tbs.WriteEncodedValue(info.Encode()); tbs.WriteOctetString(Certificate.GetEncoded());
                    tbs.WriteObjectIdentifier(Oid); tbs.WriteBitString(makerSignature);
                }
                tbs.WriteGeneralizedTime(Now.AddHours(-1));
                using var data = new MemoryStream(original);
                // 当前 V4 夹具使用 SM2，原文摘要配套使用 SM3。
                byte[] hash = SignedValueVerifier.ComputeDigest("SM3", data);
                // 在外层签名前修改摘要，使原文绑定失败而文档签章值仍可验证通过。
                if (scenario == "hash") hash[0] ^= 1;
                tbs.WriteBitString(hash);
                tbs.WriteCharacterString(UniversalTagNumber.IA5String, "/Doc_0/Signs/Sign_0/Signature.xml");
            }
            // SES_Signature 外层存放待签数据 DER、签章者证书、算法及文档签章值。
            var writer = new AsnWriter(AsnEncodingRules.DER);
            using (writer.PushSequence())
            {
                writer.WriteEncodedValue(tbs.Encode()); writer.WriteOctetString(Certificate.GetEncoded());
                writer.WriteObjectIdentifier(Oid);
                // 文档签章签的是 TBS_Sign 的完整编码，不能只签其中的原文摘要。
                byte[] signature = Sign(tbs.Encode());
                // 完成签署后再修改签名值，模拟攻击者对 SignedValue 文件的篡改。
                if (scenario == "document") signature[^1] ^= 1;
                writer.WriteBitString(signature);
                // 时间戳使用显式上下文标签 [0]，用于检查未实现时间戳核验时的状态。
                if (scenario == "timestamp")
                    using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true))) writer.WriteBitString([1]);
            }
            return writer.Encode();
        }
    }
    /// <summary>
    /// 无法识别的厂商数据必须保持未验证。
    /// </summary>
    [Fact]
    public void Verify_UnknownFormat_ReturnsNotVerified()
    {
        var result = SignedValueVerifier.Verify([1, 2, 3], Encoding.UTF8.GetBytes("原文"));
        Assert.False(result.IsValid);
        Assert.Contains(result.Checks, c => c.Status == VerificationStatus.NotVerified);
    }

    /// <summary>
    /// 损坏的 DER 应报告格式错误。
    /// </summary>
    [Fact]
    public void Verify_MalformedDer_ReturnsInvalid()
    {
        var result = SignedValueVerifier.Verify([0x30, 0x10, 0x30], [1]);
        Assert.False(result.IsValid);
        Assert.Contains(result.Checks, c => c.Stage == "格式" && c.Status == VerificationStatus.Invalid);
    }
}
