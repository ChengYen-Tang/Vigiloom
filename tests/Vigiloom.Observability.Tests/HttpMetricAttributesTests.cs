using Google.Protobuf;
using OpenTelemetry.Proto.Common.V1;
using Vigiloom.Observability.Application.Telemetry;

namespace Vigiloom.Observability.Tests;

[TestClass]
public sealed class HttpMetricAttributesTests
{
    [TestMethod]
    public void AttributeKeysRespectRouteModeAndDoNotReorderInput()
    {
        KeyValue route = new() { Key = "http.route", Value = new() { StringValue = "/orders" } };
        KeyValue method = new() { Key = "http.request.method", Value = new() { StringValue = "GET" } };
        KeyValue[] input = [route, method];
        KeyValue[] ordered = HttpMetricAttributes.Order(input);
        Assert.AreSame(route, input[0]);
        Assert.AreSame(method, ordered[0]);
        Assert.AreEqual(HttpMetricAttributes.DimensionKeys([method]), HttpMetricAttributes.DimensionKeys(ordered));
        ByteString withoutRoute = HttpMetricAttributes.Values(ordered, false, out bool hasRoute);
        Assert.IsTrue(hasRoute);
        Assert.AreEqual(withoutRoute, HttpMetricAttributes.Values([method], false, out bool absent));
        Assert.IsFalse(absent);
        Assert.AreNotEqual(withoutRoute, HttpMetricAttributes.Values(ordered, true, out _));
        method.Value.StringValue = "POST";
        Assert.AreNotEqual(withoutRoute, HttpMetricAttributes.Values(ordered, false, out _));
    }
}
