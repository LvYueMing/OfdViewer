using OFDViewer.Parse;
using OFDViewer.Render.Abstractions;

namespace OFDViewer.Render.Implementation
{
    /// <summary>
    /// 资源管理器实现类
    /// 封装OFD文档资源的获取逻辑
    /// </summary>
    public class ResourceManager : IResourceManager
    {
        private readonly OFDDocument _document;
        private readonly int _pageId;
        internal uint? TemplateId { get; }


        /// <summary>
        /// 为普通页面创建资源管理器。
        /// </summary>
        /// <param name="document">OFD文档对象</param>
        /// <param name="pageId">页面 ID，用于查找当前页面的资源。</param>
        public ResourceManager(OFDDocument document, int pageId) : this(document, pageId, null) { }

        /// <summary>
        /// 创建资源管理器。指定模板 ID 时按模板查找资源，否则按页面查找。
        /// </summary>
        /// <param name="document">资源所属的 OFD 文档。</param>
        /// <param name="pageId">当前页面的 ID。</param>
        /// <param name="templateId">当前模板的 ID。普通页面渲染时传入 null。</param>
        /// <exception cref="ArgumentNullException">document 为空时抛出。</exception>
        internal ResourceManager(OFDDocument document, int pageId, uint? templateId)
        {
            _document = document ?? throw new ArgumentNullException(nameof(document));
            _pageId = pageId;
            TemplateId = templateId;
        }

        /// <summary>
        /// 泛型版本：获取指定类型的资源
        /// </summary>
        /// <typeparam name="T">资源类型（OFDFont、ColorSpace、DrawParam等）</typeparam>
        /// <param name="resourceId">资源ID</param>
        /// <returns>指定类型的资源对象，如果未找到返回default(T)</returns>
        public T GetResource<T>(string resourceId)
        {
            return TemplateId.HasValue ? GetTemplateResource<T>(resourceId) : _document.GetResource<T>(_pageId, resourceId);
        }

        /// <summary>
        /// 泛型版本：获取指定类型的模版资源
        /// </summary>
        /// <typeparam name="T">资源类型（OFDFont、ColorSpace、DrawParam等）</typeparam>
        /// <param name="resourceId">资源ID</param>
        /// <returns>指定类型的资源对象，如果未找到返回default(T)</returns>
        public T GetTemplateResource<T>(string resourceId)
        {
            return TemplateId.HasValue
                ? _document.GetTemplateResource<T>((int)TemplateId.Value, resourceId)
                : default;
        }

        /// <summary>
        /// 获取资源文件内容
        /// </summary>
        /// <param name="filePath">文件路径</param>
        /// <returns>资源文件内容，如果未找到返回null</returns>
        public byte[] GetResourceFile(string filePath)
        {
            return TemplateId.HasValue
                ? _document.GetTemplateResourceFile((int)TemplateId.Value, filePath)
                : _document.GetResourceFile(_pageId, filePath);
        }

        /// <summary>
        /// 获取指定索引的模版页对象
        /// </summary>
        /// <param name="templateIndex">模版页索引</param>
        /// <returns>模版页对象，如果未找到返回null</returns>
        public object GetTemplatePage(uint templateId)
        {
            return _document.GetTemplatePage(templateId);
        }
    }
}
