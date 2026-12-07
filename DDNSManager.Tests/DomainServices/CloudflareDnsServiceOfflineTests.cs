using DDNSManager.Lib;
using DDNSManager.Lib.DomainServices.Cloudflare;
using DDNSManager.Lib.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DDNSManager.Tests.DomainServices;

/// <summary>
/// Tests <see cref="CloudflareDnsService"/> against canned Cloudflare API responses, without network access.
/// </summary>
[TestClass]
public class CloudflareDnsServiceOfflineTests
{
    private const string Hostname = "home.example.com";
    private const string ExpectedIp = "1.2.3.4";

    private const string TxtRecord = """
        { "id": "txt1", "zone_id": "zone1", "zone_name": "example.com", "name": "home.example.com", "type": "TXT", "content": "v=spf1 -all", "proxied": false }
        """;

    private static string ARecord(string id, string ip) => $$"""
        { "id": "{{id}}", "zone_id": "zone1", "zone_name": "example.com", "name": "home.example.com", "type": "A", "content": "{{ip}}", "proxied": false }
        """;

    private static string ListResponse(params string[] records) =>
        $$"""{ "success": true, "errors": [], "messages": [], "result": [{{string.Join(",", records)}}] }""";

    private static string SingleResponse(string record) =>
        $$"""{ "success": true, "errors": [], "messages": [], "result": {{record}} }""";

    private static string ErrorResponse(int code, string message) =>
        $$"""{ "success": false, "errors": [{ "code": {{code}}, "message": "{{message}}" }], "messages": [], "result": null }""";

    private static CloudflareDnsService CreateService(FakeHandler handler, string? ip = ExpectedIp, IIPCheckService? ipCheck = null)
    {
        CloudflareDnsSettings settings = new CloudflareDnsSettings()
        {
            Hostname = Hostname,
            IP = ip,
            Enabled = true,
            AllowCreate = true,
            ZoneId = "zone1",
            Email = "user@example.com",
            ApiKey = "key"
        };
        return new CloudflareDnsService(new HttpClient(handler), settings, null!,
            new DefaultDomainCheckService(new ConsoleLogger<DefaultDomainCheckService>()),
            ipCheck ?? new FailingIpCheckService(),
            new ConsoleLogger<CloudflareDnsService>());
    }

    [TestMethod]
    public async Task GetRecords_QueriesOnlyARecordsForHostname()
    {
        FakeHandler handler = new FakeHandler((HttpStatusCode.OK, ListResponse(ARecord("a1", ExpectedIp))));
        CloudflareDnsService service = CreateService(handler);

        await service.GetRecordsAsync(CancellationToken.None);

        Uri uri = handler.Requests[0].Uri;
        Assert.AreEqual("/client/v4/zones/zone1/dns_records", uri.AbsolutePath);
        Assert.Contains("type=A", uri.Query);
        Assert.Contains("name=home.example.com", uri.Query);
    }

    [TestMethod]
    public async Task CheckDomain_IgnoresOtherRecordTypesWithSameName()
    {
        // TXT first: the old code matched it by name and would have overwritten it with an A record.
        FakeHandler handler = new FakeHandler((HttpStatusCode.OK, ListResponse(TxtRecord, ARecord("a1", ExpectedIp))));
        CloudflareDnsService service = CreateService(handler);

        DomainMatchResult result = await service.CheckDomainAsync(CancellationToken.None);

        Assert.AreEqual(DomainMatchResult.Match, result);
    }

    [TestMethod]
    public async Task CheckDomain_OnlyNonARecordExists_IsHostNotFound()
    {
        FakeHandler handler = new FakeHandler((HttpStatusCode.OK, ListResponse(TxtRecord)));
        CloudflareDnsService service = CreateService(handler);

        DomainMatchResult result = await service.CheckDomainAsync(CancellationToken.None);

        Assert.AreEqual(DomainMatchResult.HostNotFound, result);
    }

    [TestMethod]
    public async Task CheckDomain_IpUnknown_IsInconclusive()
    {
        FakeHandler handler = new FakeHandler((HttpStatusCode.OK, ListResponse(ARecord("a1", ExpectedIp))));
        CloudflareDnsService service = CreateService(handler, ip: null, ipCheck: new FailingIpCheckService());

        DomainMatchResult result = await service.CheckDomainAsync(CancellationToken.None);

        Assert.AreEqual(DomainMatchResult.Inconclusive, result);
        Assert.IsEmpty(handler.Requests, "No API call should be made when the IP to set is unknown.");
    }

