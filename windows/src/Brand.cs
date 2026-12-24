using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;

namespace AgentBridge
{
    // App mark: teal squircle, white bridge arch with two piers. Exe icon (tools\MakeIcon.cs) and tray.
    static class Brand
    {
        public static readonly Color Teal = Color.FromArgb(255, 13, 148, 136), Deep = Color.FromArgb(255, 15, 76, 92);

        public static Bitmap Draw(int size, Color? dot = null)
        {
            var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                float s = size;
                var box = new RectangleF(s * 0.03f, s * 0.03f, s * 0.94f, s * 0.94f);
                using (var path = Ink.Round(box, s * 0.24f))
                using (var fill = new LinearGradientBrush(box, Teal, Deep, 55f))
                    g.FillPath(fill, path);
                float w = Math.Max(1.6f, s * 0.085f);
                using (var pen = new Pen(Color.White, w) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                {
                    // Deck
                    float deck = s * 0.66f;
                    g.DrawLine(pen, s * 0.18f, deck, s * 0.82f, deck);
                    // Arch
                    g.DrawArc(pen, s * 0.24f, s * 0.30f, s * 0.52f, s * 0.60f, 180, 180);
                    // Piers
                    if (size >= 24)
                    {
                        pen.Width = w * 0.75f;
                        g.DrawLine(pen, s * 0.40f, s * 0.36f, s * 0.40f, deck);
                        g.DrawLine(pen, s * 0.60f, s * 0.36f, s * 0.60f, deck);
                    }
                }
                if (dot.HasValue)
                {
                    float r = s * 0.2f;
                    using (var b = new SolidBrush(dot.Value)) g.FillEllipse(b, s - r * 2 - s * 0.02f, s - r * 2 - s * 0.02f, r * 2, r * 2);
                }
            }
            return bmp;
        }

        // Multi-size .ico: 32-bit DIB entries, PNG for 256
        public static void WriteIco(string path, int[] sizes)
        {
            var pngs = new byte[sizes.Length][];
            for (int i = 0; i < sizes.Length; i++)
                using (var b = Draw(sizes[i]))
                using (var ms = new MemoryStream())
                {
                    if (sizes[i] >= 256) b.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    else Dib(b, new BinaryWriter(ms));
                    pngs[i] = ms.ToArray();
                }
            using (var f = new BinaryWriter(File.Create(path)))
            {
                f.Write((short)0);
                f.Write((short)1);
                f.Write((short)sizes.Length);
                int offset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    f.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                    f.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                    f.Write((byte)0);
                    f.Write((byte)0);
                    f.Write((short)1);
                    f.Write((short)32);
                    f.Write(pngs[i].Length);
                    f.Write(offset);
                    offset += pngs[i].Length;
                }
                foreach (var p in pngs) f.Write(p);
            }
        }

        // BITMAPINFOHEADER, straight-alpha BGRA rows bottom-up, AND mask
        static void Dib(Bitmap b, BinaryWriter o)
        {
            int w = b.Width, h = b.Height, maskRow = ((w + 31) / 32) * 4;
            o.Write(40); o.Write(w); o.Write(h * 2); o.Write((short)1); o.Write((short)32);
            o.Write(0); o.Write(w * h * 4 + maskRow * h); o.Write(0); o.Write(0); o.Write(0); o.Write(0);
            for (int y = h - 1; y >= 0; y--)
                for (int x = 0; x < w; x++)
                {
                    var c = b.GetPixel(x, y);
                    o.Write(c.B); o.Write(c.G); o.Write(c.R); o.Write(c.A);
                }
            for (int y = h - 1; y >= 0; y--)
            {
                var mask = new byte[maskRow];
                for (int x = 0; x < w; x++) if (b.GetPixel(x, y).A == 0) mask[x >> 3] |= (byte)(0x80 >> (x & 7));
                o.Write(mask);
            }
            o.Flush();
        }

        public static Icon Tray(Color? dot)
        {
            using (var b = Draw(32, dot)) return IconFile.From(b);
        }
    }
}
