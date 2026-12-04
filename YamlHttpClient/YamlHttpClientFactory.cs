using HandlebarsDotNet;
using HandlebarsDotNet.Extension.Json;
using Microsoft.Extensions.Caching.Memory;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using YamlHttpClient.Exceptions;
using YamlHttpClient.Factory;
using YamlHttpClient.Settings;
using YamlHttpClient.Utils;

namespace YamlHttpClient
{
    /// <summary>
    /// Yaml config based HttpClient
    /// </summary>
    public partial class YamlHttpClientFactory : YamlHttpClientFactoryBase, IYamlHttpClientAccessor
    {
        private string _uniqueId => HttpClientSettings.Url;
        private readonly IContentHandler _contentHandler;

        /// <summary>
        /// Last resolved URL after Handlebars compilation (useful for logging, debugging, etc.)
        /// </summary>
        public string? LastResolvedUrl { get; private set; }

        /// <summary>
        /// Config
        /// </summary>
        public HttpClientSettings HttpClientSettings { get; set; }

        /// <summary>
        /// Handlebars
        /// </summary>
        public IHandlebars HandlebarsProvider { get; set; }

        private static readonly MemoryCache _httpResponseCache = new MemoryCache(new MemoryCacheOptions());

#if !NET6_0_OR_GREATER
        // Générateur Thread-Safe ultra performant pour .NET 3.1 et .NET 5.0
        private static readonly System.Threading.ThreadLocal<Random> _threadLocalRandom =
            new System.Threading.ThreadLocal<Random>(() => new Random(Guid.NewGuid().GetHashCode()));
#endif

        public YamlHttpClientFactory()
        {
            HandlebarsProvider = CreateDefaultHandleBars();
        }

        /// <summary>
        /// 
        /// </summary>
        public YamlHttpClientFactory(HttpClientSettings httpClientSettings, IHandlebars? handlebars = null)
        {
            HttpClientSettings = httpClientSettings;
            HandlebarsProvider = handlebars ?? CreateDefaultHandleBars();
            _contentHandler = new ContentHandler(HandlebarsProvider);
        }

        /// <summary>
        /// Create a new instance of YamlHttpClientFactory
        /// </summary>
        /// <param name="httpClientSettings"></param>
        /// <param name="handlebars"></param>
        /// <param name="defaultClientTimeout"></param>
        public YamlHttpClientFactory(HttpClientSettings httpClientSettings,
                                     TimeSpan defaultClientTimeout,
                                     IHandlebars? handlebars = null) : base(defaultClientTimeout)
        {
            HttpClientSettings = httpClientSettings;
            HandlebarsProvider = handlebars ?? CreateDefaultHandleBars();
            _contentHandler = new ContentHandler(HandlebarsProvider);
        }

        private static readonly Lazy<IHandlebars> _defaultHandlebars = new Lazy<IHandlebars>(() =>
        {
            var hb = Handlebars.Create();
            hb.AddJsonHelper();
            hb.AddBase64();
            hb.AddIfCond(false);
            hb.Configuration.UseJson();
            return hb;
        });

        /// <summary>
        /// </summary>
        public static IHandlebars CreateDefaultHandleBars()
        {
            // Retourne toujours la même instance partagée !
            return _defaultHandlebars.Value;
        }

        /// <summary>
        /// </summary>
        public static IHandlebars CreateEmptyHandleBars()
        {
            IHandlebars hb;
            hb = Handlebars.Create();

            return hb;
        }

        /// <summary>
        /// Cookie jar owned by the caller (one execution of a client set); null : see <see cref="HttpClientSettings.UseCookies"/>.
        /// </summary>
        internal CookieContainer? CookieJar { get; set; }

        private bool KeepsCookies => CookieJar != null || HttpClientSettings.UseCookies;

