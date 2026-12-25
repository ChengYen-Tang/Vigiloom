using Google.Protobuf;
using OpenTelemetry.Proto.Common.V1;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Otlp;

namespace Vigiloom.Observability.Tests;

[TestClass]
public sealed class LogBodyFormatterTests
{
    [TestMethod]
    public void TopLevelStringsRemainUnescapedAtTheCharacterLimit()
    {
        string exact = new string('x', 1995) + "\"\n\\🚀";
        Assert.AreEqual((exact, false), LogBodyFormatter.Format(new AnyValue { StringValue = exact }));
        Assert.AreEqual((exact, true), LogBodyFormatter.Format(new AnyValue { StringValue = exact + "!" }));
        Assert.AreEqual(("", false), LogBodyFormatter.Format(new AnyValue { StringValue = "" }));
    }

    [TestMethod]
    public void FormatsStructuredValuesWithoutDiscardingTheirMeaning()
    {
        AnyValue body = new()
        { KvlistValue = new KeyValueList { Values = {
            new KeyValue { Key = "status", Value = new AnyValue { IntValue = 503 } },
            new KeyValue { Key = "retriable", Value = new AnyValue { BoolValue = true } },
            new KeyValue { Key = "tags", Value = new AnyValue { ArrayValue = new ArrayValue { Values = { new AnyValue { StringValue = "edge" } } } } },
            new KeyValue { Key = "data", Value = new AnyValue { BytesValue = ByteString.CopyFrom([1, 2]) } }
        } } };
        (string Text, bool Truncated) result = LogBodyFormatter.Format(body);
        Assert.Contains("\"status\": 503", result.Text);
        Assert.Contains("\"retriable\": true", result.Text);
        Assert.Contains("[\"edge\"]", result.Text);
        Assert.Contains("base64:AQI=", result.Text);
        Assert.IsFalse(result.Truncated);
    }

    [TestMethod]
    public void StructuredStringsCannotMasqueradeAsOtherValuesOrFields()
    {
        ArrayValue values = new() { Values = { new AnyValue { StringValue = "false, admin: true" }, new AnyValue { BoolValue = false } } };
        (string Text, bool Truncated) result = LogBodyFormatter.Format(new AnyValue { ArrayValue = values });
        Assert.AreEqual("[\"false, admin: true\", false]", result.Text);
        AnyValue escaped = new()
        { KvlistValue = new KeyValueList { Values = {
            new KeyValue { Key = "a\"b", Value = new AnyValue { StringValue = "x\\y\nz" } }
        } } };
        Assert.AreEqual("{\"a\\\"b\": \"x\\\\y\\nz\"}", LogBodyFormatter.Format(escaped).Text);
    }

    [TestMethod]
    public void BoundsLongTextAndNestedCollections()
    {
        (string Text, bool Truncated) longText = LogBodyFormatter.Format(new AnyValue { StringValue = new string('x', 5000) });
        Assert.AreEqual(2000, longText.Text.Length);
        Assert.IsTrue(longText.Truncated);
        (string Text, bool Truncated) emoji = LogBodyFormatter.Format(new AnyValue { StringValue = new string('x', 1999) + "😀" });
        Assert.AreEqual(1999, emoji.Text.Length);
        Assert.IsTrue(emoji.Truncated);
        ArrayValue values = new();
        values.Values.AddRange(Enumerable.Range(0, 100).Select(x => new AnyValue { IntValue = x }));
        (string Text, bool Truncated) many = LogBodyFormatter.Format(new AnyValue { ArrayValue = values });
        Assert.IsTrue(many.Truncated);
        Assert.IsLessThanOrEqualTo(2000, many.Text.Length);
    }
}
