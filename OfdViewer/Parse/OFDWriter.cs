
namespace OFDViewer.Parse
{
    /// <summary>
    /// OFD文件写入/创建类,仅负责将实体对象转换为.ofd物理文件
    /// 无任何读取/解析逻辑，实现IDisposable接口确保资源安全释放
    /// </summary>
    public class OFDWriter : IDisposable
    {
        /// <summary>
        /// OFD归档对象（只读，确保初始化后不可修改）
        /// </summary>
        private readonly OFDArchive _archive;

        /// <summary>
        /// 资源释放标记（线程安全的布尔标识）
        /// </summary>
        private bool _disposed = false;

        /// <summary>
        /// 归档是否已保存的标记，避免重复保存
        /// </summary>
        private bool _saved = false;


        #region 构造函数

        /// <summary>
        /// 初始化OFD写入器（文件路径重载，最常用场景：写入本地文件）
        /// </summary>
        /// <param name="filePath">输出OFD文件完整路径</param>
        /// <exception cref="ArgumentNullException">文件路径为空/空白时抛出</exception>
        /// <exception cref="DirectoryNotFoundException">输出目录不存在且无法自动创建时抛出</exception>
        public OFDWriter(string filePath)
        {
            // 严格参数校验,构造阶段的致命错误必须抛出
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentNullException(nameof(filePath), "OFD输出文件路径不能为空");

            try
            {
                // 确保输出目录存在，增强容错性
                string outputDir = Path.GetDirectoryName(filePath);
                if (!Directory.Exists(outputDir))
                {
                    Directory.CreateDirectory(outputDir);
                }

                // 初始化OFD归档（写入模式）
                _archive = OFDArchive.CreateFromFile(filePath);
            }
            catch (Exception ex) when (ex is not ArgumentNullException)
            {
                throw new DirectoryNotFoundException("无法创建OFD输出目录或初始化归档，请检查路径权限", ex);
            }
        }

        /// <summary>
        /// 初始化OFD写入器（流重载，支持内存流/网络流等自定义场景）
        /// </summary>
        /// <param name="stream">输出OFD文件流（需支持写入操作）</param>
        /// <param name="leaveOpen">是否保持流打开状态</param>
        /// <exception cref="ArgumentNullException">输入流为空时抛出</exception>
        /// <exception cref="ArgumentException">输入流不支持写入时抛出</exception>
        public OFDWriter(Stream stream, bool leaveOpen)
        {
            // 增强参数校验，构造阶段的致命错误必须抛出
            if (stream == null)
                throw new ArgumentNullException(nameof(stream), "OFD输出流不能为空");

            if (!stream.CanWrite)
                throw new ArgumentException("OFD输出流不支持写入操作，请提供可写的流", nameof(stream));

            // 初始化OFD归档（写入模式）
            _archive = OFDArchive.CreateFromStream(stream, leaveOpen: leaveOpen);
        }

        #endregion


        #region 核心写入方法

        /// <summary>
        /// 一键写入完整的OFD文档（直接传入OFDDocument对象，自动完成所有元数据写入）
        /// 写入完整 OFD 包。另存时还会保留未修改的 XML 原始字节，并补写附件正文等源条目。
        /// </summary>
        /// <param name="ofdDocument">待写入的完整OFD文档对象</param>
        /// <exception cref="ObjectDisposedException">对象已释放时抛出</exception>
        /// <exception cref="ArgumentNullException">OFD文档对象为空时抛出</exception>
        /// <exception cref="InvalidOperationException">写入过程中出现异常时抛出</exception>
        public void WriteDocument(OFDRootDocument ofdDocument)
        {
            // 资源状态校验 释放对象 ≠ 对象引用为空
            EnsureNotDisposed();

            // 参数有效性校验
            if (ofdDocument == null)
                throw new ArgumentNullException(nameof(ofdDocument), "待写入的OFD文档对象不能为空");
            if (ofdDocument.RootOfd == null)
                throw new ArgumentNullException(nameof(ofdDocument.RootOfd), "OFD文档的全局元数据(RootOFD)不能为空");
            if (ofdDocument.Docs == null || ofdDocument.Docs.Count == 0)
                throw new InvalidOperationException("OFD文档中无可用子文档，无法完成全量写入");

            // 旧版先写入 OFD.xml，再逐个写入子文档，源包中未纳入写出流程的条目容易遗漏。
            // 先按包内路径统一登记入口、子文档、页面和资源等条目，再集中写入目标归档。
            var parts = new PackageParts();
            parts.Add(ofdDocument);

            // 传入根文档，使另存时能复用未修改的 XML 原始字节，并补写附件正文等其他源条目。
            parts.WriteTo(_archive, ofdDocument);
        }

        /// <summary>
        /// 从本地文件读取资源文件（例如：Res/Image_{0}.png）
        /// </summary>
        /// <param name="resFilePath">资源文件路径</param>
        /// <returns>资源文件内容的字节数组，读取失败返回null</returns>
        /// <exception cref="InvalidOperationException">读取资源文件失败时抛出</exception>
        public static byte[] ReadResFile(string resFilePath)
        {
            if (string.IsNullOrWhiteSpace(resFilePath))
                return null;
            try
            {
                using var resFileStream = File.OpenRead(resFilePath);
                using var memoryStream = new MemoryStream();
                resFileStream.CopyTo(memoryStream);
                return memoryStream.ToArray();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"读取页面对象资源文件({resFilePath})失败，请检查文件路径是否正确", ex);
            }
        }


        /// <summary>
        /// 将OFD归档数据保存为物理文件（核心：完成最终的磁盘写入）
        /// 调用后所有写入的元数据才会真正持久化到.ofd文件中
        /// </summary>
        /// <exception cref="ObjectDisposedException">对象已释放时抛出</exception>
        /// <exception cref="InvalidOperationException">保存失败时抛出</exception>
        public void Save()
        {
            // 校验资源状态
            EnsureNotDisposed();

            // 避免重复保存
            if (_saved)
            {
                //Console.WriteLine("OFD归档已保存，无需重复操作");
                return;
            }

            try
            {
                // 调用OFDArchive的保存方法（关键！将内存数据刷入磁盘）
                _archive.Save();

                // 标记为已保存
                _saved = true;
                //Console.WriteLine("OFD归档保存成功，已生成物理文件");
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("保存OFD归档到物理文件失败，请检查文件路径权限或流状态", ex);
            }
        }
        #endregion

        #region 辅助方法

        private void EnsureNotDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(
                    nameof(OFDWriter),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] OFD写入器（{nameof(OFDWriter)}）已释放，无法执行写入操作");
            }
        }
        #endregion

        #region IDisposable实现（与OFDReader完全一致，规范资源释放）
        /// <summary>
        /// 受保护的释放方法，区分托管资源和非托管资源
        /// </summary>
        /// <param name="disposing">是否释放托管资源</param>
        protected virtual void Dispose(bool disposing)
        {
            // 双重校验，确保资源仅释放一次（线程安全）
            if (!_disposed)
            {
                if (disposing)
                {
                    // 释放托管资源：OFDArchive（实现IDisposable的托管对象）
                    _archive?.Dispose();
                }

                // 标记资源已释放
                _disposed = true;
            }
        }

        /// <summary>
        /// 手动释放资源（公共接口）
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// 析构函数：兜底释放资源，防止遗漏手动Dispose
        /// </summary>
        ~OFDWriter()
        {
            Dispose(false);
        }
        #endregion
    }
}
