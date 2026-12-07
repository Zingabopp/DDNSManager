﻿using DDNSManager.Lib.DomainServices.Responses.Cloudflare;
using DDNSManager.Lib.Services;
using Microsoft.Extensions.Caching.Memory;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DDNSManager.Lib.DomainServices.Cloudflare;

public class CloudflareDnsService : IDDNSService<CloudflareDnsSettings>
{
    public static readonly JsonSerializerOptions JsonSerializerOptions = new JsonSerializerOptions()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    private const string ExternalIpCacheId = "ExternalIpCacheId";
    private const string BaseUrl = "https://api.cloudflare.com/client/v4/";
    private const string RecordType = "A";
    public const string ServiceId = "CloudflareDns";
    private readonly HttpClient _httpClient;
    private readonly IMemoryCache? _memoryCache;
    private readonly IDomainCheckService _domainCheckService;
    private readonly IIPCheckService _iPCheckService;
    private readonly ILogger<CloudflareDnsService> _logger;

    private string GetRecordsCacheId()
    {
        return $"Cf_GetRecords_{ServiceSettings.ZoneId}_{ServiceSettings.Hostname}";
    }

    public CloudflareDnsSettings ServiceSettings { get; set; }

    string IDDNSService.ServiceId => ServiceId;
    IServiceSettings IDDNSService.Settings => ServiceSettings;

    public string ServiceName => "Cloudflare DNS";

