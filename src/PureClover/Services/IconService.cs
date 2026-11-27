using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PureClover.Native;

namespace PureClover.Services;

internal sealed class IconService
{
    private readonly ConcurrentDictionary<string, ImageSource?> _cache = new(StringComparer.OrdinalIgnoreCase);
    private ImageSource? _genericFolderIcon;

    public ImageSource? GetGenericFolderIcon()
    {
        if (_genericFolderIcon != null) return _genericFolderIcon;

        var shfi = new NativeMethods.SHFILEINFO();
        uint flags = NativeMethods.SHGFI_ICON | NativeMethods.SHGFI_SMALLICON | NativeMethods.SHGFI_USEFILEATTRIBUTES;
        NativeMethods.SHGetFileInfo("folder", NativeMethods.FILE_ATTRIBUTE_DIRECTORY, ref shfi, (uint)Marshal.SizeOf(shfi), flags);
        _genericFolderIcon = HIconToImageSource(shfi.hIcon);
        return _genericFolderIcon;
    }

    public ImageSource? GetIconForPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return GetGenericFolderIcon();

        return _cache.GetOrAdd(path, p =>
        {
            var shfi = new NativeMethods.SHFILEINFO();
            uint flags = NativeMethods.SHGFI_ICON | NativeMethods.SHGFI_SMALLICON;
            IntPtr res = NativeMethods.SHGetFileInfo(p, 0, ref shfi, (uint)Marshal.SizeOf(shfi), flags);
            if (res != IntPtr.Zero && shfi.hIcon != IntPtr.Zero)
                return HIconToImageSource(shfi.hIcon);

            return GetGenericFolderIcon();
        });
    }

    public ImageSource? GetIconForPidl(IntPtr pidl, string fallbackPath)
    {
        if (pidl != IntPtr.Zero)
        {
            var shfi = new NativeMethods.SHFILEINFO();
            uint flags = NativeMethods.SHGFI_ICON | NativeMethods.SHGFI_SMALLICON | NativeMethods.SHGFI_PIDL;
            IntPtr res = NativeMethods.SHGetFileInfo(pidl, 0, ref shfi, (uint)Marshal.SizeOf(shfi), flags);
            if (res != IntPtr.Zero && shfi.hIcon != IntPtr.Zero)
            {
                var img = HIconToImageSource(shfi.hIcon);
                if (img != null) return img;
            }
        }
        return GetIconForPath(fallbackPath);
    }

    private static ImageSource? HIconToImageSource(IntPtr hIcon)
    {
        if (hIcon == IntPtr.Zero) return null;
        try
        {
            var src = Imaging.CreateBitmapSourceFromHIcon(
                hIcon,
                Int32Rect.Empty,
                // 保留系统按当前 DPI 给出的小图标像素尺寸，强制缩到 16px 在 125%/150% 缩放下会发虚
                BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch
        {
            return null;
        }
        finally
        {
            NativeMethods.DestroyIcon(hIcon);
        }
    }
}
