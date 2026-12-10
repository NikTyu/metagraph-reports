using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Metagraph.Reports;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Metagraph.Reports.Tests;

public sealed class MetagraphQueryTests
{
    [Fact]
    public async Task StructuredPagingUsesOneRevisionAndReportsTruncation()
    {
        const ulong revision = ulong.MaxValue;
        var calls = new List<(int Skip, int Take, ulong Revision)>();
        var headRequests = 0;
        using var http = Client(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/head"))
            {
                headRequests++;
                return Ok(new { revision });
            }
            Assert.Equal("/api/v1/query/structured", request.RequestUri.AbsolutePath);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            var skip = body.GetProperty("skip").GetInt32();
            var take = body.GetProperty("take").GetInt32();
            calls.Add((skip, take, body.GetProperty("revision").GetUInt64()));
            return Ok(new { rows = Enumerable.Range(skip, Math.Min(take, 140 - skip)).Select(id => new { id }) });
        });

        var result = await Query(http).ReadAsync(new(SourceKind.Structured, "Task"), null, 120, default);

        Assert.Equal(1, headRequests);
        Assert.Equal([(0, 100, revision), (100, 21, revision)], calls);
        Assert.Equal(120, result.Rows.Count);
        Assert.Equal(revision, result.Revision);
        Assert.True(result.Truncated);
        Assert.Equal("119", Cell.Display(result.Rows[^1].Value("id")));
    }

    [Fact]
    public async Task UnavailableStorageProducesMeaningfulError()
    {
        using var http = Client((_, _) => throw new HttpRequestException("Test connection refused"));
        var error = await Assert.ThrowsAsync<ReportException>(() =>
            Query(http).ReadAsync(new(SourceKind.Structured, "Task"), null, 100, default));

        Assert.Equal(502, error.StatusCode);
        Assert.Contains("центрального хранилища", error.Message);
        Assert.DoesNotContain("Test connection refused", error.Message);
    }

    [Fact]
    public async Task SliceAcceptsBareIdentifiersAndAvoidsHeadForExplicitRevision()
    {
        using var http = Client((request, _) =>
        {
            Assert.Equal("/api/v1/multidimensional/slice", request.RequestUri!.AbsolutePath);
            return Task.FromResult(Ok(new { keyIds = new[] { "Key#901" } }));
        });

        var result = await Query(http).ReadAsync(new(SourceKind.Slice), 5, 100, default);

        Assert.Equal(5UL, result.Revision);
        Assert.Equal("Key#901", Cell.Display(Assert.Single(result.Rows).Value("keyId")));
    }

    private static MetagraphQuery Query(HttpClient http) => new(http, NullLogger<MetagraphQuery>.Instance);
    private static HttpResponseMessage Ok<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    private static HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new TestHandler(send)) { BaseAddress = new("http://metagraph.test/") };

    private sealed class TestHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
