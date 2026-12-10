using System;
using System.IO;
using System.Text;

// Reads a source file honoring its BOM; falls back to Latin1 (byte-preserving)
// for non-UTF-8 input so no bytes are ever lost in a round trip.
internal static class SourceTextReader
{
    internal static string ReadText(string path, out Encoding enc)
    {
        byte[] b = File.ReadAllBytes(path);
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF)
        { enc = new UTF8Encoding(true); return enc.GetString(b, 3, b.Length - 3); }
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE)
        { enc = new UnicodeEncoding(false, true); return enc.GetString(b, 2, b.Length - 2); }
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF)
        { enc = new UnicodeEncoding(true, true); return enc.GetString(b, 2, b.Length - 2); }
        try
        {
            enc = new UTF8Encoding(false, true);
            return enc.GetString(b);
        }
        catch (DecoderFallbackException)
        {
            enc = Encoding.Latin1;
            return enc.GetString(b);
        }
    }
}
