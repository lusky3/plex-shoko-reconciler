using System.Collections;
using System.Globalization;
using System.Text;

namespace Shoko.Plugin.PlexReconciler.Storage;

/// <summary>
/// Writes JSON exactly like Python's <c>json.dumps(value, sort_keys=True)</c> (", " and ": " separators, ASCII
/// only), so ledgers and run meta files stay byte-compatible with the PXAR container they replace.
/// </summary>
internal static class PythonJson
{
    public static string Dumps(object? value)
    {
        var sb = new StringBuilder();
        Write(sb, value);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, object? value)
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
            case DateTimeOffset dto:
                WriteString(sb, Domain.IsoTime.Utc(dto));
                break;
            case int or long or short or byte or sbyte or uint or ulong or ushort:
                sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                break;
            case double or float or decimal:
                WriteNumber(sb, Convert.ToDouble(value, CultureInfo.InvariantCulture));
                break;
            case IDictionary dict:
                WriteObject(sb, dict);
                break;
            case IEnumerable items:
                sb.Append('[');
                var first = true;
                foreach (var item in items)
                {
                    if (!first)
                        sb.Append(", ");
                    first = false;
                    Write(sb, item);
                }
                sb.Append(']');
                break;
            default:
                throw new ArgumentException($"cannot serialize {value.GetType().Name} as JSON");
        }
    }

    private static void WriteObject(StringBuilder sb, IDictionary dict)
    {
        var keys = dict.Keys.Cast<object>().Select(k => k as string ?? throw new ArgumentException("JSON keys must be strings"));
        sb.Append('{');
        var first = true;
        foreach (var key in keys.Order(StringComparer.Ordinal))
        {
            if (!first)
                sb.Append(", ");
            first = false;
            WriteString(sb, key);
            sb.Append(": ");
            Write(sb, dict[key]);
        }
        sb.Append('}');
    }

    private static void WriteNumber(StringBuilder sb, double number)
    {
        if (double.IsNaN(number))
            sb.Append("NaN");
        else if (double.IsInfinity(number))
            sb.Append(number > 0 ? "Infinity" : "-Infinity");
        else if (number == Math.Floor(number) && Math.Abs(number) < 1e16)
            sb.Append(number.ToString("0.0", CultureInfo.InvariantCulture));
        else
            sb.Append(number.ToString("R", CultureInfo.InvariantCulture));
    }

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