        /// <summary>
        /// A client that keeps cookies, to be disposed after its call : the pooled clients are shared between callers.
        /// </summary>
        private HttpClient CreateCookieClient()
        {
            var handler = CreateMessageHandlerInternal(null);
            var jar = CookieJar ?? new CookieContainer();

            if (handler is SocketsHttpHandler sockets)
            {
                sockets.UseCookies = true;
                sockets.CookieContainer = jar;
            }
            else if (handler is HttpClientHandler classic)
            {
                classic.UseCookies = true;
                classic.CookieContainer = jar;
            }
            else
            {
                throw new NotSupportedException($"use_cookies requires a SocketsHttpHandler or an HttpClientHandler, not {handler.GetType().Name}.");
            }

            return CreateHttpClientInternal(handler);
        }

        /// <summary>
        /// Key of the shared HttpClient, also part of the response cache key. Everything that shapes the client or its handler is in it :
        /// sharing must never change how a caller authenticates. A subclass whose handler depends on something else (client certificate, ...)
        /// must override this method and add it.
        /// </summary>
        /// <returns></returns>
        protected override string GetCacheKey()
        {
            return $"{GetType().AssemblyQualifiedName}|{HttpClientSettings.UseDefaultCredentials}|{DefaultClientTimeout.Ticks}|{_uniqueId}";
        }

        /// <summary>
        /// Key of a cached response : client key, method, resolved URL, every request header (but the ones listed in "ignore_headers") and body.
        /// Fields are length prefixed, then hashed so that secrets do not stay readable in the key.
        /// </summary>
        private async Task<string> BuildResponseCacheKeyAsync(HttpRequestMessage request, CacheSettings cache)
        {
            var ignored = new HashSet<string>(cache.IgnoreHeaders ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            var body = request.Content is null ? Array.Empty<byte>() : await request.Content.ReadAsByteArrayAsync();

            IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers = request.Headers;

            if (request.Content != null)
            {
                headers = headers.Concat(request.Content.Headers);
            }

            using var buffer = new MemoryStream();

            using (var writer = new BinaryWriter(buffer, Encoding.UTF8, true))
            {
                writer.Write(GetCacheKey());
                writer.Write(request.Method.Method);
                writer.Write(request.RequestUri?.OriginalString ?? string.Empty);

                foreach (var header in headers.Where(h => !ignored.Contains(h.Key)).OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase))
                {
                    var values = header.Value.ToArray();
                    writer.Write(header.Key.ToLowerInvariant());
                    writer.Write(values.Length);

                    foreach (var value in values)
                    {
                        writer.Write(value);
                    }
                }

                writer.Write(string.Empty); // end of headers
                writer.Write(body.Length);
                writer.Write(body);
            }

            using var sha = SHA256.Create();
            return "CACHE_" + Convert.ToBase64String(sha.ComputeHash(buffer.ToArray()));
        }

        /// <summary>
        /// Build request message
        /// </summary>
        /// <param name="data"></param>
        /// <returns></returns>
        public HttpRequestMessage BuildRequestMessage(dynamic data)
        {
            try
            {
                var resolvedUrl = SS(HttpClientSettings.Url, data);
                LastResolvedUrl = resolvedUrl;

                var msg = new HttpRequestMessage(new HttpMethod(HttpClientSettings.Method), resolvedUrl);

                msg.Content = (_contentHandler ?? new ContentHandler(HandlebarsProvider)).Content(data, HttpClientSettings.Content);

                // Check If Basic authentication 
                if (HttpClientSettings.AuthBasic is { })
                {
                    var basicAuth = Encoding.ASCII.GetBytes(HttpClientSettings.AuthBasic);
                    msg.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(basicAuth));
                }

                // Adding all headers
                if (HttpClientSettings.Headers is { })
                {
                    foreach (var item in HttpClientSettings.Headers)
                    {
                        msg.Headers.TryAddWithoutValidation(item.Key, SS(item.Value, data));
                    }
                }

                return msg;
            }
            catch (UriFormatException ex)
            {
                throw new YamlHttpClientException($"Invalid URI : '{SS(HttpClientSettings.Url, data)}'", ex);
            }
        }

