namespace Kotoba.Manga;

/// <summary>
/// Ports of the Pillow operations manga-ocr's preprocessing relies on, so the recognizer sees the
/// same pixels as the Python reference: RGB→L (ITU-R 601-2 luma with Pillow's fixed-point L24
/// macro) and Image.resize(BILINEAR) from Pillow's Resample.c (antialiasing separable filter,
/// 8-bit fixed-point coefficients with 22 precision bits, horizontal pass then vertical).
/// </summary>
public static class PilImage
{
    private const int PrecisionBits = 32 - 8 - 2;

    /// <summary>Pillow "L" from RGB bytes (interleaved R, G, B).</summary>
    public static byte[] ToLuma(ReadOnlySpan<byte> rgb, int width, int height)
    {
        var outp = new byte[width * height];
        for (int i = 0, p = 0; i < outp.Length; i++, p += 3)
            outp[i] = (byte)((rgb[p] * 19595 + rgb[p + 1] * 38470 + rgb[p + 2] * 7471 + 0x8000) >> 16);
        return outp;
    }

    private static double BilinearFilter(double x)
    {
        if (x < 0) x = -x;
        return x < 1 ? 1 - x : 0;
    }

    /// <summary>Resample.c precompute_coeffs + normalize_coeffs_8bpc.</summary>
    private static (int[] Bounds, int[] Coeffs, int KSize) Coeffs(int inSize, int outSize)
    {
        const double support0 = 1.0;
        var scale = (double)inSize / outSize;
        var filterscale = Math.Max(scale, 1.0);
        var support = support0 * filterscale;
        var ksize = (int)Math.Ceiling(support) * 2 + 1;
        var bounds = new int[outSize * 2];
        var kk = new double[outSize * ksize];
        for (var xx = 0; xx < outSize; xx++)
        {
            var center = (xx + 0.5) * scale;
            var ww = 0.0;
            var ss = 1.0 / filterscale;
            var xmin = (int)(center - support + 0.5);
            if (xmin < 0) xmin = 0;
            var xmax = (int)(center + support + 0.5);
            if (xmax > inSize) xmax = inSize;
            xmax -= xmin;
            for (var x = 0; x < xmax; x++)
            {
                var w = BilinearFilter((x + xmin - center + 0.5) * ss);
                kk[xx * ksize + x] = w;
                ww += w;
            }
            for (var x = 0; x < xmax; x++)
                if (ww != 0.0) kk[xx * ksize + x] /= ww;
            bounds[xx * 2] = xmin;
            bounds[xx * 2 + 1] = xmax;
        }
        var fixedK = new int[kk.Length];
        for (var i = 0; i < kk.Length; i++)
        {
            var v = kk[i] * (1 << PrecisionBits);
            fixedK[i] = v < 0 ? (int)(-0.5 + v) : (int)(0.5 + v);
        }
        return (bounds, fixedK, ksize);
    }

    private static byte Clip8(long v)
    {
        var x = v >> PrecisionBits;
        return x < 0 ? (byte)0 : x > 255 ? (byte)255 : (byte)x;
    }

    /// <summary>Single-channel 8-bit Image.resize((w, h), BILINEAR).</summary>
    public static byte[] ResizeBilinear(byte[] src, int inW, int inH, int outW, int outH)
    {
        var horiz = src;
        var hw = inW;
        if (outW != inW)
        {
            var (b, k, ks) = Coeffs(inW, outW);
            horiz = new byte[outW * inH];
            for (var y = 0; y < inH; y++)
            for (var xx = 0; xx < outW; xx++)
            {
                var xmin = b[xx * 2];
                var xmax = b[xx * 2 + 1];
                long ss = 1L << (PrecisionBits - 1);
                for (var x = 0; x < xmax; x++) ss += src[y * inW + x + xmin] * (long)k[xx * ks + x];
                horiz[y * outW + xx] = Clip8(ss);
            }
            hw = outW;
        }
        if (outH == inH) return horiz;
        var (vb, vk, vks) = Coeffs(inH, outH);
        var outp = new byte[hw * outH];
        for (var yy = 0; yy < outH; yy++)
        {
            var ymin = vb[yy * 2];
            var ymax = vb[yy * 2 + 1];
            for (var x = 0; x < hw; x++)
            {
                long ss = 1L << (PrecisionBits - 1);
                for (var y = 0; y < ymax; y++) ss += horiz[(y + ymin) * hw + x] * (long)vk[yy * vks + y];
                outp[yy * hw + x] = Clip8(ss);
            }
        }
        return outp;
    }
}
