using Shoko.Plugin.PlexReconciler.Storage;

namespace Shoko.Plugin.PlexReconciler.Tests;

/// <summary>
/// Expected strings are what Python prints for <c>json.dumps(value, sort_keys=True)</c>: the ledger's before/after
/// columns and the run meta files must match the PXAR tool byte for byte.
/// </summary>
public sealed class PythonJsonTests
{
    private static Dictionary<string, object?> D(params (string Key, object? Value)[] items) =>
        items.ToDictionary(i => i.Key, i => i.Value);

    private static string One(object? value) => PythonJson.Dumps(D(("k", value)));

    [Fact]
    public void EmptyObject() => Assert.Equal("{}", PythonJson.Dumps(D()));

    [Fact]
    public void KeysAreSortedOrdinallyWithPythonSeparators() =>
        Assert.Equal(
            "{\"B\": 3, \"_x\": 4, \"a\": 2, \"b\": 1}",
            PythonJson.Dumps(D(("b", 1), ("a", 2), ("B", 3), ("_x", 4))));

    [Fact]
    public void NullAndBooleans() =>
        Assert.Equal(
            "{\"f\": false, \"n\": null, \"t\": true}",
            PythonJson.Dumps(D(("t", true), ("f", false), ("n", null))));

    [Theory]
    [InlineData(0, "0")]
    [InlineData(-5, "-5")]
    [InlineData(int.MaxValue, "2147483647")]
    [InlineData(int.MinValue, "-2147483648")]
    public void Ints(int value, string json) => Assert.Equal($"{{\"k\": {json}}}", One(value));

    [Theory]
    [InlineData(9007199254740993L, "9007199254740993")]
    [InlineData(long.MinValue, "-9223372036854775808")]
    public void Longs(long value, string json) => Assert.Equal($"{{\"k\": {json}}}", One(value));

    [Fact]
    public void ANullableIntIsItsValueOrNull()
    {
        int? some = 7;
        int? none = null;
        Assert.Equal("{\"k\": 7}", One(some));
        Assert.Equal("{\"k\": null}", One(none));
    }

    [Theory]
    [InlineData("", "\"\"")]
    [InlineData("plain / text", "\"plain / text\"")]
    [InlineData("say \"hi\" \\ bye", "\"say \\\"hi\\\" \\\\ bye\"")]
    [InlineData("a\nb\rc\td\be\ff", "\"a\\nb\\rc\\td\\be\\ff\"")]
    [InlineData("\u0000\u0001\u001f", "\"\\u0000\\u0001\\u001f\"")]
    [InlineData("~\u007f", "\"~\\u007f\"")]
    [InlineData("caf\u00e9 \u30a2\u30cb\u30e1", "\"caf\\u00e9 \\u30a2\\u30cb\\u30e1\"")]
    [InlineData("\u00ff\uabcd", "\"\\u00ff\\uabcd\"")]
    [InlineData("\ud83d\ude00", "\"\\ud83d\\ude00\"")]
    public void StringsAreAsciiWithPythonEscapes(string value, string json)
    {
        var dumped = One(value);
        Assert.Equal($"{{\"k\": {json}}}", dumped);
        Assert.All(dumped, c => Assert.InRange(c, ' ', '~'));
    }

    [Fact]
    public void KeysAreEscapedLikeValues() => Assert.Equal("{\"\\u00e9\\n\": 1}", PythonJson.Dumps(D(("\u00e9\n", 1))));

    [Fact]
    public void StringLists()
    {
        Assert.Equal("{\"k\": [\"R1\", \"R2b\", \"\\u00e9\"]}", One(new List<string> { "R1", "R2b", "\u00e9" }));
        Assert.Equal("{\"k\": [\"one\"]}", One(new[] { "one" }));
        Assert.Equal("{\"k\": []}", One(Array.Empty<string>()));
    }

    public static TheoryData<object, string> Unsupported => new()
    {
        { 1.5, "Double" },
        { 1.5f, "Single" },
        { 1.5m, "Decimal" },
        { double.NaN, "Double" },
        { new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "DateTimeOffset" },
        { new Dictionary<string, object?> { ["nested"] = 1 }, "Dictionary" },
        { new[] { 1, 2 }, "Int32[]" },
        { new object[] { "a", 1 }, "Object[]" },
        { 'c', "Char" },
        { Guid.Empty, "Guid" },
    };

    [Theory]
    [MemberData(nameof(Unsupported))]
    public void AnUnsupportedValueThrowsAndNamesItsType(object value, string typeName)
    {
        var ex = Assert.Throws<NotSupportedException>(() => One(value));
        Assert.Contains(typeName, ex.Message);
    }
}
