namespace ScreenshotPathClip;

/// <summary>
/// Draws the tray icon procedurally (no image assets): a rounded square with snip "crop corners"
/// and a text bar in the middle. Blue when on, slate gray when off.
/// </summary>
internal static unsafe class Icons
{
    const uint OnColor = 0x2563EB;   // blue
    const uint OffColor = 0x64748B;  // slate

    /// <summary>Returns size*size BGRA pixels, top-down, straight (non-premultiplied) alpha.</summary>
    public static uint[] Render(int size, bool on)
    {
        const int SS = 4; // supersampling per axis
        uint bg = on ? OnColor : OffColor;
        var px = new uint[size * size];
        double radius = 0.22, t = 0.09, a = 0.22, arm = 0.18;

        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            int bgHits = 0, glyphHits = 0;
            for (int sy = 0; sy < SS; sy++)
            for (int sx = 0; sx < SS; sx++)
            {
                double u = (x + (sx + 0.5) / SS) / size;
                double v = (y + (sy + 0.5) / SS) / size;
                if (!InRoundedRect(u, v, radius)) continue;
                bgHits++;

                // crop corners: mirror into the top-left quadrant and test one "L"
                double mu = u < 0.5 ? u : 1 - u, mv = v < 0.5 ? v : 1 - v;
                bool corner = (mu >= a && mu <= a + arm && mv >= a && mv <= a + t)
                           || (mu >= a && mu <= a + t && mv >= a && mv <= a + arm);
                bool bar = u >= 0.36 && u <= 0.64 && Math.Abs(v - 0.5) <= t / 2;
                if (corner || bar) glyphHits++;
            }
            if (bgHits == 0) continue;
            double g = (double)glyphHits / bgHits;
            uint r = Mix((bg >> 16) & 0xFF, g), gr = Mix((bg >> 8) & 0xFF, g), b = Mix(bg & 0xFF, g);
            uint alpha = (uint)Math.Round(255.0 * bgHits / (SS * SS));
            px[y * size + x] = (alpha << 24) | (r << 16) | (gr << 8) | b;
        }
        return px;

        static uint Mix(uint c, double toWhite) => (uint)Math.Round(c + (255 - c) * toWhite);
    }

    static bool InRoundedRect(double u, double v, double r)
    {
        const double inset = 0.03;
        double half = 0.5 - inset;
        double qx = Math.Abs(u - 0.5) - (half - r), qy = Math.Abs(v - 0.5) - (half - r);
        double ox = Math.Max(qx, 0), oy = Math.Max(qy, 0);
        return Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0) <= r;
    }

    public static nint CreateHIcon(int size, bool on)
    {
        var pixels = Render(size, on);
        var bmi = new Native.BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(Native.BITMAPINFOHEADER),
            biWidth = size,
            biHeight = -size, // top-down
            biPlanes = 1,
            biBitCount = 32,
        };
        void* bits;
        nint color = Native.CreateDIBSection(0, &bmi, 0, &bits, 0, 0);
        fixed (uint* src = pixels) Buffer.MemoryCopy(src, bits, pixels.Length * 4, pixels.Length * 4);
        nint mask = Native.CreateBitmap(size, size, 1, 1, null);
        var info = new Native.ICONINFO { fIcon = 1, hbmColor = color, hbmMask = mask };
        nint icon = Native.CreateIconIndirect(&info);
        Native.DeleteObject(color);
        Native.DeleteObject(mask);
        return icon;
    }

    /// <summary>Writes a multi-size .ico (used once at build time for the .exe icon: --write-icon app.ico).</summary>
    public static void WriteIco(string path)
    {
        int[] sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];
        var images = new List<byte[]>();
        foreach (int s in sizes)
        {
            var px = Render(s, on: true);
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            int maskStride = ((s + 31) / 32) * 4;
            w.Write(40); w.Write(s); w.Write(s * 2); w.Write((short)1); w.Write((short)32);
            w.Write(0); w.Write(s * s * 4 + maskStride * s); w.Write(0); w.Write(0); w.Write(0); w.Write(0);
            for (int y = s - 1; y >= 0; y--) for (int x = 0; x < s; x++) w.Write(px[y * s + x]); // bottom-up
            w.Write(new byte[maskStride * s]); // AND mask: all zero, alpha channel does the work
            images.Add(ms.ToArray());
        }
        using var f = new BinaryWriter(File.Create(path));
        f.Write((short)0); f.Write((short)1); f.Write((short)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            int s = sizes[i];
            f.Write((byte)(s >= 256 ? 0 : s)); f.Write((byte)(s >= 256 ? 0 : s));
            f.Write((byte)0); f.Write((byte)0); f.Write((short)1); f.Write((short)32);
            f.Write(images[i].Length); f.Write(offset);
            offset += images[i].Length;
        }
        foreach (var img in images) f.Write(img);
    }
}
