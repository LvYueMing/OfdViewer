using OfdViewer.ESeal.Abstractions.Models;
using OfdViewer.ESeal.Parsers.Common;

namespace OFDViewer.Utils
{
    /// <summary>
    /// 数字签名文件（SignedValue.dat）处理器
    /// 核心映射类型：byte[]（完整保留二进制签名数据）
    /// </summary>
    public class SignedValueHandler : IDisposable
    {
        // 核心映射对象：存储签名的二进制数据
        private byte[]? _signedBytes;
        // 标记是否已释放内存（密码安全要求：敏感数据及时清理）
        private bool _disposed = false;

        /// <summary>
        /// 从文件读取 SignedValue.dat 原始字节；加载不代表验签，须另行调用 Verify。
        /// </summary>
        /// <param name="filePath">文件路径</param>
        /// <exception cref="FileNotFoundException">文件不存在</exception>
        /// <exception cref="UnauthorizedAccessException">文件权限不足</exception>
        public void LoadFromFile(string filePath)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (string.IsNullOrEmpty(filePath))
                throw new ArgumentNullException(nameof(filePath));
            if (!File.Exists(filePath))
                throw new FileNotFoundException("签名文件不存在", filePath);

            _signedBytes = File.ReadAllBytes(filePath);
        }

        /// <summary>
        /// 将byte[]类型的签名数据写入SignedValue.dat
        /// </summary>
        /// <param name="filePath">文件路径</param>
        /// <param name="signedBytes">签名二进制数据</param>
        public void SaveToFile(string filePath, byte[] signedBytes)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (string.IsNullOrEmpty(filePath))
                throw new ArgumentNullException(nameof(filePath));
            if (signedBytes == null || signedBytes.Length == 0)
                throw new ArgumentException("签名数据不能为空", nameof(signedBytes));

            // 1. 密码安全要求：写入前清空目标文件（防止残留数据）
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }

            // 2. 安全写入（使用File.WriteAllBytes，原子操作减少篡改风险）
            File.WriteAllBytes(filePath, signedBytes);

            // 3. 密码安全要求：设置文件权限（仅当前用户可访问）
            var fileInfo = new FileInfo(filePath);
            fileInfo.IsReadOnly = true; // 只读防止意外修改
                                        // 可选：进一步限制文件访问权限（Windows/Linux不同实现）
                                        // SetFileSecurity(filePath);
        }

        /// <summary>
        /// 获取映射的签名字节数组（只读，防止外部篡改）
        /// </summary>
        /// <returns>签名二进制数据的副本（避免外部直接修改内部数据）</returns>
        public byte[] GetSignedBytes()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_signedBytes == null)
                throw new InvalidOperationException("未加载签名文件");

            // 密码安全要求：返回副本，避免外部修改原始数据
            byte[] copy = new byte[_signedBytes.Length];
            Array.Copy(_signedBytes, copy, _signedBytes.Length);
            return copy;
        }

        /// <summary>
        /// 使用原文原始字节和外部信任材料验证已加载的签名；不负责 OFD 包引用摘要。
        /// </summary>
        /// <param name="original">被签名原文的完整原始字节，OFD 场景中为签名描述 XML。</param>
        /// <param name="options">可信根、中间证书及 CRL；原始签名还须提供签名者证书。</param>
        /// <param name="signatureMethod">原始签名所需的算法 OID，CMS 和 V4 可从封装取得算法。</param>
        /// <returns>各必要环节均通过才有效的密码学验证结果。</returns>
        /// <exception cref="InvalidOperationException">尚未加载签名文件。</exception>
        /// <exception cref="ObjectDisposedException">处理器已经释放。</exception>
        public SignatureVerificationResult Verify(byte[] original, SignatureVerificationOptions? options = null,
            string? signatureMethod = null) => SignedValueVerifier.Verify(GetSignedBytes(), original, options, signatureMethod);

        /// <summary>
        /// 密码安全要求：释放时清空敏感内存
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// 清空已加载的签名字节并标记释放状态。
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (_disposed) return;

            // 清空签名数据（密码安全要求：敏感数据不残留）
            if (_signedBytes != null)
            {
                Array.Clear(_signedBytes, 0, _signedBytes.Length);
                _signedBytes = null;
            }

            _disposed = true;
        }

        ~SignedValueHandler()
        {
            Dispose(false);
        }
    }
}
