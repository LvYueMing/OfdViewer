using OFDViewer.Models.Attachment;
using OFDViewer.Parse;

namespace OfdViewer.WinForm.Controls;

/// <summary>
/// 提供附件提取和自定义标引导航。
/// </summary>
public partial class OfdViewerControl
{
    /// <summary>
    /// 创建附件菜单，打开时列出当前 OFD 包内可见的附件。
    /// </summary>
    private ToolStripDropDownButton CreateAttachmentMenu()
    {
        var menu = new ToolStripDropDownButton("附件");
        menu.DropDownOpening += (_, _) => PopulateMetadataMenu(menu, (doc, _, prefix) =>
        {
            foreach (var attachment in doc.GetAttachments().Where(entry => entry.Visible))
                menu.DropDownItems.Add(prefix + attachment.Name, null, (_, _) => ExtractAttachment(doc, attachment));
        }, "没有可见附件");
        return menu;
    }

    /// <summary>
    /// 创建标引菜单，显示标引名称和页码，选择后跳到图元所在页。
    /// </summary>
    private ToolStripDropDownButton CreateCustomTagMenu()
    {
        var menu = new ToolStripDropDownButton("标引");
        menu.DropDownOpening += (_, _) => PopulateMetadataMenu(menu, (doc, firstPage, prefix) =>
        {
            foreach (var tag in doc.GetCustomTags())
            {
                string name = tag.TypeID ?? tag.NameSpace ?? tag.FileLoc.Path;
                var group = new ToolStripMenuItem(prefix + (string.IsNullOrWhiteSpace(name) ? tag.FileLoc.Path : name));
                menu.DropDownItems.Add(group);
                try
                {
                    foreach (var (tagName, pageIndex, _) in doc.LocateCustomTagObjects(tag))
                    {
                        int page = firstPage + pageIndex;
                        group.DropDownItems.Add($"{tagName}（第 {page + 1} 页）", null, (_, _) => CurrentPage = page);
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException)
                {
                    group.DropDownItems.Add(new ToolStripMenuItem(ex.Message) { Enabled = false });
                }
                if (group.DropDownItems.Count == 0) group.Enabled = false;
            }
        }, "没有自定义标引");
        return menu;
    }

    /// <summary>
    /// 按文档顺序刷新菜单，并将文档内页码换算成整个包的页码。
    /// </summary>
    private void PopulateMetadataMenu(ToolStripDropDownButton menu, Action<OFDDocument, int, string> addItems, string emptyText)
    {
        while (menu.DropDownItems.Count > 0) menu.DropDownItems[0].Dispose();
        var docs = _ofdRenderer?.RootDocument.Docs;
        int firstPage = 0;
        for (int i = 0; i < (docs?.Count ?? 0); i++)
        {
            var doc = docs![i];
            string prefix = docs.Count > 1 ? $"文档 {i + 1} · " : string.Empty;
            try
            {
                addItems(doc, firstPage, prefix);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                menu.DropDownItems.Add(new ToolStripMenuItem(prefix + ex.Message) { Enabled = false });
            }
            firstPage += doc.PageDocs?.Count ?? 0;
        }
        if (menu.DropDownItems.Count == 0)
            menu.DropDownItems.Add(new ToolStripMenuItem(emptyText) { Enabled = false });
    }

    /// <summary>
    /// 将选中的附件原始字节保存到用户指定的文件。
    /// </summary>
    private void ExtractAttachment(OFDDocument doc, CT_Attachment attachment)
    {
        using var dialog = new SaveFileDialog
        {
            Title = "提取附件",
            FileName = Path.GetFileName(attachment.FileLoc.Path),
            Filter = "所有文件|*.*",
            AddExtension = false
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            using var input = doc.OpenAttachment(attachment);
            string temporary = Path.Combine(Path.GetDirectoryName(dialog.FileName)!, Path.GetRandomFileName());
            // 先写临时文件，完整复制成功后再替换目标。
            bool created = false;
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                {
                    created = true;
                    input.CopyTo(output);
                }
                File.Move(temporary, dialog.FileName, overwrite: true);
            }
            finally
            {
                if (created) File.Delete(temporary);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, "无法提取附件", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
