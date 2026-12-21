using System.Text.Json;

namespace SnowyRiver.LocalStorage.Tests;

public sealed class JsonSerializerTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("\"value\"")]
    public async Task DeserializationHonorsPreCancellationForEveryInput(string? input)
    {
        var token = new CancellationToken(canceled: true);
        var serializer = new Serializer.JsonSerializer(new JsonSerializerOptions());

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            serializer.DeserializeAsync<string>(input, token));
        Assert.Equal(token, error.CancellationToken);
    }

    [Fact]
    public async Task DeserializationAcceptsUtf8BomAndUsesTheConfiguredOptions()
    {
        var serializer = new Serializer.JsonSerializer(new JsonSerializerOptions
        {
            AllowTrailingCommas = true
        });
        var token = TestContext.Current.CancellationToken;

        Assert.Equal(new[] { "测试" }, await serializer.DeserializeAsync<string[]>("\uFEFF[\"测试\",]", token));
        Assert.Null(await serializer.DeserializeAsync<string>(" ", token));
        await Assert.ThrowsAsync<JsonException>(() => serializer.DeserializeAsync<string>("{", token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeserializationPreservesReplacementOfAnUnpairedSurrogate(bool withBom)
    {
        var serializer = new Serializer.JsonSerializer(new JsonSerializerOptions());
        var token = TestContext.Current.CancellationToken;
        var source = (withBom ? "\uFEFF" : string.Empty) + new string(['"', (char)0xd800, '"']);

        Assert.Equal("\uFFFD", await serializer.DeserializeAsync<string>(source, token));
    }
}
