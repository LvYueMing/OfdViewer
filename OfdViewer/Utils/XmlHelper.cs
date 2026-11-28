using System.Reflection;
using System.Text;
using System.Xml;
using System.Xml.Serialization;

namespace OFDViewer.Utils
{
    /// <summary>
    /// XML序列化辅助类
    /// </summary>
    public static class XmlHelper
    {
        private static readonly XmlWriterSettings DefaultSettings = new XmlWriterSettings
        {
            Indent = true, // 控制缩进格式
            OmitXmlDeclaration = false,// 省略 XML 声明（<?xml version="1.0" encoding="utf-8"?>）
            Encoding = Encoding.UTF8, // 设置编码格式
            NamespaceHandling = NamespaceHandling.OmitDuplicates // 禁止生成 xsi 和 xsd 命名空间声明
        };

        /// <summary>
        /// 从文件反序列化
        /// </summary>
        public static T DeserializeFromFile<T>(string filePath, bool validateAfterDeserialize = false) where T : class
        {
            if (!File.Exists(filePath))
                throw new FileNotFoundException("XML 文件不存在", filePath);

            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                return DeserializeFromStream<T>(fs, validateAfterDeserialize);
            }
            catch (XmlRequiredValidationException ex)
            {
                // 必填项校验失败，直接抛出原始异常，保持语义清晰
                throw;
            }
            catch (Exception ex)
            {
                // 其他异常统一包装为 InvalidOperationException，保留原始异常链
                throw new InvalidOperationException($"XML反序列化失败：{ex.Message}", ex);
            }
        }

        /// <summary>
        /// 从字符串反序列化
        /// </summary>
        public static T DeserializeFromString<T>(string xmlStr, bool validateAfterDeserialize = false) where T : class
        {
            if (string.IsNullOrWhiteSpace(xmlStr))
                throw new ArgumentNullException(nameof(xmlStr), "XML 字符串不能为空");

            try
            {
                using var sr = new StringReader(xmlStr);
                var serializer = new XmlSerializer(typeof(T));

                T obj = (T)serializer.Deserialize(sr);

                // 反序列化后校验必填项（确保XML中包含所有必填项）
                if (validateAfterDeserialize)
                {
                    XmlRequiredValidator.Validate(obj);
                }

                return obj;
            }
            catch (XmlRequiredValidationException ex)
            {
                // 必填项校验失败，直接抛出原始异常，保持语义清晰
                throw;
            }
            catch (Exception ex)
            {
                // 其他异常统一包装为 InvalidOperationException，保留原始异常链
                throw new InvalidOperationException($"XML反序列化失败：{ex.Message}", ex);
            }
        }

        /// <summary>
        /// 从流反序列化
        /// </summary>
        public static T DeserializeFromStream<T>(Stream stream, bool validateAfterDeserialize = false) where T : class
        {
            if (stream == null)
                throw new ArgumentNullException(nameof(stream), "输入流不能为空");

            try
            {
                var serializer = new XmlSerializer(typeof(T));
                T obj = (T)serializer.Deserialize(stream);

                // 反序列化后校验必填项（确保XML中包含所有必填项）
                if (validateAfterDeserialize)
                {
                    XmlRequiredValidator.Validate(obj);
                }

                return obj;
            }
            catch (XmlRequiredValidationException ex)
            {
                // 必填项校验失败，直接抛出原始异常，保持语义清晰
                throw;
            }
            catch (Exception ex)
            {
                // 其他异常统一包装为 InvalidOperationException，保留原始异常链
                throw new InvalidOperationException($"XML反序列化失败：{ex.Message}", ex);
            }
        }

