using System.Collections.Generic;
using YamlDotNet.Serialization;

namespace YamlHttpClient.Settings
{
    public class CacheSettings
    {
        [YamlMember(Alias = "enabled")]
        public bool Enabled { get; set; }

        [YamlMember(Alias = "ttl_seconds")]
        public int TtlSeconds { get; set; } = 600; // 10 minutes par défaut

        /// <summary>
        /// Request headers left out of the cache key, for values that change on every call (correlation or idempotency ids).
        /// Every other header is part of the key : never list a header that identifies or authorizes the caller.
        /// </summary>
        [YamlMember(Alias = "ignore_headers")]
        public List<string>? IgnoreHeaders { get; set; }
    }
}