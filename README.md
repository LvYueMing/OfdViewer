# OFD Viewer

## 一、项目概述

OFD Viewer 是一个基于 .NET 的 OFD（Open Fixed-layout Document）文档处理与查看项目，用于读取、解析、创建、写入和渲染 OFD 文档。

项目架构目标是通过同一套模型、归档、读写和渲染链路同时支持通用 OFD 与 OFD-H。OFD-H 应作为统一规范配置框架中的一种文档配置和规则集实现，不维护独立的 OFD-H 专版；当前 OFD-H 符合性能力仍在建设中。

项目以 GB/T 33190-2016《电子文件存储与交换格式 版式文档》和 GM/T 0031-2014《安全电子签章密码技术规范》为主要标准依据。OFD-H 对照 GB/T 48666-2026《电子病历版式文档技术要求》。[文档索引](Doc/README.md)

## 二、主要能力

- OFD ZIP 归档的文件和流式读写
- OFD.xml、Document.xml、页面、模板和资源解析
- 文本、图形、图像、注释、附件、自定义标签和签名数据模型
- OFD 文档创建、资源写入和归档输出
- 基于 SkiaSharp 的页面渲染
- 电子签章抽象、默认解析器和厂商解析器扩展机制
- Windows Forms 文档查看控件

电子签章模块支持 CMS 普通签名、外置证书的原始签名，以及 GB/T 38540—2020 V4 电子签章验签。支持 SM2/SM3、RSA/SHA256 和 ECDSA/SHA256；包内引用支持 MD5、SHA1、SHA256 和 SM3。国脉发票样本使用标准 V4 结构。签名生成尚未实现。

## 三、项目结构

- `OfdViewer/`：`net8.0` 主类库，包含模型、归档、解析、写入和渲染能力。
- `OfdViewer.ESeal.Abstractions/`：`net8.0` 电子签章解析接口、公共结果模型和异常。
- `OfdViewer.ESeal.Parsers/`：`net8.0` 签名值解析入口、内置解析器、厂商适配器和印章解析器工厂。扩展签名值格式时，实现 `ISignedValueParser` 并在应用启动时调用 `SignedValueParser.Register`。
- `OfdViewer.Test/`：`net8.0` xUnit 自动化测试。
- `OfdViewer.WinForm/`：`net9.0-windows` Windows Forms 查看控件。
- `OfdViewer.WinForm.Test/`：`net9.0-windows` WinForms 手工宿主程序。
- `SkiaSharpExperiment/`：`net9.0-windows` 渲染实验程序。
- `Doc/` 存放正式规范、历史草案、XSD 和项目评估。[文档索引](Doc/README.md)

根目录的 `OfdViewer.csproj` 是不含业务代码的空壳项目；主类库项目文件是 `OfdViewer/OfdViewer.csproj`。

## 四、环境要求

- .NET 8 SDK：构建核心类库和运行自动化测试
- .NET 9 SDK：构建 WinForms 和实验项目
- Windows：运行和手工验证 WinForms 项目；核心 .NET 8 类库不依赖 `System.Drawing`
- Visual Studio 2022：可选；使用 WinForms 时需安装对应桌面开发工作负载

当前项目文件不支持 .NET Framework 4.0，不应将 `net8.0` 目标框架理解为对 .NET Framework 的向下兼容。

## 五、获取与构建

```powershell
git clone https://github.com/LvYueMing/OfdViewer.git
Set-Location OfdViewer
dotnet restore OfdViewer.sln
dotnet build OfdViewer.sln --configuration Debug --no-restore
```

仅构建核心类库：

```powershell
dotnet build OfdViewer/OfdViewer.csproj --configuration Debug
```

## 六、使用示例

### 验证电子签名与电子签章

```csharp
using OFDViewer.Parse;
using OfdViewer.ESeal.Abstractions.Models;

using var reader = new OFDReader("signed.ofd");
var document = reader.ParseOFDDocument().DefaultOFDDocument;
var options = new SignatureVerificationOptions
{
    TrustedRoots = new[] { File.ReadAllBytes("trusted-root.cer") },
    IntermediateCertificates = new[] { File.ReadAllBytes("intermediate.cer") },
    CertificateRevocationLists = new[] { File.ReadAllBytes("issuer.crl") }
};
foreach (var result in document.VerifySignatures(options))
{
    Console.WriteLine($"{result.SignaturePath}: {result.IsValid}");
    foreach (var check in result.Checks)
        Console.WriteLine($"{check.Stage} {check.Target}: {check.Status} {check.Message}");
}
```