        /// <summary>
        /// 序列化到文件
        /// </summary>
        public static void SerializeToFile<T>(T obj, string filePath) where T : class
        {
            // 校验参数（避免空引用）
            if (obj == null)
                throw new ArgumentNullException(nameof(obj), "序列化对象obj不能为空！");
            if (string.IsNullOrEmpty(filePath))
                throw new ArgumentException("文件路径不能为空", nameof(filePath));
                
            try
            {
                // 创建目录（避免路径不存在）
                var directory = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write);
                SerializeToStream(obj, fs);
            }
            catch (XmlRequiredValidationException ex)
            {
                // 必填项校验失败，直接抛出原始异常，保持语义清晰
                throw;
            }
            catch (Exception ex)
            {
                // 其他异常统一包装为 InvalidOperationException，保留原始异常链
                throw new InvalidOperationException($"XML序列化失败：{ex.Message}", ex);
            }
        }

        /// <summary>
        /// 校验模型的必填项后，将模型序列化为 XML 并写入指定流。
        /// </summary>
        /// <typeparam name="T">要序列化的模型类型。</typeparam>
        /// <param name="obj">要序列化的模型对象。</param>
        /// <param name="stream">接收 XML 内容的输出流。</param>
        public static void SerializeToStream<T>(T obj, Stream stream) where T : class
            => SerializeToStream(obj, stream, validate: true);

        /// <summary>
        /// 将模型序列化为 XML 并写入指定流，可控制是否校验模型的必填项。
        /// </summary>
        /// <typeparam name="T">要序列化的模型类型。</typeparam>
        /// <param name="obj">要序列化的模型对象。</param>
        /// <param name="stream">接收 XML 内容的输出流。</param>
        /// <param name="validate">
        /// 为 true 时校验模型的必填项。为 false 时跳过该校验，可用于生成另存时比对模型变化所需的 XML。
        /// </param>
        internal static void SerializeToStream<T>(T obj, Stream stream, bool validate) where T : class
        {
            // 校验参数
            if (obj == null)
                throw new ArgumentNullException(typeof(T).FullName, "序列化对象obj不能为空！");
            if (stream == null)
                throw new ArgumentNullException(typeof(T).FullName, "输出流stream不能为空！");

            try
            {
                // 先校验XML必填项
                if (validate) XmlRequiredValidator.Validate<T>(obj);

                var serializer = new XmlSerializer(typeof(T));
                using var writer = XmlWriter.Create(stream, DefaultSettings);

                // 创建 XmlSerializerNamespaces 并添加命名空间前缀
                var ns = new XmlSerializerNamespaces();

                // 检查类型是否有 XmlRootAttribute
                var xmlRootAttr = typeof(T).GetCustomAttribute<XmlRootAttribute>();
                if (xmlRootAttr != null && !string.IsNullOrEmpty(xmlRootAttr.Namespace))
                {
                    // 使用 XmlRootAttribute 中定义的命名空间和指定前缀
                    ns.Add(Constants.OFD_VALUE, xmlRootAttr.Namespace);
                }
                else
                {
                    // 如果没有 XmlRootAttribute，使用默认命名空间
                    ns.Add(Constants.OFD_VALUE, Constants.OFD_NAMESPACE_URI);
                }

                serializer.Serialize(writer, obj, ns);
            }
            catch (XmlRequiredValidationException ex)
            {
                // 必填项校验失败，直接抛出原始异常，保持语义清晰
                throw;
            }
            catch (Exception ex)
            {
                // 其他异常统一包装为 InvalidOperationException，保留原始异常链
                throw new InvalidOperationException($"XML序列化失败：{ex.Message}", ex);
            }
        }

        /// <summary>
        /// 序列化到字符串
        /// </summary>
        public static string SerializeToString<T>(T obj) where T : class
        {
            // 校验参数
            if (obj == null)
                throw new ArgumentNullException(nameof(obj));

            try
            {
                // 先校验XML必填项
                XmlRequiredValidator.Validate<T>(obj);

                using var sw = new StringWriter();
                var serializer = new XmlSerializer(typeof(T));
                using var writer = XmlWriter.Create(sw, DefaultSettings);

                // 创建 XmlSerializerNamespaces 并添加命名空间前缀
                var ns = new XmlSerializerNamespaces();

                // 检查类型是否有 XmlRootAttribute
                var xmlRootAttr = typeof(T).GetCustomAttribute<XmlRootAttribute>();
                if (xmlRootAttr != null && !string.IsNullOrEmpty(xmlRootAttr.Namespace))
                {
                    // 使用 XmlRootAttribute 中定义的命名空间和指定前缀
                    ns.Add(Constants.OFD_VALUE, xmlRootAttr.Namespace);
                }
                else
                {
                    // 如果没有 XmlRootAttribute，使用默认命名空间
                    ns.Add(Constants.OFD_VALUE, Constants.OFD_NAMESPACE_URI);
                }
                serializer.Serialize(writer, obj, ns);
                return sw.ToString();
            }
            catch (XmlRequiredValidationException ex)
            {
                // 必填项校验失败，直接抛出原始异常，保持语义清晰
                throw;
            }
            catch (Exception ex)
            {
                // 其他异常统一包装为 InvalidOperationException，保留原始异常链
                throw new InvalidOperationException($"XML序列化失败：{ex.Message}", ex);
            }
        }
    }
}