        /// <summary>
        /// Send http request to server with parameters from config
        /// </summary>
        /// <param name="httpRequestMessage"></param>
        /// <returns></returns>
        public virtual Task<HttpResponseMessage> SendAsync(HttpRequestMessage httpRequestMessage)
        {
            return SendAsyncCore(httpRequestMessage, CancellationToken.None);
        }

        /// <summary>
        /// Send http request to server with parameters from config
        /// </summary>
        /// <param name="httpRequestMessage"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public virtual Task<HttpResponseMessage> SendAsync(HttpRequestMessage httpRequestMessage, CancellationToken cancellationToken)
        {
            return SendAsyncCore(httpRequestMessage, cancellationToken);
        }

        /// <summary>
        /// Send http request to server with parameters from config
        /// </summary>
        /// <param name="requestFactory"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> requestFactory, CancellationToken cancellationToken = default)
        {
            var cacheSettings = HttpClientSettings.Cache;
            string? cacheKey = null;

            // ==========================================
            // 1. VÉRIFICATION DU CACHE AVANT L'APPEL
            // ==========================================
            // A mocked response is never cached : a real call with the same request would receive it.
            // Nor is anything cached for a call that keeps cookies : the answer depends on a session the key cannot see.
            if (cacheSettings?.Enabled == true && HttpClientSettings.Mock?.Enabled != true && !KeepsCookies)
            {
                // On génère le message juste pour calculer la clé : URL, en-têtes et body compilés
                using var msgForCache = requestFactory();
                cacheKey = await BuildResponseCacheKeyAsync(msgForCache, cacheSettings);

                // Si on a un "Cache Hit"
                if (_httpResponseCache.TryGetValue(cacheKey, out CachedResponse cachedRes))
                {
                    // On reconstruit un HttpResponseMessage "frais" à partir des bytes en mémoire
                    var cachedHttpResponse = new HttpResponseMessage(cachedRes.StatusCode)
                    {
                        Content = new ByteArrayContent(cachedRes.ContentBytes)
                    };

                    if (!string.IsNullOrEmpty(cachedRes.ContentType))
                    {
                        cachedHttpResponse.Content.Headers.TryAddWithoutValidation("Content-Type", cachedRes.ContentType);
                    }

                    return cachedHttpResponse; // Sortie immédiate ! Zéro appel réseau.
                }
            }

            // ==========================================
            // 2. LOGIQUE D'APPEL RÉSEAU (AVEC RETRY)
            // ==========================================
            var retrySettings = HttpClientSettings.Retry;
            int maxAttempts = (retrySettings?.MaxRetries ?? 0) + 1;
            int delayMs = retrySettings?.DelayMilliseconds ?? 0;
            var codesToRetry = retrySettings?.RetryOnStatusCodes;

            Exception? lastException = null;
            HttpResponseMessage? finalResponse = null;

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                using var msg = requestFactory();

                try
                {
                    finalResponse = await SendAsyncCore(msg, cancellationToken);

                    if (attempt < maxAttempts && codesToRetry != null && codesToRetry.Contains((int)finalResponse.StatusCode))
                    {
                        finalResponse.Dispose();
                        await Task.Delay(delayMs, cancellationToken);
                        continue;
                    }

                    break; // Succès ou code d'erreur qu'on ne veut pas réessayer
                }
                catch (Exception ex) when (attempt < maxAttempts && IsRetryableException(ex, cancellationToken))
                {
                    lastException = ex;
                    await Task.Delay(delayMs, cancellationToken);
                }
            }