    public CloudflareDnsService(HttpClient httpClient, CloudflareDnsSettings settings, IMemoryCache memoryCache,
        IDomainCheckService domainCheckService, IIPCheckService iPCheckService,
        ILogger<CloudflareDnsService> logger)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        settings ??= new CloudflareDnsSettings();
        ServiceSettings = settings;
        _memoryCache = memoryCache;
        _domainCheckService = domainCheckService;
        _iPCheckService = iPCheckService;
        _logger = logger;
    }

    public async Task<DomainMatchResult> CheckDomainAsync(CancellationToken cancellationToken = default)
    {
        string hostname = ServiceSettings.Hostname ?? throw new InvalidOperationException("No hostname specified in settings.");
        string? expectedIp = await GetDomainIpAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(expectedIp))
            return DomainMatchResult.Inconclusive;
        CloudflareRecord? existing = await GetExistingRecordAsync(cancellationToken).ConfigureAwait(false);
        if (existing != null)
        {
            return existing.IP == expectedIp && existing.Proxied == ServiceSettings.Proxied
                                                    ? DomainMatchResult.Match : DomainMatchResult.NoMatch;
        }
        else
        {
            return DomainMatchResult.HostNotFound;
        }
    }

    public async Task<IRequestResult> SendRequestAsync(CancellationToken cancellationToken = default)
    {
        if (!ServiceSettings.IsValid())
            throw new InvalidOperationException("Settings are not valid.");
        string hostname = ServiceSettings.Hostname!;
        string zoneId = ServiceSettings.ZoneId;
        CloudflareRecord? existingRecord = await GetExistingRecordAsync(cancellationToken).ConfigureAwait(false);
        string? domainIp = await GetDomainIpAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(domainIp))
        {
            return new CloudflareDnsResponse("Failed: Unable to determine domain IP")
            {
                Status = ResultStatus.Faulted,
                Message = "Unable to determine domain IP"
            };
        }
        CloudflareCreateRequest cfRequest = new CloudflareCreateRequest()
        {
            Hostname = hostname,
            IP = domainIp,
            RecordType = RecordType,
            Proxied = ServiceSettings.Proxied
        };

        // PATCH only changes the fields sent, so the record's TTL, comment and tags are kept.
        // PUT would overwrite the whole record and reset them.
        using HttpRequestMessage request = existingRecord != null
            ? CreateRequestMessage(HttpMethod.Patch, GetRecordUri(zoneId, existingRecord.Id))
            : CreateRequestMessage(HttpMethod.Post, GetRecordsUri(zoneId));
        request.Content = JsonContent.Create(cfRequest);

        using HttpResponseMessage rawResponse = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        string json = await rawResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        // The record changed (or may have), so the cached copy is stale either way.
        _memoryCache?.Remove(GetRecordsCacheId());
        CloudflareResult? response = TryDeserialize<CloudflareResult>(json);
        if (rawResponse.IsSuccessStatusCode)
        {
            return new CloudflareDnsResponse(response, json);
        }
        else
        {
            return new CloudflareDnsResponse(json)
            {
                Status = ResultStatus.Faulted,
                Message = $"Response indicated failure: {DescribeFailure(rawResponse, response?.Errors)}"
            };
        }
    }

    /// <summary>
    /// Gets the A records in the zone whose name is exactly <see cref="CloudflareDnsSettings.Hostname"/>.
    /// </summary>
    /// <exception cref="HttpRequestException">The Cloudflare API returned an error.</exception>
    public async Task<List<CloudflareRecord>> GetRecordsAsync(CancellationToken cancellationToken = default)
    {
        string hostname = ServiceSettings.Hostname ?? throw new InvalidOperationException("No hostname specified in settings.");
        string cacheId = GetRecordsCacheId();
        if (_memoryCache != null
            && _memoryCache.TryGetValue(cacheId, out object? value)
            && value is List<CloudflareRecord> cachedRecords)
        {
            return cachedRecords;
        }
        // Filtering by type and name on the server avoids paging: an unfiltered list only returns the first 100 records.
        Uri uri = GetRecordsUri(ServiceSettings.ZoneId, RecordType, hostname);
        using HttpRequestMessage request = CreateRequestMessage(HttpMethod.Get, uri);
        using HttpResponseMessage rawResponse = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        string json = await rawResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        CloudflareGetRecordsResponse? response = TryDeserialize<CloudflareGetRecordsResponse>(json);
        if (!rawResponse.IsSuccessStatusCode || response == null || !response.Success || response.Result == null)
        {
            throw new HttpRequestException(
                $"Cloudflare record lookup for '{hostname}' failed: {DescribeFailure(rawResponse, response?.Errors)}",
                null, rawResponse.StatusCode);
        }
        // Filter again locally so a record of another type with the same name can never be picked.
        List<CloudflareRecord> records = response.Result
            .Where(r => RecordType.Equals(r.Type, StringComparison.OrdinalIgnoreCase)
                     && hostname.Equals(r.Name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        _memoryCache?.Set(cacheId, records, TimeSpan.FromMinutes(5));
        return records;
    }

    private async Task<CloudflareRecord?> GetExistingRecordAsync(CancellationToken cancellationToken)
    {
        List<CloudflareRecord> records = await GetRecordsAsync(cancellationToken).ConfigureAwait(false);
        if (records.Count > 1)
        {
            _logger.LogWarning("Found {Count} A records for '{Hostname}'; only record {RecordId} will be updated.",
                records.Count, ServiceSettings.Hostname, records[0].Id);
        }
        return records.FirstOrDefault();
    }

    private async ValueTask<string?> GetDomainIpAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ServiceSettings.IP))
        {
            return await GetExternalIpAsync(cancellationToken).ConfigureAwait(false);
        }
        return ServiceSettings.IP;
    }

    private async Task<string?> GetExternalIpAsync(CancellationToken cancellationToken = default)
    {
        string? externalIp = null;
        if (_memoryCache != null
                && _memoryCache.TryGetValue(ExternalIpCacheId, out string? cachedExternalIp)
                && !string.IsNullOrWhiteSpace(cachedExternalIp))
        {
            externalIp = cachedExternalIp;
        }
        else
        {
            Result<string, ProblemDetails> ipResult = await _iPCheckService.GetCurrentIPAsync(cancellationToken).ConfigureAwait(false);
            if (ipResult.IsError)
            {
                _logger.LogError("No expected IP was specified and failed to retrieve current IP address: {Problem}", ipResult.Error);
                return null;
            }
            string ip = ipResult.Value;
            if (!string.IsNullOrWhiteSpace(ip))
            {
                externalIp = ip;
                _memoryCache?.Set(ExternalIpCacheId, ip, TimeSpan.FromMinutes(5));
            }
        }
        return externalIp;
    }

    private HttpRequestMessage CreateRequestMessage(HttpMethod method, Uri uri)
    {
        HttpRequestMessage request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ServiceSettings.ApiKey);
        //request.Headers.Add("X-Auth-Email", ServiceSettings.Email);
        //request.Headers.Add("X-Auth-Key", ServiceSettings.ApiKey);
        return request;
    }

    private static T? TryDeserialize<T>(string json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonSerializerOptions);
        }
        catch (JsonException)
        {
            // Not a Cloudflare JSON body (e.g. an HTML error page from a proxy).
            return null;
        }
    }

    private static string DescribeFailure(HttpResponseMessage response, ICollection<CloudflareMessage>? errors)
    {
        string status = $"{(int)response.StatusCode} {response.ReasonPhrase}";
        CloudflareMessage? error = errors?.FirstOrDefault();
        return error == null ? status : $"{status} - {error.Code}: {error.Message}";
    }

    private static Uri GetRecordsUri(string zoneId)
    {
        return new Uri($"{BaseUrl}zones/{Uri.EscapeDataString(zoneId)}/dns_records");
    }

    private static Uri GetRecordsUri(string zoneId, string recordType, string hostname)
    {
        return new Uri($"{BaseUrl}zones/{Uri.EscapeDataString(zoneId)}/dns_records"
            + $"?type={Uri.EscapeDataString(recordType)}&name={Uri.EscapeDataString(hostname)}");
    }

    private static Uri GetRecordUri(string zoneId, string recordId)
    {
        return new Uri($"{BaseUrl}zones/{Uri.EscapeDataString(zoneId)}/dns_records/{Uri.EscapeDataString(recordId)}");
    }
}

public sealed class CloudflareDnsResponse : IRequestResult
{
    public ResultStatus Status { get; set; }

    public string Message { get; set; } = string.Empty;

    public string RawMessage { get; set; } = string.Empty;

    public CloudflareDnsResponse(string rawResponse)
    {
        RawMessage = rawResponse;
    }

    public CloudflareDnsResponse(CloudflareResult? result, string rawResponse)
        : this(rawResponse)
    {
        if (result == null)
        {
            Status = ResultStatus.Faulted;
            Message = "Cloudflare result was null";
        }
        else
        {
            Status = result.Success ? ResultStatus.Completed : ResultStatus.Faulted;
            if (result.Errors is { Count: > 0 })
            {
                Message = result.Errors.First().Message;
            }
        }
    }
}
