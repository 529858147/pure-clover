using System.Runtime.InteropServices;

namespace PureClover.Native;

internal static class ShellGuids
{
    public static readonly Guid CLSID_ExplorerBrowser = new("71F96385-DDD6-48D3-A0C1-AE06E8B055FB");
    public static readonly Guid IID_IShellItem = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");
    public static readonly Guid IID_IShellView = new("000214E3-0000-0000-C000-000000000046");
    public static readonly Guid IID_IFolderView = new("CDE725B0-CCC9-4519-917E-325D72FAB4CE");
    public static readonly Guid IID_IFolderView2 = new("1AF3A467-214F-4298-908E-06B03E0B39F9");
    public static readonly Guid IID_IShellItemArray = new("B63EA76D-1F85-456F-A19C-48159EFA858B");
    public static readonly Guid IID_IExplorerPaneVisibility = new("E07010EC-BC17-44C0-97B0-46C7C95B9EDC");

    public const string ThisPcParsingName = "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}";
    public const string QuickAccessParsingName = "shell:::{679f85cb-0220-4080-b29b-5540cc05aab6}";
    public const string RecycleBinParsingName = "::{645FF040-5081-101B-9F08-00AA002F954E}";
}

[Flags]
internal enum EXPLORER_BROWSER_OPTIONS : uint
{
    EBO_NONE = 0x00000000,
    EBO_NAVIGATEONCE = 0x00000001,
    EBO_SHOWFRAMES = 0x00000002,
    EBO_ALWAYSNAVIGATE = 0x00000004,
    EBO_NOTRAVELLOG = 0x00000008,
    EBO_NOWRAPPERWINDOW = 0x00000010,
    EBO_HTMLSHAREPOINTVIEW = 0x00000020,
    EBO_NOBORDER = 0x00000040,
    EBO_NOPERSISTVIEWSTATE = 0x00000080,
}

[Flags]
internal enum EXPLORER_BROWSER_FILL_FLAGS : uint
{
    EBF_NONE = 0x00000000,
    EBF_SELECTFROMDATAOBJECT = 0x00000100,
    EBF_NODROPTARGET = 0x00000200,
}

internal enum FOLDERVIEWMODE : uint
{
    FVM_AUTO = 0xFFFFFFFF,
    FVM_ICON = 1,
    FVM_SMALLICON = 2,
    FVM_LIST = 3,
    FVM_DETAILS = 4,
    FVM_THUMBNAIL = 5,
    FVM_TILE = 6,
    FVM_THUMBSTRIP = 7,
    FVM_CONTENT = 8,
}

[Flags]
internal enum FOLDERFLAGS : uint
{
    FWF_NONE = 0x00000000,
    FWF_AUTOARRANGE = 0x00000001,
    FWF_FULLROWSELECT = 0x00200000,
    FWF_NOCOLUMNHEADER = 0x00800000,
    FWF_NOHEADERINALLVIEWS = 0x01000000, // 只在“详细信息”视图显示列标题（与系统资源管理器一致）
    FWF_EXTENDEDTILES = 0x02000000,
}

[StructLayout(LayoutKind.Sequential)]
internal struct FOLDERSETTINGS
{
    public uint ViewMode;
    public uint fFlags;
}

internal enum SIGDN : uint
{
    NORMALDISPLAY = 0x00000000,
    PARENTRELATIVEPARSING = 0x80018001,
    DESKTOPABSOLUTEPARSING = 0x80028000,
    PARENTRELATIVEEDITING = 0x80031001,
    DESKTOPABSOLUTEEDITING = 0x8004C000,
    FILESYSPATH = 0x80058000,
    URL = 0x80068000,
}

internal static class SBSP
{
    public const uint DEFBROWSER = 0x0000;
    public const uint SAMEBROWSER = 0x0001;
    public const uint NEWBROWSER = 0x0002;
    public const uint DEFMODE = 0x0000;
    public const uint OPENMODE = 0x0010;
    public const uint EXPLOREMODE = 0x0020;
    public const uint ABSOLUTE = 0x0000;
    public const uint RELATIVE = 0x1000;
    public const uint PARENT = 0x2000;
    public const uint NAVIGATEBACK = 0x4000;
    public const uint NAVIGATEFORWARD = 0x8000;
    public const uint NOHISTORY = 0x10000000;
}

internal enum SVGIO : int
{
    SVGIO_BACKGROUND = 0x00000000,
    SVGIO_SELECTION = 0x00000001,
    SVGIO_ALLVIEW = 0x00000002,
    SVGIO_CHECKED = 0x00000003,
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
internal interface IShellItem
{
    [PreserveSig]
    int BindToHandler(IntPtr pbc, [In] ref Guid bhid, [In] ref Guid riid, out IntPtr ppv);

