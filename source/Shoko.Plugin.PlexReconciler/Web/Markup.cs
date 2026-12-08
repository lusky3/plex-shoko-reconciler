using System.Globalization;
using System.Net;

namespace Shoko.Plugin.PlexReconciler.Web;

/// <summary>
/// A piece of HTML that is safe to write into a page. A string becomes one only by being encoded
/// (<see cref="Text"/>, or the implicit conversion) or by being vouched for (<see cref="Trusted"/>), so a value that
/// was never escaped cannot reach the page through a table cell or a message.
/// </summary>
public readonly struct Markup
{
    private readonly string? _html;

    private Markup(string html) => _html = html;

    public string Html => _html ?? "";

    /// <summary>The HTML-encoded form of <paramref name="value"/>, formatted with the invariant culture.</summary>
    public static string Encode(object? value) =>
        WebUtility.HtmlEncode(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");

    /// <summary>Plain text: encoded here.</summary>
    public static Markup Text(object? value) => new(Encode(value));

    /// <summary>HTML the caller built itself, with every dynamic part already encoded.</summary>
    public static Markup Trusted(string html) => new(html);

    public static implicit operator Markup(string? text) => Text(text);

    public static Markup operator +(Markup left, Markup right) => new(left.Html + right.Html);

    public override string ToString() => Html;
}
