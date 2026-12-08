# Draws the 小年桌面 icon at every size Windows asks for and packs them into one .ico.
# Usage: pwsh tools\make-icon.ps1   → src\DeskZones\Assets\DeskZones.ico (+ tools\icon-preview.png)
param([string]$Out = (Join-Path $PSScriptRoot "..\src\DeskZones\Assets\DeskZones.ico"))

Add-Type -AssemblyName System.Drawing
$refs = "System.Drawing", "System.Drawing.Primitives", "System.Drawing.Common", "System.Collections", "System.Private.Windows.GdiPlus", "System.Private.Windows.Core", "System.Runtime", "System.Memory"
Add-Type -ReferencedAssemblies $refs -TypeDefinition @"
using System; using System.IO; using System.Collections.Generic;
using System.Drawing; using System.Drawing.Drawing2D; using System.Drawing.Imaging;

public static class DzIcon
{
    // superellipse |x|^5 + |y|^5 = 1: the soft "squircle" outline
    static GraphicsPath Squircle(float x, float y, float d)
    {
        var p = new GraphicsPath();
        var pts = new List<PointF>();
        float r = d / 2, cx = x + r, cy = y + r;
        for (int i = 0; i < 360; i++)
        {
            double t = i * Math.PI / 180, c = Math.Cos(t), s = Math.Sin(t);
            pts.Add(new PointF(cx + r * (float)(Math.Sign(c) * Math.Pow(Math.Abs(c), 0.4)),
                               cy + r * (float)(Math.Sign(s) * Math.Pow(Math.Abs(s), 0.4))));
        }
        p.AddPolygon(pts.ToArray());
        return p;
    }

    static GraphicsPath Round(float x, float y, float w, float h, float r)
    {
        var p = new GraphicsPath();
        r = Math.Min(r, Math.Min(w, h) / 2);
        if (r <= 0.01f) { p.AddRectangle(new RectangleF(x, y, w, h)); return p; }
        float d = r * 2;
        p.AddArc(x, y, d, d, 180, 90); p.AddArc(x + w - d, y, d, d, 270, 90);
        p.AddArc(x + w - d, y + h - d, d, d, 0, 90); p.AddArc(x, y + h - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static Bitmap Draw(int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        bool small = size <= 32;
        float m = size >= 48 ? size * 0.06f : size >= 24 ? 1 : 0; // margin around the tile
        float d = size - 2 * m;

        // tile: blue, a touch lighter at the top-left
        using (var tile = Squircle(m, m, d))
        using (var brush = new LinearGradientBrush(new PointF(m, m), new PointF(m + d, m + d),
                   Color.FromArgb(74, 158, 255), Color.FromArgb(37, 99, 235)))
            g.FillPath(brush, tile);

        // three zones: one tall on the left, two stacked on the right
        float pad = d * 0.22f, gap = Math.Max(1, d * 0.075f), rad = Math.Max(small ? 0.8f : 1, d * 0.07f);
        float a = m + pad, b = m + d - pad;
        float split = a + (b - a - gap) * 0.54f;     // left column a little wider
        float mid = a + (b - a - gap) / 2;
        if (small)
        {
            a = (float)Math.Round(a); b = (float)Math.Round(b);
            gap = Math.Max(1, (float)Math.Round(gap));
            split = (float)Math.Round(split); mid = (float)Math.Round(mid);
        }
        using var white = new SolidBrush(Color.White);
        using var soft = new SolidBrush(Color.FromArgb(170, 255, 255, 255));
        using (var p = Round(a, a, split - a, b - a, rad)) g.FillPath(white, p);
        using (var p = Round(split + gap, a, b - split - gap, mid - a, rad)) g.FillPath(white, p);
        using (var p = Round(split + gap, mid + gap, b - split - gap, b - mid - gap, rad)) g.FillPath(soft, p);
        return bmp;
    }

    /// <summary>ICO with 32-bit BMP frames (read by everything) and a PNG frame at 256.</summary>
    public static void Save(string path, int[] sizes)
    {
        var frames = new List<byte[]>();
        foreach (var s in sizes)
        {
            using var bmp = Draw(s);
            using var ms = new MemoryStream();
            if (s >= 256) { bmp.Save(ms, ImageFormat.Png); frames.Add(ms.ToArray()); continue; }
            var w = new BinaryWriter(ms);
            w.Write(40); w.Write(s); w.Write(s * 2); w.Write((short)1); w.Write((short)32);
            w.Write(0); w.Write(0); w.Write(0); w.Write(0); w.Write(0); w.Write(0);
            for (int y = s - 1; y >= 0; y--)
                for (int x = 0; x < s; x++) { var c = bmp.GetPixel(x, y); w.Write(c.B); w.Write(c.G); w.Write(c.R); w.Write(c.A); }
            int maskRow = ((s + 31) / 32) * 4;
            w.Write(new byte[maskRow * s]); // alpha does the masking
            frames.Add(ms.ToArray());
        }
        using var f = new BinaryWriter(File.Create(path));
        f.Write((short)0); f.Write((short)1); f.Write((short)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            int s = sizes[i];
            f.Write((byte)(s >= 256 ? 0 : s)); f.Write((byte)(s >= 256 ? 0 : s));
            f.Write((byte)0); f.Write((byte)0); f.Write((short)1); f.Write((short)32);
            f.Write(frames[i].Length); f.Write(offset);
            offset += frames[i].Length;
        }
        foreach (var fr in frames) f.Write(fr);
    }

    public static void Preview(string path, int[] sizes)
    {
        int w = 20; foreach (var s in sizes) w += s + 20;
        using var bmp = new Bitmap(w, 2 * 276, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.FillRectangle(Brushes.White, 0, 0, w, 276);
        g.FillRectangle(new SolidBrush(Color.FromArgb(32, 32, 32)), 0, 276, w, 276);
        int x = 20;
        foreach (var s in sizes)
        {
            using var b = Draw(s);
            g.DrawImageUnscaled(b, x, 138 - s / 2);
            g.DrawImageUnscaled(b, x, 276 + 138 - s / 2);
            x += s + 20;
        }
        bmp.Save(path, ImageFormat.Png);
    }
}
"@

$sizes = 16, 20, 24, 28, 32, 40, 48, 64, 96, 128, 256
$Out = [IO.Path]::GetFullPath($Out)
New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
[DzIcon]::Save($Out, [int[]]$sizes)
[DzIcon]::Preview((Join-Path $PSScriptRoot "icon-preview.png"), [int[]]$sizes)
"wrote $Out"


