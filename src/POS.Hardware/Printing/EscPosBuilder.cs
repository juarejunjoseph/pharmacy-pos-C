using System.Text;

namespace POS.Hardware.Printing;

public sealed class EscPosBuilder
{
    private readonly List<byte> _buffer = [];
    private static readonly Encoding TextEncoding = Encoding.ASCII;

    public EscPosBuilder Initialize()
    {
        _buffer.AddRange([0x1B, 0x40]); // ESC @
        return this;
    }

    public EscPosBuilder AlignLeft()
    {
        _buffer.AddRange([0x1B, 0x61, 0x00]); // ESC a 0
        return this;
    }

    public EscPosBuilder AlignCenter()
    {
        _buffer.AddRange([0x1B, 0x61, 0x01]); // ESC a 1
        return this;
    }

    public EscPosBuilder AlignRight()
    {
        _buffer.AddRange([0x1B, 0x61, 0x02]); // ESC a 2
        return this;
    }

    public EscPosBuilder Bold(bool enabled)
    {
        _buffer.AddRange([0x1B, 0x45, (byte)(enabled ? 0x01 : 0x00)]); // ESC E n
        return this;
    }

    public EscPosBuilder DoubleSize(bool enabled)
    {
        _buffer.AddRange([0x1D, 0x21, (byte)(enabled ? 0x11 : 0x00)]); // GS ! n
        return this;
    }

    public EscPosBuilder Line(string text)
    {
        var sanitized = Sanitize(text);
        _buffer.AddRange(TextEncoding.GetBytes(sanitized));
        _buffer.Add(0x0A); // LF
        return this;
    }

    public EscPosBuilder TwoColumn(string left, string right, int width)
    {
        var safeWidth = Math.Max(16, width);
        var l = Sanitize(left);
        var r = Sanitize(right);

        if (r.Length >= safeWidth)
        {
            Line(l);
            return Line(r);
        }

        var maxLeft = safeWidth - r.Length - 1;
        if (l.Length > maxLeft)
        {
            l = l[..Math.Max(0, maxLeft)];
        }

        var spaces = Math.Max(1, safeWidth - l.Length - r.Length);
        return Line(l + new string(' ', spaces) + r);
    }

    public EscPosBuilder Divider(char ch = '-', int width = 48)
    {
        var safeWidth = Math.Max(16, width);
        return Line(new string(ch, safeWidth));
    }

    public EscPosBuilder Feed(int lines = 3)
    {
        var count = Math.Clamp(lines, 1, 20);
        _buffer.AddRange([0x1B, 0x64, (byte)count]); // ESC d n
        return this;
    }

    public EscPosBuilder Cut(bool partial = true)
    {
        _buffer.AddRange([0x1D, 0x56, (byte)(partial ? 0x01 : 0x00)]); // GS V n
        return this;
    }

    public EscPosBuilder OpenCashDrawer()
    {
        _buffer.AddRange([0x1B, 0x70, 0x00, 0x19, 0xFA]); // ESC p 0 25 250
        return this;
    }

    public byte[] Build() => [.. _buffer];

    public static string ExtractPrintableText(byte[] escPosBytes)
    {
        var sb = new StringBuilder();
        var i = 0;
        while (i < escPosBytes.Length)
        {
            var b = escPosBytes[i];
            if (b == 0x1B && i + 1 < escPosBytes.Length) // ESC sequences
            {
                var cmd = escPosBytes[i + 1];
                if (cmd == 0x40) { i += 2; continue; } // ESC @
                if (cmd is 0x61 or 0x45 or 0x64 && i + 2 < escPosBytes.Length) { i += 3; continue; }
                if (cmd == 0x70 && i + 4 < escPosBytes.Length) { i += 5; continue; }
                i += 2;
                continue;
            }
            if (b == 0x1D && i + 2 < escPosBytes.Length) // GS sequences
            {
                i += 3;
                continue;
            }
            if (b == 0x0A)
            {
                sb.AppendLine();
            }
            else if (b >= 0x20 && b <= 0x7E)
            {
                sb.Append((char)b);
            }
            i++;
        }

        return sb.ToString();
    }

    private static string Sanitize(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        return input
            .Replace("\u20B1", "PHP ", StringComparison.Ordinal)
            .Replace('\u2014', '-')
            .Replace('\u2013', '-')
            .Replace('\r', ' ')
            .Replace('\n', ' ');
    }
}