    [PreserveSig]
    int GetParent(out IShellItem ppsi);

    [PreserveSig]
    int GetDisplayName(SIGDN sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);

    [PreserveSig]
    int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);

    [PreserveSig]
    int Compare(IShellItem psi, uint hint, out int piOrder);
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("B63EA76D-1F85-456F-A19C-48159EFA858B")]
internal interface IShellItemArray
{
    [PreserveSig] int BindToHandler(IntPtr pbc, [In] ref Guid bhid, [In] ref Guid riid, out IntPtr ppvOut);
    [PreserveSig] int GetPropertyStore(int flags, [In] ref Guid riid, out IntPtr ppv);
    [PreserveSig] int GetPropertyDescriptionList(IntPtr keyType, [In] ref Guid riid, out IntPtr ppv);
    [PreserveSig] int GetAttributes(int AttribFlags, uint sfgaoMask, out uint psfgaoAttribs);
    [PreserveSig] int GetCount(out uint pdwNumItems);
    [PreserveSig] int GetItemAt(uint dwIndex, out IShellItem ppsi);
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("361BBDC7-E6EE-4E13-BE58-58E2240C810F")]
internal interface IExplorerBrowserEvents
{
    [PreserveSig] int OnNavigationPending(IntPtr pidlFolder);
    [PreserveSig] int OnViewCreated([MarshalAs(UnmanagedType.IUnknown)] object psv);
    [PreserveSig] int OnNavigationComplete(IntPtr pidlFolder);
    [PreserveSig] int OnNavigationFailed(IntPtr pidlFolder);
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("DFD3B6B5-C10C-4BE9-85F6-A66969F402F6")]
internal interface IExplorerBrowser
{
    [PreserveSig] int Initialize(IntPtr hwndParent, [In] ref NativeMethods.RECT prc, [In] ref FOLDERSETTINGS pfs);
    [PreserveSig] int Destroy();
    [PreserveSig] int SetRect(ref IntPtr phdwp, NativeMethods.RECT rcBrowser);
    [PreserveSig] int SetPropertyBag([MarshalAs(UnmanagedType.LPWStr)] string pszPropertyBag);
    [PreserveSig] int SetEmptyText([MarshalAs(UnmanagedType.LPWStr)] string pszEmptyText);
    [PreserveSig] int SetFolderSettings([In] ref FOLDERSETTINGS pfs);
    [PreserveSig] int Advise(IExplorerBrowserEvents psbe, out uint pdwCookie);
    [PreserveSig] int Unadvise(uint dwCookie);
    [PreserveSig] int SetOptions(EXPLORER_BROWSER_OPTIONS dwFlag);
    [PreserveSig] int GetOptions(out EXPLORER_BROWSER_OPTIONS pdwFlag);
    [PreserveSig] int BrowseToIDList(IntPtr pidl, uint uFlags);
    [PreserveSig] int BrowseToObject([MarshalAs(UnmanagedType.IUnknown)] object punk, uint uFlags);
    [PreserveSig] int FillFromObject([MarshalAs(UnmanagedType.IUnknown)] object? punk, EXPLORER_BROWSER_FILL_FLAGS dwFlags);
    [PreserveSig] int RemoveAll();
    [PreserveSig] int GetCurrentView([In] ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("000214E3-0000-0000-C000-000000000046")]
internal interface IShellView
{
    [PreserveSig] int GetWindow(out IntPtr phwnd);
    [PreserveSig] int ContextSensitiveHelp(bool fEnterMode);
    [PreserveSig] int TranslateAccelerator(IntPtr lpmsg);
    [PreserveSig] int EnableModeless(bool fEnable);
    [PreserveSig] int UIActivate(uint uState);
    [PreserveSig] int Refresh();
    [PreserveSig] int CreateViewWindow(IntPtr psvPrevious, IntPtr pfs, IntPtr psb, IntPtr prcView, out IntPtr phWnd);
    [PreserveSig] int DestroyViewWindow();
    [PreserveSig] int GetCurrentInfo(out FOLDERSETTINGS pfs);
    [PreserveSig] int AddPropertySheetPages(uint dwReserved, IntPtr pfn, IntPtr lparam);
    [PreserveSig] int SaveViewState();
    [PreserveSig] int SelectItem(IntPtr pidlItem, uint uFlags);
    [PreserveSig] int GetItemObject(uint uItem, [In] ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("CDE725B0-CCC9-4519-917E-325D72FAB4CE")]
internal interface IFolderView
{
    [PreserveSig] int GetCurrentViewMode(out uint pViewMode);
    [PreserveSig] int SetCurrentViewMode(uint ViewMode);
    [PreserveSig] int GetFolder([In] ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    [PreserveSig] int Item(int iItemIndex, out IntPtr ppidl);
    [PreserveSig] int ItemCount(uint uFlags, out int pcItems);
    [PreserveSig] int Items(uint uFlags, [In] ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    [PreserveSig] int GetSelectionMarkedItem(out int piItem);
    [PreserveSig] int GetFocusedItem(out int piItem);
    [PreserveSig] int GetItemPosition(IntPtr pidl, out NativeMethods.POINT ppt);
    [PreserveSig] int GetSpacing(ref NativeMethods.POINT ppt);
    [PreserveSig] int GetDefaultSpacing(out NativeMethods.POINT ppt);
    [PreserveSig] int GetAutoArrange();
    [PreserveSig] int SelectItem(int iItem, uint dwFlags);
    [PreserveSig] int SelectAndPositionItems(uint cidl, IntPtr apidl, IntPtr apt, uint dwFlags);
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("1AF3A467-214F-4298-908E-06B03E0B39F9")]
internal interface IFolderView2 : IFolderView
{
    // Inherited IFolderView methods must be redeclared in COM interface order
    [PreserveSig] new int GetCurrentViewMode(out uint pViewMode);
    [PreserveSig] new int SetCurrentViewMode(uint ViewMode);
    [PreserveSig] new int GetFolder([In] ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    [PreserveSig] new int Item(int iItemIndex, out IntPtr ppidl);
    [PreserveSig] new int ItemCount(uint uFlags, out int pcItems);
    [PreserveSig] new int Items(uint uFlags, [In] ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    [PreserveSig] new int GetSelectionMarkedItem(out int piItem);
    [PreserveSig] new int GetFocusedItem(out int piItem);
    [PreserveSig] new int GetItemPosition(IntPtr pidl, out NativeMethods.POINT ppt);
    [PreserveSig] new int GetSpacing(ref NativeMethods.POINT ppt);
    [PreserveSig] new int GetDefaultSpacing(out NativeMethods.POINT ppt);
    [PreserveSig] new int GetAutoArrange();
    [PreserveSig] new int SelectItem(int iItem, uint dwFlags);
    [PreserveSig] new int SelectAndPositionItems(uint cidl, IntPtr apidl, IntPtr apt, uint dwFlags);

    // IFolderView2 additions
    [PreserveSig] int SetGroupBy([In] ref PROPERTYKEY key, [MarshalAs(UnmanagedType.Bool)] bool fAscending);
    [PreserveSig] int GetGroupBy(out PROPERTYKEY pkey, [MarshalAs(UnmanagedType.Bool)] out bool pfAscending);
    [PreserveSig] int SetViewProperty(IntPtr pidl, IntPtr propkey, IntPtr propvar);
    [PreserveSig] int GetViewProperty(IntPtr pidl, IntPtr propkey, out IntPtr ppropvar);
    [PreserveSig] int SetTileViewProperties(IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string pszPropList);
    [PreserveSig] int SetExtendedTileViewProperties(IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string pszPropList);
    [PreserveSig] int SetText(int iType, [MarshalAs(UnmanagedType.LPWStr)] string pwszText);
    [PreserveSig] int SetCurrentFolderFlags(uint dwMask, uint dwFlags);
    [PreserveSig] int GetCurrentFolderFlags(out uint pdwFlags);
    [PreserveSig] int GetSortColumnCount(out int pcColumns);
    [PreserveSig] int SetSortColumns(IntPtr rgSortColumns, int cColumns);
    [PreserveSig] int GetSortColumns(IntPtr rgSortColumns, int cColumns);
    [PreserveSig] int GetItem(int iItem, [In] ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    [PreserveSig] int GetVisibleItem(int iStart, bool fPrevious, out int piItem);
    [PreserveSig] int GetSelectedItem(int iStart, out int piItem);
    [PreserveSig] int GetSelection(bool fNoneImpliesFolder, out IShellItemArray ppsia);
    [PreserveSig] int GetSelectionState(IntPtr pidl, out uint pdwFlags);
    [PreserveSig] int InvokeVerbOnSelection([MarshalAs(UnmanagedType.LPStr)] string? pszVerb);
    [PreserveSig] int SetViewModeAndIconSize(FOLDERVIEWMODE uViewMode, int iImageSize);
    [PreserveSig] int GetViewModeAndIconSize(out FOLDERVIEWMODE puViewMode, out int piImageSize);
}

/// <summary>
/// IExplorerBrowser 通过站点（SetSite）上的 IServiceProvider 询问各窗格的显示状态；
/// 不提供时 EBO_SHOWFRAMES 会连带显示 Win7 风格的“组织 / 新建文件夹”命令条。
/// </summary>
internal static class ExplorerPaneIds
{
    public static readonly Guid NavPane = new("CB316B22-25F7-42B8-8A09-540D23A43C2F");
    public static readonly Guid Commands = new("D9745868-CA5F-4A76-91CD-F5A129FBB076");
    public static readonly Guid CommandsOrganize = new("72E81700-E3EC-4660-BF24-3C3B7B648806");
    public static readonly Guid CommandsView = new("21F7C32D-EEAA-439B-BB51-37B96FD6A943");
    public static readonly Guid DetailsPane = new("43ABF98B-89B8-472D-B9CE-E69B8229F019");
    public static readonly Guid PreviewPane = new("893C63D1-45C8-4D17-BE19-223BE71BE365");
    public static readonly Guid QueryPane = new("65BCDE4F-4F07-4F27-83A7-1AFCA4DF7DDD");
    public static readonly Guid AdvQueryPane = new("B4E9DB8B-34BA-4C39-B5CC-16A1BD2C411C");
}

[Flags]
internal enum EXPLORERPANESTATE : uint
{
    EPS_DONTCARE = 0x0,
    EPS_DEFAULT_ON = 0x1,
    EPS_DEFAULT_OFF = 0x2,
    EPS_INITIALSTATE = 0x10000,
    EPS_FORCE = 0x20000,
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("E07010EC-BC17-44C0-97B0-46C7C95B9EDC")]
internal interface IExplorerPaneVisibility
{
    [PreserveSig] int GetPaneState([In] ref Guid ep, out EXPLORERPANESTATE peps);
}

/// <summary>COM 的 IServiceProvider（与 System.IServiceProvider 同名，单独命名避免冲突）。</summary>
[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("6D5140C1-7436-11CE-8034-00AA006009FA")]
internal interface IOleServiceProvider
{
    [PreserveSig] int QueryService([In] ref Guid guidService, [In] ref Guid riid, out IntPtr ppvObject);
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("FC4801A3-2BA9-11CF-A229-00AA003D7352")]
internal interface IObjectWithSite
{
    [PreserveSig] int SetSite([MarshalAs(UnmanagedType.IUnknown)] object? pUnkSite);
    [PreserveSig] int GetSite([In] ref Guid riid, out IntPtr ppvSite);
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("68284FAA-6A48-11D0-8C78-00C04FD918B4")]
internal interface IInputObject
{
    [PreserveSig] int UIActivateIO(bool fActivate, IntPtr pMsg);
    [PreserveSig] int HasFocusIO();
    [PreserveSig] int TranslateAcceleratorIO(IntPtr pMsg);
}

[StructLayout(LayoutKind.Sequential)]
internal struct PROPERTYKEY
{
    public Guid fmtid;
    public uint pid;

    public PROPERTYKEY(Guid fmtid, uint pid)
    {
        this.fmtid = fmtid;
        this.pid = pid;
    }

    public bool Matches(PROPERTYKEY other) => fmtid == other.fmtid && pid == other.pid;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SORTCOLUMN
{
    public PROPERTYKEY propkey;
    public int direction; // 1 升序，-1 降序
}

/// <summary>资源管理器“排序方式 / 分组依据”用到的系统属性（FMTID_Storage 等）。</summary>
internal static class PropertyKeys
{
    private static readonly Guid FmtidStorage = new("B725F130-47EF-101A-A5F1-02608C9EEBAC");

    public static readonly PROPERTYKEY None = new(Guid.Empty, 0);
    public static readonly PROPERTYKEY ItemNameDisplay = new(FmtidStorage, 10);
    public static readonly PROPERTYKEY DateModified = new(FmtidStorage, 14);
    public static readonly PROPERTYKEY ItemTypeText = new(FmtidStorage, 4);
    public static readonly PROPERTYKEY Size = new(FmtidStorage, 12);
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719")]
internal interface IContextMenu3
{
    [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
    [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
    [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);
    [PreserveSig] int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);
    [PreserveSig] int HandleMenuMsg2(uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr plResult);
}

[ComImport]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
[Guid("000214E4-0000-0000-C000-000000000046")]
internal interface IContextMenu
{
    [PreserveSig] int QueryContextMenu(IntPtr hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
    [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
    [PreserveSig] int GetCommandString(UIntPtr idCmd, uint uType, IntPtr pReserved, IntPtr pszName, uint cchMax);
}

[StructLayout(LayoutKind.Sequential)]
internal struct CMINVOKECOMMANDINFOEX
{
    public int cbSize;
    public uint fMask;
    public IntPtr hwnd;
    public IntPtr lpVerb;
    public IntPtr lpParameters;
    public IntPtr lpDirectory;
    public int nShow;
    public uint dwHotKey;
    public IntPtr hIcon;
    public IntPtr lpTitle;
    public IntPtr lpVerbW;
    public IntPtr lpParametersW;
    public IntPtr lpDirectoryW;
    public IntPtr lpTitleW;
    public NativeMethods.POINT ptInvoke;
}
