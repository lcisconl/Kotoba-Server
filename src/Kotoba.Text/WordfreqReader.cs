using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Kotoba.Text;

/// <summary>
/// Reads wordfreq's large_ja.msgpack.gz ("cBpack"): a MessagePack array whose first element is the
/// header map {format: "cB", version: 1} and element i+1 is the list of words in bin i, i.e. with
/// frequency 10^(−i/100). Zipf = log10(frequency per billion words) = 9 − i/100.
/// Keys are NFKC-normalized MeCab-IPADIC surface forms.
/// </summary>
public static class WordfreqReader
{
    public static IEnumerable<(string Word, double Zipf)> Read(string path)
    {
        byte[] data;
        using (var fs = File.OpenRead(path))
        using (var gz = new GZipStream(fs, CompressionMode.Decompress))
        using (var ms = new MemoryStream())
        {
            gz.CopyTo(ms);
            data = ms.ToArray();
        }
        var r = new Reader(data);
        var n = r.ReadArrayHeader();
        if (n < 1) yield break;
        r.Skip(); // header
        for (var bin = 0; bin < n - 1; bin++)
        {
            var count = r.ReadArrayHeader();
            var zipf = 9 - bin / 100.0;
            for (var k = 0; k < count; k++) yield return (r.ReadString(), zipf);
        }
    }

    private sealed class Reader(byte[] b)
    {
        private int _p;

        public int ReadArrayHeader()
        {
            var t = b[_p++];
            if ((t & 0xF0) == 0x90) return t & 0x0F;
            if (t == 0xDC) { var v = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(_p)); _p += 2; return v; }
            if (t == 0xDD) { var v = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(_p)); _p += 4; return checked((int)v); }
            throw new FormatException($"Expected msgpack array at {_p - 1}, got 0x{t:X2}");
        }

        public string ReadString()
        {
            var t = b[_p++];
            int len;
            if ((t & 0xE0) == 0xA0) len = t & 0x1F;
            else if (t == 0xD9) len = b[_p++];
            else if (t == 0xDA) { len = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(_p)); _p += 2; }
            else if (t == 0xDB) { len = checked((int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(_p))); _p += 4; }
            else throw new FormatException($"Expected msgpack str at {_p - 1}, got 0x{t:X2}");
            var s = Encoding.UTF8.GetString(b, _p, len);
            _p += len;
            return s;
        }

        public void Skip()
        {
            var t = b[_p++];
            switch (t)
            {
                case <= 0x7F or >= 0xE0: return; // fixint
                case >= 0x80 and <= 0x8F: for (var i = 0; i < (t & 0x0F) * 2; i++) Skip(); return; // fixmap
                case >= 0x90 and <= 0x9F: for (var i = 0; i < (t & 0x0F); i++) Skip(); return; // fixarray
                case >= 0xA0 and <= 0xBF: _p += t & 0x1F; return; // fixstr
                case 0xC0 or 0xC2 or 0xC3: return;
                case 0xCC or 0xD0: _p += 1; return;
                case 0xCD or 0xD1: _p += 2; return;
                case 0xCE or 0xD2 or 0xCA: _p += 4; return;
                case 0xCF or 0xD3 or 0xCB: _p += 8; return;
                case 0xD9: _p += 1 + b[_p]; return;
                case 0xDA: _p += 2 + BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(_p)); return;
                default: throw new FormatException($"Unsupported msgpack type 0x{t:X2}");
            }
        }
    }
}
