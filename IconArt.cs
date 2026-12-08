using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace WinLayoutKeeper;

/// <summary>
/// 전용 아이콘: 모니터 두 대(뒤쪽 회색, 앞쪽 파랑) 위에 창 블록 배치 + 주황색 "기억" 표시.
/// 외부 파일 없이 코드로 그려서 어떤 크기·배율에서도 선명하게 만든다.
/// </summary>
internal static class IconArt
{
    private static readonly Color Back = Color.FromArgb(0x5B, 0x67, 0x78);
    private static readonly Color Front = Color.FromArgb(0x1E, 0x6F, 0xD9);
    private static readonly Color Stand = Color.FromArgb(0x33, 0x3D, 0x4A);
    private static readonly Color Pin = Color.FromArgb(0xF5, 0x9E, 0x0B);

    public static Bitmap Draw(int size)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);
        float s = size / 32f; // 32x32 기준 좌표로 그린다.

        // 뒤쪽 모니터
        Fill(g, Back, 1 * s, 3 * s, 18 * s, 13 * s, 2 * s);
        // 앞쪽 모니터
        Fill(g, Front, 9 * s, 9 * s, 22 * s, 15 * s, 2.2f * s);
        // 받침대
        Fill(g, Stand, 18 * s, 24 * s, 4 * s, 3 * s, 0);
        Fill(g, Stand, 14 * s, 27 * s, 12 * s, 2.5f * s, 1.2f * s);
        // 화면 안의 창 배치 (흰 블록)
        using (var w = new SolidBrush(Color.FromArgb(235, 255, 255, 255)))
        {
            float x = 11.5f * s, y = 11.5f * s;
            if (size >= 24)
            {
                g.FillRectangle(w, x, y, 8 * s, 10 * s);
                g.FillRectangle(w, x + 9.5f * s, y, 7.5f * s, 4.3f * s);
                g.FillRectangle(w, x + 9.5f * s, y + 5.7f * s, 7.5f * s, 4.3f * s);
            }
            else
            {
                g.FillRectangle(w, x, y, 7 * s, 10 * s);
                g.FillRectangle(w, x + 9 * s, y, 8 * s, 10 * s);
            }
        }
        // 기억 표시 (주황 점)
        using (var p = new SolidBrush(Pin))
            g.FillEllipse(p, 22 * s, 1 * s, 9 * s, 9 * s);
        if (size >= 24)
            using (var pen = new Pen(Color.White, 1.6f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                g.DrawLines(pen, new[] { new PointF(24.2f * s, 5.6f * s), new PointF(26f * s, 7.3f * s), new PointF(28.8f * s, 3.8f * s) });
            }
        return bmp;
    }

    private static void Fill(Graphics g, Color c, float x, float y, float w, float h, float r)
    {
        using var b = new SolidBrush(c);
        if (r <= 0) { g.FillRectangle(b, x, y, w, h); return; }
        using var path = new GraphicsPath();
        float d = r * 2;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        g.FillPath(b, path);
    }

    /// <summary>트레이용 아이콘 (현재 배율에 맞는 크기).</summary>
    public static Icon CreateTrayIcon()
    {
        int size = SystemInformation.SmallIconSize.Width;
        using var bmp = Draw(size);
        IntPtr h = bmp.GetHicon();
        using var tmp = Icon.FromHandle(h);
        var icon = (Icon)tmp.Clone();
        DestroyIcon(h);
        return icon;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr h);

    /// <summary>exe용 .ico 파일 생성 (여러 크기를 PNG로 담는다).</summary>
    public static void WriteIco(string path)
    {
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 256 };
        var images = sizes.Select(sz =>
        {
            using var bmp = Draw(sz);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }).ToList();

        using var w = new BinaryWriter(File.Create(path));
        w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
            w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
            w.Write((byte)0); w.Write((byte)0);
            w.Write((short)1); w.Write((short)32);
            w.Write(images[i].Length); w.Write(offset);
            offset += images[i].Length;
        }
        foreach (var img in images) w.Write(img);
    }
}