            if (finalResponse == null)
            {
                if (lastException != null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(lastException).Throw();
                throw new InvalidOperationException("La boucle de réessai a échoué.");
            }

            // ==========================================
            // 3. SAUVEGARDE DANS LE CACHE (SI ACTIVÉ)
            // ==========================================
            if (cacheSettings?.Enabled == true && finalResponse.IsSuccessStatusCode && cacheKey != null)
            {
                // ⚠️ ATTENTION : Lire le contenu consomme et détruit le Stream réseau !
                byte[] bytes = await finalResponse.Content.ReadAsByteArrayAsync();
                string? contentType = finalResponse.Content.Headers.ContentType?.ToString();

                // On sauvegarde notre objet "sûr" dans la RAM
                _httpResponseCache.Set(cacheKey, new CachedResponse
                {
                    StatusCode = finalResponse.StatusCode,
                    ContentBytes = bytes,
                    ContentType = contentType
                }, TimeSpan.FromSeconds(cacheSettings.TtlSeconds));

                // 🚀 MAGIE : On remplace le flux réseau détruit par un flux mémoire frais
                // pour que ton `HandleAsync` ou ton utilisateur puisse quand même lire la réponse.
                finalResponse.Content = new ByteArrayContent(bytes);
                if (!string.IsNullOrEmpty(contentType))
                {
                    finalResponse.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
                }
            }

            return finalResponse;
        }

        private static bool IsRetryableException(Exception ex, CancellationToken ct)
        {
            if (ex is HttpRequestException) return true;
            if (ex is TaskCanceledException && !ct.IsCancellationRequested) return true;
            return false;
        }

        private async Task<HttpResponseMessage> SendAsyncCore(HttpRequestMessage httpRequestMessage, CancellationToken cancellationToken)
        {
            // ==========================================
            // 🐒 CHAOS INJECTION (Handles ALL requests, regardless of their origin)
            // ==========================================
            var chaos = HttpClientSettings.Chaos;
            if (chaos?.Enabled == true)
            {
                // 1. Forced delay
                if (chaos.DelayMilliseconds.HasValue)
                {
                    await Task.Delay(chaos.DelayMilliseconds.Value, cancellationToken);
                }

#if NET6_0_OR_GREATER
                int chance = Random.Shared.Next(1, 101);
#else
                int chance = _threadLocalRandom.Value!.Next(1, 101);
#endif

                if (chance <= chaos.InjectionRatePercentage)
                {
                    // 2. Violent network failure (Timeout, DNS lost, etc.)
                    if (chaos.SimulateNetworkException)
                    {
                        throw new HttpRequestException("🐒 CHAOS MONKEY: Pure network failure simulation.");
                    }

                    // 3. Bad HTTP status code (503, 500, etc.)
                    if (chaos.SimulateStatusCode.HasValue)
                    {
                        return new HttpResponseMessage((System.Net.HttpStatusCode)chaos.SimulateStatusCode.Value)
                        {
                            RequestMessage = httpRequestMessage, // Keep the reference for debugging purposes
                            Content = new StringContent("🐒 CHAOS MONKEY: Error response simulated by YAML configuration.")
                        };
                    }
                }
            }

            // ==========================================
            // MOCK MODE: Return a fake response without any network call
            // ==========================================
            var mock = HttpClientSettings.Mock;
            if (mock?.Enabled == true)
            {
                var mockResponse = new HttpResponseMessage((System.Net.HttpStatusCode)mock.StatusCode);

                if (mock.Body != null)
                {
                    mockResponse.Content = new StringContent(mock.Body, System.Text.Encoding.UTF8, "application/json");
                }

                if (mock.Headers != null)
                {
                    foreach (var header in mock.Headers)
                    {
                        // Try response headers first, then content headers
                        if (!mockResponse.Headers.TryAddWithoutValidation(header.Key, header.Value))
                        {
                            mockResponse.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value);
                        }
                    }
                }

                return mockResponse;
            }


            // ==========================================
            // NORMAL CALL (If the monkey hasn't struck)
            // ==========================================
            using var cookieClient = KeepsCookies ? CreateCookieClient() : null;
            var client = cookieClient ?? GetHttpClient();

