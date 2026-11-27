<#
.SYNOPSIS
  生成 PureClover 程序图标（src/PureClover/Assets/PureClover.ico）及效果预览图。

  设计：圆角方形深绿色底 + 白色四叶草实心剪影（四片心形叶朝上下左右，在中心相接，茎从右下的叶缝伸出）。
  每个尺寸单独绘制：小尺寸叶瓣收窄，保证叶片之间的缝隙至少约 1 像素；20px 以下不画茎；32px 及以上底色加轻微渐变。
  图标文件内各尺寸以 PNG 存储（Windows Vista 起支持）。

.EXAMPLE
  pwsh -File tools/generate-icon.ps1
#>
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, WindowsBase, PresentationFramework
$refs = @(
    [System.Windows.Media.Visual].Assembly.Location,
    [System.Windows.DependencyObject].Assembly.Location,
    [System.Windows.Window].Assembly.Location,
    [System.Xaml.XamlReader].Assembly.Location
)
Add-Type -ReferencedAssemblies $refs -TypeDefinition @"
using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

public static class CloverIcon
{
    static readonly Color TileTop = Color.FromRgb(0x2F, 0xA8, 0x4F);
    static readonly Color TileBottom = Color.FromRgb(0x1E, 0x7E, 0x3A);

    public static BitmapSource Render(int s)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            double inset = Math.Max(0.5, s * 0.04);
            double radius = s * 0.22;
            var tile = new Rect(inset, inset, s - 2 * inset, s - 2 * inset);
            Brush tileBrush = s >= 32
                ? (Brush)new LinearGradientBrush(TileTop, TileBottom, 90)
                : new SolidColorBrush(Color.FromRgb(0x25, 0x93, 0x45));
            dc.DrawRoundedRectangle(tileBrush, null, tile, radius, radius);

            double c = s / 2.0;
            double u = tile.Width;               // 以底板边长为单位
            Geometry clover = HeartClover(c, u, s);
            dc.DrawGeometry(Brushes.White, null, clover);

            if (s >= 24)
            {
                // 茎：从中心沿右下方的叶缝弯出
                var stem = new PathGeometry();
                var fig = new PathFigure { StartPoint = new Point(c, c) };
                fig.Segments.Add(new QuadraticBezierSegment(new Point(c + u * 0.20, c + u * 0.16), new Point(c + u * 0.30, c + u * 0.36), true));
                stem.Figures.Add(fig);
                var pen = new Pen(Brushes.White, Math.Max(1.5, u * 0.055)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                dc.DrawGeometry(null, pen, stem);
            }
        }
        var bmp = new RenderTargetBitmap(s, s, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(dv);
        bmp.Freeze();
        return bmp;
    }

    // 四片心形叶，叶尖在中心相接，分别朝上、右、下、左
    static Geometry HeartClover(double c, double u, int s)
    {
        Geometry all = Geometry.Empty;
        for (int i = 0; i < 4; i++)
        {
            var leaf = HeartLeaf(u, s);
            var tg = new TransformGroup();
            tg.Children.Add(new RotateTransform(90 * i));
            tg.Children.Add(new TranslateTransform(c, c));
            leaf.Transform = tg;
            all = Geometry.Combine(all, leaf, GeometryCombineMode.Union, null);
        }
        return all;
    }

    // 叶尖在原点、向 -Y 方向长出的心形。叶瓣两侧离相邻叶的分界线（45°）留出缝隙：小尺寸按像素留得更宽
    static Geometry HeartLeaf(double u, int s)
    {
        bool small = s <= 24;
        double r = u * (small ? 0.098 : 0.108);   // 叶瓣半径
        double a = u * (small ? 0.072 : 0.080);   // 叶瓣圆心左右偏移
        double b = u * (small ? 0.255 : 0.262);   // 叶瓣圆心到叶尖的距离
        var lobes = Geometry.Combine(
            new EllipseGeometry(new Point(-a, -b), r, r),
            new EllipseGeometry(new Point(a, -b), r, r),
            GeometryCombineMode.Union, null);
        var wedge = new StreamGeometry();
        using (var ctx = wedge.Open())
        {
            ctx.BeginFigure(new Point(0, 0), true, true);
            ctx.LineTo(new Point(-a - r * 0.92, -b + r * 0.40), true, false);
            ctx.LineTo(new Point(a + r * 0.92, -b + r * 0.40), true, false);
        }
        return Geometry.Combine(lobes, wedge, GeometryCombineMode.Union, null);
    }

    public static byte[] Png(BitmapSource src)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    public static void WriteIco(string path, int[] sizes)
    {
        var images = new byte[sizes.Length][];
        for (int i = 0; i < sizes.Length; i++) images[i] = Png(Render(sizes[i]));
        using var fs = File.Create(path);
        using var w = new BinaryWriter(fs);
        w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            int s = sizes[i];
            w.Write((byte)(s >= 256 ? 0 : s)); w.Write((byte)(s >= 256 ? 0 : s));
            w.Write((byte)0); w.Write((byte)0);
            w.Write((short)1); w.Write((short)32);
            w.Write(images[i].Length); w.Write(offset);
            offset += images[i].Length;
        }
        foreach (var img in images) w.Write(img);
    }

    // 预览：各尺寸按实际像素分别放在深色（任务栏）与浅色（标题栏）背景上
    public static void WritePreview(string path, int[] sizes)
    {
        int pad = 12, width = pad, height = 0;
        foreach (var s in sizes) { width += s + pad; height = Math.Max(height, s); }
        int rowH = height + 2 * pad;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20)), null, new Rect(0, 0, width, rowH));
            dc.DrawRectangle(Brushes.White, null, new Rect(0, rowH, width, rowH));
            int x = pad;
            foreach (var s in sizes)
            {
                var img = Render(s);
                dc.DrawImage(img, new Rect(x, pad + (height - s), s, s));
                dc.DrawImage(img, new Rect(x, rowH + pad + (height - s), s, s));
                x += s + pad;
            }
        }
        var bmp = new RenderTargetBitmap(width, rowH * 2, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(dv);
        File.WriteAllBytes(path, Png(bmp));
    }
}
"@

$root = Split-Path $PSScriptRoot -Parent
$ico = Join-Path $root 'src\PureClover\Assets\PureClover.ico'
[CloverIcon]::WriteIco($ico, [int[]](16, 20, 24, 32, 40, 48, 64, 256))
$preview = Join-Path $PSScriptRoot 'icon-preview.png'
[CloverIcon]::WritePreview($preview, [int[]](16, 20, 24, 32, 48, 64))
"已生成：$ico"
"预览图：$preview"
