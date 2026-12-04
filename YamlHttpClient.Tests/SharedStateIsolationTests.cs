using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using YamlHttpClient.Settings;
using YamlHttpClient.Utils;

namespace YamlHttpClient.Tests
{
    /// <summary>
    /// The response cache and the HttpClient pool are static : two callers must never share what their settings or headers make different.
    /// </summary>
    [TestClass]
    public class SharedStateIsolationTests
    {
        private sealed class EchoHandler : HttpMessageHandler
        {
            public int CallCount { get; private set; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                CallCount++;
                var caller = request.Headers.TryGetValues("Authorization", out var values) ? string.Join(",", values) : "anonymous";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"response for {caller}") });
            }
        }

        private sealed class EchoFactory : YamlHttpClientFactory
        {
            private readonly HttpMessageHandler _handler;

            public EchoFactory(HttpClientSettings settings, HttpMessageHandler handler) : base(settings) => _handler = handler;

            protected override HttpMessageHandler CreateMessageHandler(string? proxyUrl = null) => _handler;
        }

        private sealed class ProbeFactory : YamlHttpClientFactory
        {
            public ProbeFactory(HttpClientSettings settings) : base(settings) { }

            public HttpMessageHandler BuildHandler() => CreateMessageHandler();
        }

        private static HttpClientSettings Cached(string url, string authorization, string? correlation = null, List<string>? ignored = null)
        {
            var headers = new Dictionary<string, string> { { "Authorization", authorization } };

            if (correlation != null)
            {
                headers.Add("X-Correlation-Id", correlation);
            }

            return new HttpClientSettings
            {
                Method = "GET",
                Url = url,
                Headers = headers,
                Cache = new CacheSettings { Enabled = true, TtlSeconds = 60, IgnoreHeaders = ignored }
            };
        }

        private static string UniqueUrl() => $"http://localhost/isolation-{Guid.NewGuid()}";

        private static async Task<string> CallAsync(YamlHttpClientFactory factory)
        {
            using var response = await factory.AutoCallAsync(new { });
            return await response.Content.ReadAsStringAsync();
        }

        [TestMethod]
        public async Task Cache_IsNotShared_WhenHeadersDiffer()
        {
            var url = UniqueUrl();
            var handler = new EchoHandler();

            var first = await CallAsync(new EchoFactory(Cached(url, "key-A"), handler));
            var second = await CallAsync(new EchoFactory(Cached(url, "key-B"), handler));

            Assert.AreEqual("response for key-A", first);
            Assert.AreEqual("response for key-B", second);
            Assert.AreEqual(2, handler.CallCount);
        }

        [TestMethod]
        public async Task Cache_IsShared_WhenHeadersAreIdentical()
        {
            var url = UniqueUrl();
            var handler = new EchoHandler();

            await CallAsync(new EchoFactory(Cached(url, "key-A"), handler));
            await CallAsync(new EchoFactory(Cached(url, "key-A"), handler));

            Assert.AreEqual(1, handler.CallCount);
        }

        [TestMethod]
        public async Task Cache_IsNotShared_WhenDefaultCredentialsDiffer()
        {
            var url = UniqueUrl();
            var handler = new EchoHandler();
            var windows = Cached(url, "key-A");
            windows.UseDefaultCredentials = true;

            await CallAsync(new EchoFactory(windows, handler));
            await CallAsync(new EchoFactory(Cached(url, "key-A"), handler));

            Assert.AreEqual(2, handler.CallCount);
        }

        [TestMethod]
        public async Task Cache_IgnoredHeader_DoesNotSplitTheCache()
        {
            var url = UniqueUrl();
            var handler = new EchoHandler();
            var ignored = new List<string> { "x-correlation-id" };

            await CallAsync(new EchoFactory(Cached(url, "key-A", "1", ignored), handler));
            await CallAsync(new EchoFactory(Cached(url, "key-A", "2", ignored), handler));
            var other = await CallAsync(new EchoFactory(Cached(url, "key-B", "3", ignored), handler));

            Assert.AreEqual("response for key-B", other);
            Assert.AreEqual(2, handler.CallCount);
        }

        [TestMethod]
        public async Task Cache_MockedResponse_IsNeverServedToARealCall()
        {
            var url = UniqueUrl();
            var handler = new EchoHandler();
            var mocked = Cached(url, "key-A");
            mocked.Mock = new MockSettings { Enabled = true, StatusCode = 200, Body = "mocked" };

            var first = await CallAsync(new EchoFactory(mocked, handler));
            var second = await CallAsync(new EchoFactory(Cached(url, "key-A"), handler));

            Assert.AreEqual("mocked", first);
            Assert.AreEqual("response for key-A", second);
        }

        [TestMethod]
        public void Cache_IgnoreHeaders_IsReadFromYaml()
        {
            var settings = new YamlHttpClientConfigBuilder().LoadFromString(
                "http_client:\n  a:\n    method: GET\n    url: http://localhost\n    cache:\n      enabled: true\n      ignore_headers: [ X-Correlation-Id ]\n", "a");

            CollectionAssert.AreEqual(new List<string> { "X-Correlation-Id" }, settings.Cache!.IgnoreHeaders);
        }

        [TestMethod]
        public void HttpClient_IsNotShared_WhenDefaultCredentialsDiffer()
        {
            var url = UniqueUrl();
            var with = new YamlHttpClientFactory(new HttpClientSettings { Method = "GET", Url = url, UseDefaultCredentials = true });
            var without = new YamlHttpClientFactory(new HttpClientSettings { Method = "GET", Url = url });

            Assert.AreNotSame(with.GetHttpClient(), without.GetHttpClient());
        }

        [TestMethod]
        public void HttpClient_IsNotShared_WhenTimeoutsDiffer()
        {
            var settings = new HttpClientSettings { Method = "GET", Url = UniqueUrl() };
            var slow = new YamlHttpClientFactory(settings, TimeSpan.FromSeconds(90));
            var fast = new YamlHttpClientFactory(settings, TimeSpan.FromSeconds(5));

            Assert.AreEqual(TimeSpan.FromSeconds(90), slow.GetHttpClient().Timeout);
            Assert.AreEqual(TimeSpan.FromSeconds(5), fast.GetHttpClient().Timeout);
        }

        [TestMethod]
        public void HttpClient_IsNotShared_BetweenFactoryTypes()
        {
            var settings = new HttpClientSettings { Method = "GET", Url = UniqueUrl() };

            var custom = new EchoFactory(settings, new EchoHandler()).GetHttpClient();
            var standard = new YamlHttpClientFactory(settings).GetHttpClient();

            Assert.AreNotSame(custom, standard);
        }

        [TestMethod]
        public void HttpClient_DoesNotKeepCookies_BetweenCallers()
        {
            using var handler = new ProbeFactory(new HttpClientSettings { Method = "GET", Url = UniqueUrl() }).BuildHandler();

            Assert.IsFalse(((SocketsHttpHandler)handler).UseCookies);
        }

        [TestMethod]
        public void HttpClient_IsStillShared_WhenSettingsAreIdentical()
        {
            var url = UniqueUrl();
            var first = new YamlHttpClientFactory(new HttpClientSettings { Method = "GET", Url = url, UseDefaultCredentials = true });
            var second = new YamlHttpClientFactory(new HttpClientSettings { Method = "POST", Url = url, UseDefaultCredentials = true });

            Assert.AreSame(first.GetHttpClient(), second.GetHttpClient());
        }
    }
}