            try
            {
                return await client.SendAsync(httpRequestMessage, cancellationToken);
            }
            catch (InvalidOperationException ex)
            {
                // Existing URI exception handling
                throw new YamlHttpClientException($"Invalid URI: '{SS(HttpClientSettings.Url, httpRequestMessage.RequestUri)}'", ex);
            }
        }

        /// <summary>
        /// Auto call a web url with settings from config and any data to work with.
        /// </summary>
        /// <param name="data"></param>
        /// <returns></returns>
        public Task<HttpResponseMessage> AutoCallAsync(dynamic data)
        {
            return AutoCallAsync(data, CancellationToken.None);
        }

        /// <summary>
        /// Auto call a web url with settings from config and any data to work with.
        /// </summary>
        /// <param name="data"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public Task<HttpResponseMessage> AutoCallAsync(dynamic data, CancellationToken cancellationToken)
        {
            LastResolvedUrl = SS(HttpClientSettings.Url, data);

            return SendAsync(() => BuildRequestMessage(data), cancellationToken);
        }

        /// <summary>
        /// Check response from check_response settings in yaml config
        /// </summary>
        /// <param name="response"></param>
        /// <returns></returns>
        public Task CheckResponseAsync(HttpResponseMessage response)
        {
            return CheckResponseAsync(response, CancellationToken.None);
        }

        /// <summary>
        /// Check response from check_response settings in yaml config
        /// </summary>
        /// <param name="response"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public async Task CheckResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            var checkSettings = HttpClientSettings.CheckResponse;

            if (checkSettings == null) return;

            bool hasContainsAny = checkSettings.ThrowExceptionIfBodyContainsAny?.Any() == true;
            bool hasNotContainsAll = checkSettings.ThrowExceptionIfBodyNotContainAll?.Any() == true;

            if (!hasContainsAny && !hasNotContainsAll) return;

#if NETCOREAPP3_1
            string body = await response.Content.ReadAsStringAsync();
#else
            string body = await response.Content.ReadAsStringAsync(cancellationToken);
#endif
            if (hasContainsAny)
            {
                foreach (var item in checkSettings.ThrowExceptionIfBodyContainsAny!)
                {
                    if (body.Contains(item, StringComparison.Ordinal))
                    {
                        throw new ThrowExceptionIfBodyContainsAny(item);
                    }
                }
            }

            if (hasNotContainsAll)
            {
                foreach (var item in checkSettings.ThrowExceptionIfBodyNotContainAll!)
                {
                    if (!body.Contains(item, StringComparison.Ordinal))
                    {
                        throw new ThrowExceptionIfBodyNotContainAll(item);
                    }
                }
            }
        }

        /// <summary>
        /// Message handler
        /// </summary>
        /// <param name="proxyUrl"></param>
        /// <returns></returns>
        protected override HttpMessageHandler CreateMessageHandler(string? proxyUrl = null)
        {
            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(15),
                AllowAutoRedirect = true,
                // The client is shared between callers : a cookie received by one must never be sent for another.
                UseCookies = false
            };

            if (HttpClientSettings.UseDefaultCredentials)
            {
                handler.Credentials = System.Net.CredentialCache.DefaultCredentials;
            }

            if (!string.IsNullOrEmpty(proxyUrl))
            {
                handler.UseProxy = true;
                handler.Proxy = new WebProxy(proxyUrl);

                if (HttpClientSettings.UseDefaultCredentials)
                {
                    handler.DefaultProxyCredentials = System.Net.CredentialCache.DefaultCredentials;
                }
            }

            return handler;
        }

        /// <summary>
        /// Sustitute data with Stubble
        /// </summary>
        /// <param name="value">Value with placeholders {{example}}</param>
        /// <param name="data">Any data object to search from</param>
        /// <returns></returns>
        private string SS(string value, object data)
        {
            var comp = HandlebarsProvider.CompileWithCache(value);
            return comp(data);
        }
    }
}
