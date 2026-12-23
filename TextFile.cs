using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Olive;

/// <summary>Reads and writes text while keeping a file's encoding and line endings.</summary>
public sealed class TextFile
{
    static readonly UTF8Encoding Utf8 = new(false, true);

    Encoding _encoding = Utf8;
    bool _unixNewlines;

    public static (TextFile Format, string Text) Read(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        Encoding? encoding = DetectBom(bytes);
        string text;
        if (encoding != null)
        {
            int bom = encoding.GetPreamble().Length;
            text = encoding.GetString(bytes, bom, bytes.Length - bom);
        }
        else
        {
            try
            {
                encoding = Utf8;
                text = encoding.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                // Not UTF-8: assume the system's legacy code page.
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                encoding = Encoding.GetEncoding((int)GetACP(),
                    EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback);
                text = encoding.GetString(bytes);
            }
        }

        // The edit control inserts CRLF, so pure-LF files are converted here and back on save.
        // Files with mixed endings are left exactly as they are.
        bool unix = text.Contains('\n') && !text.Contains('\r');
        if (unix) text = text.Replace("\n", "\r\n");
        return (new TextFile { _encoding = encoding, _unixNewlines = unix }, text);
    }

    public void Write(string path, string text)
    {
        if (_unixNewlines) text = text.Replace("\r\n", "\n");
        byte[] body;
        try
        {
            body = _encoding.GetBytes(text);
        }
        catch (EncoderFallbackException) when (_encoding is not UTF8Encoding)
        {
            // The old code page can't hold what was typed; UTF-8 can.
            _encoding = Utf8;
            body = _encoding.GetBytes(text);
        }
        File.WriteAllBytes(path, [.. _encoding.GetPreamble(), .. body]);
    }

    static Encoding? DetectBom(byte[] b) => b switch
    {
        [0xEF, 0xBB, 0xBF, ..] => new UTF8Encoding(true),
        [0xFF, 0xFE, 0, 0, ..] => new UTF32Encoding(false, true),
        [0, 0, 0xFE, 0xFF, ..] => new UTF32Encoding(true, true),
        [0xFF, 0xFE, ..] => new UnicodeEncoding(false, true),
        [0xFE, 0xFF, ..] => new UnicodeEncoding(true, true),
        _ => null
    };

    [DllImport("kernel32.dll")] static extern uint GetACP();
}
