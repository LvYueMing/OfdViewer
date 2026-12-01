using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Serialization;
using System.Xml;
using System.Xml.Schema;

namespace OFDViewer.Models.Extension.ExtensionItems
{
    /// <summary>
    /// 扩展数据元素
    /// </summary>
    public class Data : ExtensionItem, IXmlSerializable
    {
        /// <summary>
        /// 数据内容。简单内容为文本，带属性或子节点的内容为保存完整 Data 元素的 XML 节点。
        /// </summary>
        public object Content { get; set; }

        /// <summary>
        /// 使用扩展索引定义中的任意类型。
        /// </summary>
        public XmlSchema? GetSchema() => null;

        /// <summary>
        /// 读取 Data 元素的完整内容，保留自定义属性、子节点及其顺序。
        /// </summary>
        public void ReadXml(XmlReader reader)
        {
            var namespaces = (reader as IXmlNamespaceResolver)?.GetNamespacesInScope(XmlNamespaceScope.ExcludeXml);
            var document = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
            var element = (XmlElement)document.ReadNode(reader)!;
            if (!element.HasAttributes && element.ChildNodes.Cast<XmlNode>().All(node => node.NodeType == XmlNodeType.Text))
            {
                Content = element.InnerText;
                return;
            }

            // 重新序列化时附带原作用域的声明，保留属性值里使用的命名空间前缀。
            if (namespaces != null)
                foreach (var (prefix, uri) in namespaces)
                {
                    string declaration = prefix.Length == 0 ? "xmlns" : $"xmlns:{prefix}";
                    if (!element.HasAttribute(declaration)) element.SetAttribute(declaration, uri);
                }
            Content = element;
        }

        /// <summary>
        /// 将原始属性和子节点写回序列化器创建的 Data 元素。
        /// </summary>
        public void WriteXml(XmlWriter writer)
        {
            if (Content is XmlElement element)
            {
                foreach (XmlAttribute attribute in element.Attributes)
                    attribute.WriteTo(writer);
                foreach (XmlNode node in element.ChildNodes)
                    node.WriteTo(writer);
            }
            else if (Content != null)
            {
                writer.WriteValue(Content);
            }
        }
    }
}
