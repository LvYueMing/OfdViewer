using OFDViewer.Models.BaseStructure.MainEntry;
using OFDViewer.Models.BaseType;

namespace OFDViewer.Parse
{
    /// <summary>
    /// OFD根文档对象，对应整个OFD压缩包（ZIP容器）
    /// </summary>
    public class OFDRootDocument
    {
        /// <summary>
        /// OFD.xml 对应的全局元数据对象（文档根节点、版本、文档数量等核心信息）
        /// </summary>
        public RootOFD RootOfd { get; set; }

        /// <summary>
        /// 全局元数据文件路径（相对根目录，固定路径）
        /// </summary>
        public string RootOfdFile => Constants.Root_OfdFile;

        /// <summary>
        /// 当前OFD根目录路径
        /// "." 表示当前路径, ".." 表示父路径
        /// 约定:
        /// 1. "/"代表根节点;
        /// 2. 未显式指定时代表当前路径;
        /// 3. 路径区分大小写
        /// </summary>
        public string OFDRootDirectory => "/";

        /// <summary>
        /// 文档集合（对应 Doc_0、Doc_1... 子文档目录，有序存储）
        /// </summary>
        public List<OFDDocument> Docs { get; set; } = new List<OFDDocument>();

        /// <summary>
        /// 附件、标引正文等文件，键为相对于包根目录的路径。
        /// 旧写入器只写自己处理的模型和已加载的资源。另存时有了这份字典，就能把这些文件一并写回。新建文档时也可以往这里添加附件正文
        /// </summary>
        public Dictionary<string, byte[]> AdditionalFiles { get; } = new(StringComparer.Ordinal);
        // OFD.xml、页面描述等已解析 XML 文件的原始字节
        // 如果模型没有修改，另存时直接写回原始字节，保留原文件中的格式、注释等内容
        internal Dictionary<string, byte[]> OriginalXml { get; } = new(StringComparer.Ordinal);
        // 刚读取时，各 XML 模型重新序列化后的 SHA-256 摘要
        // 保存时用相同方式再算一次并比较。摘要相同，就可以使用 OriginalXml；摘要不同，就写出修改后的模型
        internal Dictionary<string, byte[]> OriginalModelHashes { get; } = new(StringComparer.Ordinal);
        // 仍然打开的原始 OFD 归档引用
        // OFD 归档引用	使用 detachFiles: false 时，资源可从源包按需读取，另存时也可以从源包复制原始条目。这种方式要求读取器保持打开
        internal OFDArchive SourceArchive { get; set; }

        public int DocCount => Docs.Count;

        /// <summary>
        /// 单文档快捷访问属性（默认获取第一个文档 DocIndex=0，适配绝大多数单文档场景）
        /// 简化操作：无需通过 Docs[0] 遍历，直接访问 DefaultDoc
        /// </summary>
        public OFDDocument DefaultOFDDocument
        {
            get
            {
                // 若文档集合为空，自动创建第一个文档（DocIndex=0，容错处理）
                if (Docs == null || Docs.Count == 0)
                {
                    NewDoc();
                }
                // 返回第一个文档（DocIndex=0，默认单文档）
                return Docs[0];
            }
        }

        /// <summary>
        /// 无参构造函数，初始化全局元数据对象，并自动创建第一个默认文档（DocIndex=0）
        /// </summary>
        public OFDRootDocument()
        {
            RootOfd = new RootOFD();
            // 自动初始化第一个文档（DocIndex=0），适配单文档默认场景
            NewDoc();
        }

        /// <summary>
        /// 添加新文档到OFD根文档，并自动同步文档序号
        /// </summary>
        /// <returns>新增的子文档对象</returns>
        public OFDDocument NewDoc()
        {
            // 自动生成文档序号（从0开始，基于现有文档数量自增）
            int newDocIndex = this.Docs.Count;
            var newDoc = new OFDDocument(newDocIndex);
            this.Docs.Add(newDoc);

            // 在OFD.xml中记录 文档根节点、版本、文档数量等核心信息
            var docBody = new DocBody();

            docBody.DocRoot = new ST_Loc(Constants.GetFilePath(Constants.Doc_DocumentFile, newDocIndex));
            this.RootOfd.DocBodies.Add(docBody);

            return newDoc;
        }
    }
}