验证按包内原始字节计算引用摘要，并分别核验签名值、制章签名、用章授权、有效期、公钥用途、证书链和 CRL。`TrustedRoots` 为空时使用系统当前用户的信任根；签名封装内的根证书不会自动成为可信根。原始签名不含证书时，额外设置 `SignerCertificate`，算法取自签名描述中的 OID。

`IsValid` 仅在所有必要环节均通过时为 `true`。检查结果区分 `Valid`、`Invalid` 和 `NotVerified`。缺少有效 CRL、未知格式或算法、V4 时间戳及尚未支持的关键扩展均不能得到验签成功；当前不自动下载吊销材料，不支持 GM/T 0031 旧版签章记录。章图可显示不代表验签通过。

验签针对读取时的原始包，不覆盖尚未保存的模型修改；编辑后应保存并重新打开再验证。`ParseOFDDocument(false)` 模式须保持读取器打开。无签名时返回空列表，不能将空列表解释为“签名有效”。独立 V4 记录可使用 `StandardEsealParser(options).ValidateAsync(signedValue, signatureXmlBytes)`；其中 `signedValue` 为完整签章值，第二个参数为签名描述原始字节，包内引用摘要仍须通过文档入口验证。`SignedValueHandler.LoadFromFile` 仅加载字节，后续调用 `Verify` 才执行密码学验证。

### 读取 OFD 文档

```csharp
using OFDViewer.Parse;

using var reader = new OFDReader("sample.ofd");
var rootDocument = reader.ParseOFDDocument();

Console.WriteLine($"文档数量：{rootDocument.DocCount}");
Console.WriteLine($"默认文档页数：{rootDocument.DefaultOFDDocument.PageDocs.Count}");
```

从流读取并保持调用方流打开：

```csharp
using OFDViewer.Parse;

using var input = File.OpenRead("sample.ofd");
using var reader = new OFDReader(input, leaveOpen: true);
var rootDocument = reader.ParseOFDDocument();
```

### 创建并写入 OFD 文档

```csharp
using OFDViewer.Parse;

var rootDocument = new OFDRootDocument();
rootDocument.DefaultOFDDocument.NewPageDoc();

var outputPath = Path.Combine(Environment.CurrentDirectory, "new-sample.ofd");
using var writer = new OFDWriter(outputPath);
writer.WriteDocument(rootDocument);
writer.Save();
```

### 渲染 OFD 页面

```csharp
using OFDViewer.Render;

using var renderer = new OfdRenderer("sample.ofd");
Console.WriteLine($"总页数：{renderer.PageCount}");
renderer.RenderPageToFile("page-1.png", pageIndex: 0);
```

## 七、运行测试

运行核心自动化测试：

```powershell
dotnet test OfdViewer.Test/OfdViewer.Tests.csproj --configuration Debug
```

运行指定测试类或测试方法：

```powershell
dotnet test OfdViewer.Test/OfdViewer.Tests.csproj --filter "FullyQualifiedName~OFDWriterTests"
```

测试必须使用仓库内夹具或临时目录，不得依赖开发机绝对路径和被忽略的 `OFD-File/` 目录。

## 八、开发约定

仓库级开发、测试、OFD 路径、渲染、电子签章和 Git 规则见 `AGENTS.md`。

提交 Pull Request 前应完成：

1. 运行与改动范围匹配的构建和测试。
2. 确认没有引入新的编译或分析器告警。
3. 为新增功能或缺陷修复补充自动化测试。
4. 更新受影响的公共 API 注释和文档。
5. 检查提交中不包含 `bin/`、`obj/`、`.vs/`、本机样例或其他忽略内容。

提交信息推荐使用 `<类型>(<范围>): <描述>`，例如：

```text
fix(OFD解析): 修复非标准目录下的页面定位
```

## 九、许可证与反馈

本项目采用 MIT 许可证，详情见根目录 `LICENSE` 文件。

MIT 许可证允许使用、复制、修改、发布、分发、再许可及商业使用本项目，但必须在软件副本或主要部分中保留原版权声明和许可证声明。软件按“原样”提供，不附带任何担保。

问题与建议请通过 GitHub Issues 提交：

https://github.com/LvYueMing/OfdViewer/issues