    [TestMethod]
    public async Task SendRequest_ExistingRecord_PatchesTheARecord()
    {
        FakeHandler handler = new FakeHandler(
            (HttpStatusCode.OK, ListResponse(TxtRecord, ARecord("a1", "9.9.9.9"))),
            (HttpStatusCode.OK, SingleResponse(ARecord("a1", ExpectedIp))));
        CloudflareDnsService service = CreateService(handler);

        IRequestResult result = await service.SendRequestAsync(CancellationToken.None);

        Assert.AreEqual(ResultStatus.Completed, result.Status);
        RecordedRequest update = handler.Requests[1];
        Assert.AreEqual(HttpMethod.Patch, update.Method);
        Assert.AreEqual("/client/v4/zones/zone1/dns_records/a1", update.Uri.AbsolutePath);
        Assert.Contains($"\"content\":\"{ExpectedIp}\"", update.Body!);
    }

    [TestMethod]
    public async Task SendRequest_NoARecord_PostsNewRecord()
    {
        FakeHandler handler = new FakeHandler(
            (HttpStatusCode.OK, ListResponse(TxtRecord)),
            (HttpStatusCode.OK, SingleResponse(ARecord("a2", ExpectedIp))));
        CloudflareDnsService service = CreateService(handler);

        IRequestResult result = await service.SendRequestAsync(CancellationToken.None);

        Assert.AreEqual(ResultStatus.Completed, result.Status);
        RecordedRequest create = handler.Requests[1];
        Assert.AreEqual(HttpMethod.Post, create.Method);
        Assert.AreEqual("/client/v4/zones/zone1/dns_records", create.Uri.AbsolutePath);
    }

    [TestMethod]
    public async Task SendRequest_ApiError_ReturnsFaultedWithCloudflareMessage()
    {
        FakeHandler handler = new FakeHandler(
            (HttpStatusCode.OK, ListResponse(ARecord("a1", "9.9.9.9"))),
            (HttpStatusCode.BadRequest, ErrorResponse(9005, "Content for A record is invalid.")));
        CloudflareDnsService service = CreateService(handler);

        IRequestResult result = await service.SendRequestAsync(CancellationToken.None);

        Assert.AreEqual(ResultStatus.Faulted, result.Status);
        Assert.Contains("Content for A record is invalid.", result.Message);
    }

    [TestMethod]
    public async Task GetRecords_AuthError_ThrowsWithCloudflareMessage()
    {
        FakeHandler handler = new FakeHandler((HttpStatusCode.Forbidden, ErrorResponse(9109, "Invalid access token")));
        CloudflareDnsService service = CreateService(handler);

        HttpRequestException ex = await Assert.ThrowsExactlyAsync<HttpRequestException>(
            () => service.GetRecordsAsync(CancellationToken.None));

        Assert.AreEqual(HttpStatusCode.Forbidden, ex.StatusCode);
        Assert.Contains("Invalid access token", ex.Message);
    }

    [TestMethod]
    public async Task GetRecords_NonJsonErrorPage_Throws()
    {
        FakeHandler handler = new FakeHandler((HttpStatusCode.BadGateway, "<html>Bad gateway</html>"));
        CloudflareDnsService service = CreateService(handler);

        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => service.GetRecordsAsync(CancellationToken.None));
    }

    private sealed record RecordedRequest(HttpMethod Method, Uri Uri, string? Body);

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses;
        public List<RecordedRequest> Requests { get; } = new List<RecordedRequest>();

        public FakeHandler(params (HttpStatusCode Status, string Body)[] responses)
        {
            _responses = new Queue<(HttpStatusCode, string)>(responses);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, body));
            if (_responses.Count == 0)
                throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
            (HttpStatusCode status, string responseBody) = _responses.Dequeue();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class FailingIpCheckService : IIPCheckService
    {
        public string ServiceName => "Failing";
        public Task<Result<string, ProblemDetails>> GetCurrentIPAsync(CancellationToken cancellationToken)
            => Task.FromResult<Result<string, ProblemDetails>>(new ProblemDetails { Title = "No IP" });
    }
}
