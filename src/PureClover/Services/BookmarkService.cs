using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PureClover.Models;

namespace PureClover.Services;

internal sealed class BookmarkService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true
    };

    private readonly IconService _iconService;
    public string BookmarksPath { get; }
    public BookmarkStore Store { get; private set; }

    public event EventHandler? BookmarksChanged;

    public static string LegacyCloverBookmarksPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Clover", "User Data", "Default", "Bookmarks");

    public BookmarkService(string dataDirectory, IconService iconService)
    {
        _iconService = iconService;
        BookmarksPath = Path.Combine(dataDirectory, "bookmarks.json");
        Store = Load();
        RefreshAllIcons(Store.BookmarkBar);
        RefreshAllIcons(Store.OtherBookmarks);
    }

    private BookmarkStore Load()
    {
        if (File.Exists(BookmarksPath))
        {
            try
            {
                string json = File.ReadAllText(BookmarksPath);
                var loaded = JsonSerializer.Deserialize<BookmarkStore>(json, JsonOpts);
                if (loaded != null) return loaded;
            }
            catch (JsonException ex)
            {
                // 书签文件损坏：留备份再回退到默认，避免下次保存把用户的书签彻底覆盖
                string backup = BookmarksPath + $".broken-{DateTime.Now:yyyyMMddHHmmss}";
                File.Copy(BookmarksPath, backup, overwrite: true);
                LogService.Error($"书签文件无法解析，已备份为 {backup}", ex);
            }
        }

        // 首次启动：若存在旧版 Clover 书签，自动读取用户的个人目录书签（严格过滤 http/https 推广链接）
        if (File.Exists(LegacyCloverBookmarksPath))
        {
            var imported = TryParseLegacyCloverBookmarks(LegacyCloverBookmarksPath);
            if (imported != null && (imported.BookmarkBar.Count > 0 || imported.OtherBookmarks.Count > 0))
            {
                Store = imported;
                // 立即存成 PureClover 自己的书签文件；之后不再依赖 Clover 的数据（卸载 Clover 会把它删掉）
                Save(notify: false);
                LogService.Info($"已从旧版 Clover 导入书签：书签栏 {imported.BookmarkBar.Count} 项，其他书签 {imported.OtherBookmarks.Count} 项，保存到 {BookmarksPath}（文件存在：{File.Exists(BookmarksPath)}）");
                return imported;
            }
        }

        var defaults = new BookmarkStore();
        AddDefaultIfExists(defaults.BookmarkBar, "桌面", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        AddDefaultIfExists(defaults.BookmarkBar, "文档", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        AddDefaultIfExists(defaults.BookmarkBar, "下载", downloads);
        return defaults;
    }

    private static void AddDefaultIfExists(ObservableCollection<BookmarkItem> target, string name, string path)
    {
        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            target.Add(new BookmarkItem { Name = name, Path = path, IsFolder = false });
    }

    public void Save(bool notify = true)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(BookmarksPath)!);
            // 先写临时文件再替换，替换时保留上一版为 .bak：写到一半断电或程序被结束也不会把书签写坏
            string tmp = BookmarksPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Store, JsonOpts), Encoding.UTF8);
            if (File.Exists(BookmarksPath))
                File.Replace(tmp, BookmarksPath, BookmarksPath + ".bak");
            else
                File.Move(tmp, BookmarksPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            LogService.Error("保存书签失败", ex);
        }
        if (notify) BookmarksChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RefreshAllIcons(IEnumerable<BookmarkItem> items)
    {
        foreach (var item in items)
        {
            item.Icon = item.IsFolder
                ? _iconService.GetGenericFolderIcon()
                : _iconService.GetIconForPath(item.Path);
            if (item.Children.Count > 0)
                RefreshAllIcons(item.Children);
        }
    }

    public BookmarkItem? FindByPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string norm = NormalizeComparePath(path);
        return FindRecursive(Store.BookmarkBar, norm) ?? FindRecursive(Store.OtherBookmarks, norm);
    }

    private static BookmarkItem? FindRecursive(IEnumerable<BookmarkItem> list, string norm)
    {
        foreach (var item in list)
        {
            if (!item.IsFolder && string.Equals(NormalizeComparePath(item.Path), norm, StringComparison.OrdinalIgnoreCase))
                return item;
            if (item.Children.Count > 0)
            {
                var found = FindRecursive(item.Children, norm);
                if (found != null) return found;
            }
        }
        return null;
    }

    public BookmarkItem AddBookmark(string name, string path, ObservableCollection<BookmarkItem>? container = null)
    {
        var target = container ?? Store.BookmarkBar;
        var item = new BookmarkItem
        {
            Name = string.IsNullOrWhiteSpace(name) ? Path.GetFileName(path.TrimEnd('\\')) : name.Trim(),
            Path = path.Trim(),
            IsFolder = false,
            Icon = _iconService.GetIconForPath(path)
        };
        if (string.IsNullOrWhiteSpace(item.Name)) item.Name = item.Path;
        target.Add(item);
        Save();
        return item;
    }

    public BookmarkItem AddFolder(string name, ObservableCollection<BookmarkItem>? container = null)
    {
        var target = container ?? Store.BookmarkBar;
        var item = new BookmarkItem
        {
            Name = string.IsNullOrWhiteSpace(name) ? "新建文件夹" : name.Trim(),
            IsFolder = true,
            Icon = _iconService.GetGenericFolderIcon()
        };
        target.Add(item);
        Save();
        return item;
    }

    /// <summary>
    /// 对应 Clover 快捷键 Ctrl+Shift+D：将当前所有打开的标签页一键保存为一个书签文件夹。
    /// </summary>
    public BookmarkItem AddAllTabsAsFolder(string folderName, IEnumerable<(string Title, string Path)> tabs)
    {
        var folder = new BookmarkItem
        {
            Name = string.IsNullOrWhiteSpace(folderName) ? $"标签组 {DateTime.Now:MM-dd HH:mm}" : folderName.Trim(),
            IsFolder = true,
            Icon = _iconService.GetGenericFolderIcon()
        };
        foreach (var (title, path) in tabs)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            folder.Children.Add(new BookmarkItem
            {
                Name = string.IsNullOrWhiteSpace(title) ? path : title,
                Path = path,
                IsFolder = false,
                Icon = _iconService.GetIconForPath(path)
            });
        }
        Store.BookmarkBar.Add(folder);
        Save();
        return folder;
    }

    public bool RemoveBookmark(BookmarkItem target)
    {
        bool removed = RemoveRecursive(Store.BookmarkBar, target) || RemoveRecursive(Store.OtherBookmarks, target);
        if (removed) Save();
        return removed;
    }

    private static bool RemoveRecursive(ObservableCollection<BookmarkItem> list, BookmarkItem target)
    {
        if (list.Remove(target)) return true;
        foreach (var item in list)
        {
            if (item.Children.Count > 0 && RemoveRecursive(item.Children, target))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 导出为 Netscape / Chrome / Clover 兼容的 HTML 书签文件（完整对应原版“将书签导出到 HTML 文件”）。
    /// </summary>
    public void ExportToHtml(string filePath)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE NETSCAPE-Bookmark-file-1>");
        sb.AppendLine("<!-- PureClover Exported Bookmarks -->");
        sb.AppendLine("<META HTTP-EQUIV=\"Content-Type\" CONTENT=\"text/html; charset=UTF-8\">");
        sb.AppendLine("<TITLE>Bookmarks</TITLE>");
        sb.AppendLine("<H1>Bookmarks</H1>");
        sb.AppendLine("<DL><p>");
        sb.AppendLine("    <DT><H3 PERSONAL_TOOLBAR_FOLDER=\"true\">书签栏</H3>");
        sb.AppendLine("    <DL><p>");
        AppendHtmlItems(sb, Store.BookmarkBar, "        ");
        sb.AppendLine("    </DL><p>");

        if (Store.OtherBookmarks.Count > 0)
        {
            sb.AppendLine("    <DT><H3>其他书签</H3>");
            sb.AppendLine("    <DL><p>");
            AppendHtmlItems(sb, Store.OtherBookmarks, "        ");
            sb.AppendLine("    </DL><p>");
        }

        sb.AppendLine("</DL><p>");
        File.WriteAllText(filePath, sb.ToString(), Encoding.UTF8);
    }

    private static void AppendHtmlItems(StringBuilder sb, IEnumerable<BookmarkItem> items, string indent)
    {
        foreach (var item in items)
        {
            string encName = WebUtility.HtmlEncode(item.Name);
            if (item.IsFolder)
            {
                sb.AppendLine($"{indent}<DT><H3>{encName}</H3>");
                sb.AppendLine($"{indent}<DL><p>");
                AppendHtmlItems(sb, item.Children, indent + "    ");
                sb.AppendLine($"{indent}</DL><p>");
            }
            else
            {
                string href = ConvertPathToFileUrl(item.Path);
                sb.AppendLine($"{indent}<DT><A HREF=\"{WebUtility.HtmlEncode(href)}\">{encName}</A>");
            }
        }
    }

    /// <summary>
    /// 从 HTML 书签文件导入（兼容原版 Clover / Chrome 导出的 Netscape Bookmark HTML，自动过滤 http/https 推广链接）。
    /// </summary>
    public int ImportFromHtml(string filePath)
    {
        string html = File.ReadAllText(filePath, Encoding.UTF8);
        var rootList = new ObservableCollection<BookmarkItem>();
        var stack = new Stack<ObservableCollection<BookmarkItem>>();
        stack.Push(rootList);

        var tokenRegex = new Regex(
            @"<H3[^>]*>(?<folder>.*?)</H3>|<A[^>]*HREF=""(?<href>[^""]*)""[^>]*>(?<title>.*?)</A>|</DL>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);

        BookmarkItem? pendingFolder = null;
        foreach (Match m in tokenRegex.Matches(html))
        {
            if (m.Value.StartsWith("</DL", StringComparison.OrdinalIgnoreCase))
            {
                if (stack.Count > 1) stack.Pop();
                pendingFolder = null;
                continue;
            }

            if (m.Groups["folder"].Success)
            {
                string fname = WebUtility.HtmlDecode(m.Groups["folder"].Value.Trim());
                if (fname.Equals("书签栏", StringComparison.OrdinalIgnoreCase) ||
                    fname.Equals("Bookmarks Bar", StringComparison.OrdinalIgnoreCase))
                {
                    // 顶层书签栏容器直接展平合并
                    continue;
                }
                pendingFolder = new BookmarkItem { Name = fname, IsFolder = true };
                stack.Peek().Add(pendingFolder);
                stack.Push(pendingFolder.Children);
            }
            else if (m.Groups["href"].Success)
            {
                string href = WebUtility.HtmlDecode(m.Groups["href"].Value.Trim());
                string title = WebUtility.HtmlDecode(m.Groups["title"].Value.Trim());
                if (href.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    href.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    continue;

                string localPath = ConvertCloverUrlToPath(href);
                if (!string.IsNullOrWhiteSpace(localPath))
                {
                    stack.Peek().Add(new BookmarkItem
                    {
                        Name = string.IsNullOrWhiteSpace(title) ? localPath : title,
                        Path = localPath,
                        IsFolder = false
                    });
                }
            }
        }

        int added = MergeInto(Store.BookmarkBar, rootList);
        if (added > 0)
        {
            RefreshAllIcons(Store.BookmarkBar);
            RefreshAllIcons(Store.OtherBookmarks);
            Save();
        }
        return added;
    }

    public int ImportFromFile(string filePath)
    {
        string ext = Path.GetExtension(filePath);
        if (ext.Equals(".html", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".htm", StringComparison.OrdinalIgnoreCase))
            return ImportFromHtml(filePath);

        int count = 0;
        try
        {
            string content = File.ReadAllText(filePath, Encoding.UTF8);
            if (content.TrimStart().StartsWith('<'))
                return ImportFromHtml(filePath);

            using var doc = JsonDocument.Parse(content);
            if (doc.RootElement.TryGetProperty("roots", out _))
            {
                var parsed = TryParseLegacyCloverBookmarks(filePath);
                if (parsed != null)
                {
                    count += MergeInto(Store.BookmarkBar, parsed.BookmarkBar);
                    count += MergeInto(Store.OtherBookmarks, parsed.OtherBookmarks);
                }
            }
            else
            {
                var store = JsonSerializer.Deserialize<BookmarkStore>(content, JsonOpts);
                if (store != null)
                {
                    count += MergeInto(Store.BookmarkBar, store.BookmarkBar);
                    count += MergeInto(Store.OtherBookmarks, store.OtherBookmarks);
                }
            }
        }
        catch { return 0; }

        if (count > 0)
        {
            RefreshAllIcons(Store.BookmarkBar);
            RefreshAllIcons(Store.OtherBookmarks);
            Save();
        }
        return count;
    }

    public void ExportToJson(string filePath)
    {
        File.WriteAllText(filePath, JsonSerializer.Serialize(Store, JsonOpts), Encoding.UTF8);
    }

    private static int MergeInto(ObservableCollection<BookmarkItem> dest, ObservableCollection<BookmarkItem> src)
    {
        int added = 0;
        foreach (var item in src)
        {
            if (!item.IsFolder && dest.Any(x => !x.IsFolder && string.Equals(NormalizeComparePath(x.Path), NormalizeComparePath(item.Path), StringComparison.OrdinalIgnoreCase)))
                continue;
            dest.Add(item);
            added++;
        }
        return added;
    }

    public static BookmarkStore? TryParseLegacyCloverBookmarks(string filePath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(filePath));
            if (!doc.RootElement.TryGetProperty("roots", out var roots))
                return null;

            var store = new BookmarkStore();
            if (roots.TryGetProperty("bookmark_bar", out var bar) && bar.TryGetProperty("children", out var barChildren))
                ParseCloverChildren(barChildren, store.BookmarkBar);

            if (roots.TryGetProperty("other", out var other) && other.TryGetProperty("children", out var otherChildren))
                ParseCloverChildren(otherChildren, store.OtherBookmarks);

            return store;
        }
        catch
        {
            return null;
        }
    }

    private static void ParseCloverChildren(JsonElement children, ObservableCollection<BookmarkItem> target)
    {
        if (children.ValueKind != JsonValueKind.Array) return;
        foreach (var el in children.EnumerateArray())
        {
            string type = el.TryGetProperty("type", out var tp) ? tp.GetString() ?? "" : "";
            string name = el.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "";

            if (type.Equals("folder", StringComparison.OrdinalIgnoreCase))
            {
                var folder = new BookmarkItem { Name = name, IsFolder = true };
                if (el.TryGetProperty("children", out var sub))
                    ParseCloverChildren(sub, folder.Children);
                target.Add(folder);
            }
            else if (type.Equals("url", StringComparison.OrdinalIgnoreCase))
            {
                string rawUrl = el.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                if (rawUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    rawUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    continue;

                string localPath = ConvertCloverUrlToPath(rawUrl);
                if (!string.IsNullOrWhiteSpace(localPath))
                {
                    target.Add(new BookmarkItem
                    {
                        Name = string.IsNullOrWhiteSpace(name) ? localPath : name,
                        Path = localPath,
                        IsFolder = false
                    });
                }
            }
        }
    }

    private static string ConvertPathToFileUrl(string path)
    {
        if (Path.IsPathRooted(path))
        {
            try { return new Uri(path).AbsoluteUri; }
            catch { return "file:///" + path.Replace('\\', '/'); }
        }
        return path;
    }

    private static string ConvertCloverUrlToPath(string rawUrl)
    {
        if (rawUrl.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
        {
            try { return new Uri(rawUrl).LocalPath; }
            catch { return Uri.UnescapeDataString(rawUrl[8..]).Replace('/', '\\'); }
        }
        return rawUrl;
    }

    private static string NormalizeComparePath(string path) => path.Trim().TrimEnd('\\');
}
