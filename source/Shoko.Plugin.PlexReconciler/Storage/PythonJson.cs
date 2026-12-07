using System.Globalization;
using System.Text;

namespace Shoko.Plugin.PlexReconciler.Storage;

/// <summary>
/// Writes a JSON object exactly like Python's <c>json.dumps(value, sort_keys=True)</c>, so ledgers and run meta files
/// stay byte-compatible with the PXAR container they replace.
/// <para>
/// Covered: an object with string keys (sorted ordinally, <c>", "</c> and <c>": "</c> separators) whose values are
/// <c>null</c>, <see cref="bool"/>, <see cref="string"/>, <see cref="int"/>, <see cref="long"/> or a list of
/// strings. Output is ASCII only. That is everything the ledger audit columns and the run meta hold. Any other
/// value throws <see cref="NotSupportedException"/>: floats, dates and nested objects each have Python formatting
/// rules of their own, and writing them without those rules would break the byte parity unnoticed.
/// </para>
/// </summary>
internal static class PythonJson
{
    public static string Dumps(IReadOnlyDictionary<string, object?> value)
    {
        var sb = new StringBuilder();
        sb.Append('{');
        var first = true;
        foreach (var key in value.Keys.Order(StringComparer.Ordinal))
        {
            if (!first)
                sb.Append(", ");
            first = false;
            WriteString(sb, key);
            sb.Append(": ");
            WriteValue(sb, value[key]);
        }
        sb.Append('}');
        return sb.ToString();
    }

    private static void WriteValue(StringBuilder sb, object? value)
    {
        switch (value)
        {
            case null:
                sb.Append("null");
                break;
            case bool b:
                sb.Append(b ? "true" : "false");
                break;
            case string s:
                WriteString(sb, s);
                break;
            case int i:
                sb.Append(i.ToString(CultureInfo.InvariantCulture));
                break;
            case long l:
                sb.Append(l.ToString(CultureInfo.InvariantCulture));
                break;
            case IEnumerable<string> strings:
                WriteStrings(sb, strings);
                break;
            default:
                throw new NotSupportedException($"PythonJson cannot write a value of type {value.GetType().Name}");
        }
    }

    private static void WriteStrings(StringBuilder sb, IEnumerable<string> strings)
    {
        sb.Append('[');
        var first = true;
        foreach (var item in strings)
        {
            if (!first)
                sb.Append(", ");
            first = false;
            WriteString(sb, item);
        }
        sb.Append(']');
    }

    /// <summary>Python's <c>ensure_ascii</c> escaping: everything outside space to <c>~</c> becomes an escape.</summary>
    private static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                case '\b':
                    sb.Append("\\b");
                    break;
                case '\f':
                    sb.Append("\\f");
                    break;
                default:
                    // Iterating UTF-16 code units writes a character outside the BMP as two escapes, as Python does.
                    if (c < 0x20 || c > 0x7e)
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }
}
