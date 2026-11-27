# PureClover

100% 离线纯净自研的 Windows 资源管理器多标签与书签栏工具（复刻 Clover 核心体验，彻底去除推广、广告、遥测上报、后台服务与系统 DLL 注入）。

## 纯净安全特性

- **零联网**：全项目不引用任何 HTTP/Socket 网络库，无任何外联请求。
- **零外部 NuGet 依赖**：纯 `.NET 9 WPF` + Windows 原生 Shell COM（`IExplorerBrowser`）与 Win32 API，支持完全离线编译与逐行代码审计。
- **零 DLL 注入 / 零后台服务**：不向 `explorer.exe` 注入 BHO，不注册系统服务；所有设置与书签以明文 JSON 存储在 `%LOCALAPPDATA%\PureClover\`。

## 复刻核心功能

- **顶部标签栏**：新建（`Ctrl+T`）、关闭（`Ctrl+W` / 中键 / 可选双击）、恢复关闭（`Ctrl+Shift+T`）、滚轮切换、拖拽排序、固定标签、重启恢复会话、完整右键菜单。
- **顶部书签栏**：一键收藏（`Ctrl+D`）、显示/隐藏（`Ctrl+Shift+B`）、文件夹分组、拖拽添加文件夹、中键新标签打开、**一键导入旧版 Clover `Bookmarks`（自动跳过所有 http/https 推广链接）**。
- **原生 Windows Explorer 内核**：通过 `IExplorerBrowser` 完整保留原生右键菜单、第三方 Shell 扩展（压缩软件/Git 等）、缩略图、拖放、左侧导航栏与虚拟目录（此电脑/回收站/网络共享）。
- **资源管理器功能区（Ribbon）**：复刻 Win10「文件 / 主页 / 共享 / 查看」，默认折叠、双击选项卡或 `Ctrl+F1` 固定展开；复制/剪切/粘贴/复制路径/移动到/复制到/删除/重命名/新建文件夹/新建项目/属性/全选/反选、压缩/打印/共享、导航/预览/详细信息窗格（`Alt+P` / `Alt+Shift+P`）、布局、排序、分组、显示扩展名/隐藏项目/项目复选框，全部调用 Shell 原生动词。
- **原生地址栏与搜索**：面包屑显示系统名称、分隔箭头列出子文件夹、点击空白全选路径、历史位置下拉、最近浏览位置、输入路径自动补全；搜索结果直接显示在文件列表中（Windows 原生搜索），清空即返回原目录。
- **效率工具**：`Ctrl+P` 快速跳转（已打开标签 / 书签 / 常用目录 / 最近位置，按常用度排序）；`Ctrl+Shift+C` 复制路径（另有带引号、正斜杠、仅名称格式）；终端列表可加入 VS Code、Cursor、IntelliJ IDEA 等外部工具，选中文件夹时用该文件夹打开；所有窗口的标签每 30 秒自动保存；关闭窗口后继续在后台运行（托盘图标可选），配合 Win+E 秒开。
- **双栏与工作区**：`Ctrl+\` 在同一窗口左右分屏（点哪栏操作哪栏，“移动到 / 复制到”首项即另一栏）；工作区可把一组标签存成名字，一键在新窗口打开、追加或替换；最近关闭的 25 个标签可从列表恢复（本次运行内连同前进后退历史）；拖动分离、合并、复制标签页都会带上浏览历史。
- **拖放到标签**：把文件拖到标签上复制/移动（同盘移动、跨盘复制，Ctrl/Shift 切换），悬停片刻自动切换到该标签。
- **顺手手势与工具**：空白处双击返回上级、中键点击文件夹新标签打开、交互式面包屑地址栏（`Alt+D` / `Ctrl+L`）、鼠标侧键前进/后退、视图切换、在此处打开 PowerShell、浅色/深色/跟随系统主题。
- **可选无注入窗口接管**：通过 Windows 原生 `Shell.Application` COM 轻量监听新打开的文件夹窗口并自动转为 PureClover 标签（默认关闭，可在设置或状态栏一键开关）。

## 构建与发布

**GitHub Actions 自动打包**（`.github/workflows/build.yml`）：推送到 `main` 后在 Actions 页面的构建记录里下载产物；推送 `v*` 标签（如 `git tag v1.3.0; git push origin v1.3.0`）时自动创建 Release，附两个压缩包：

- `PureClover-<版本>-win-x64.zip`：约 0.6 MB，需要本机已装 .NET 9 Desktop Runtime；
- `PureClover-<版本>-win-x64-standalone.zip`：约 60 MB，自带运行时，解压即用。

本地安装到固定目录并创建开始菜单快捷方式：`.\publish.ps1`（默认 `D:\soft\pure-clover`）。


```powershell
# 编译调试版
dotnet build

# 发布为单文件可执行程序（体积小，需要本机已装 .NET 9 Desktop Runtime）
dotnet publish src/PureClover/PureClover.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```
