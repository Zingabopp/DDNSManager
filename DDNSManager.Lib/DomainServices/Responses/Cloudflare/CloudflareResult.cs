using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace DDNSManager.Lib.DomainServices.Responses.Cloudflare
{
    public class CloudflareResult
    {
        [JsonPropertyName("result")]
        public CloudflareRecord? Result { get; set; }
        [JsonPropertyName("success")]
        public bool Success { get; set; }
        public ICollection<CloudflareMessage> Errors { get; set; } = Array.Empty<CloudflareMessage>();
        public ICollection<CloudflareMessage> Messages { get; set; } = Array.Empty<CloudflareMessage>();
    }
}
