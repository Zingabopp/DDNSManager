using DDNSManager.Lib.DomainServices.Cloudflare;
using DDNSManager.Lib.DomainServices.Responses.Cloudflare;
using DDNSManager.Lib.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DDNSManager.Tests.DomainServices;

[TestClass]
public class CloudflareDnsServiceTests
{
    private static CloudflareDnsSettings GetDnsSettings()
    {
        return new CloudflareDnsSettings()
        {
            Email = "",
            ApiKey = "",
            ZoneId = "",
            Hostname = ""
        };
    }
    private static HttpClient HttpClient => new HttpClient();

    [TestMethod]
    public async Task GetRecords()
    {
        CloudflareDnsSettings settings = GetDnsSettings();
        CloudflareDnsService service = new CloudflareDnsService(HttpClient, settings, null!,
            new DefaultDomainCheckService(new ConsoleLogger<DefaultDomainCheckService>()), new IpifyIpCheckService(HttpClient, new ConsoleLogger<IpifyIpCheckService>()),
            new ConsoleLogger<CloudflareDnsService>());
        try
        {
            List<CloudflareRecord> records = await service.GetRecordsAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex.ToString());
            Assert.Fail("Exception thrown: " + ex.Message);
        }
    }

    [TestMethod]
    public async Task GetRecordsDeserialization()
    {
        string raw = await File.ReadAllTextAsync("Data/CfGetRecordsResponse1.json", CancellationToken.None);
        _ = JsonSerializer.Deserialize<CloudflareGetRecordsResponse>(raw, CloudflareDnsService.JsonSerializerOptions);

    }
}
