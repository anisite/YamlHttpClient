using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using YamlDotNet.Serialization;
using YamlHttpClient.Settings;
using YamlHttpClient.Utils;

namespace YamlHttpClient.Tests
{
    /// <summary>
    /// "use_cookies" : a cookie jar private to one call, or to one execution of a client set. Real local server, so that redirects and the cookie jar are those of .NET.
    /// </summary>
    [TestClass]
    public class CookieSessionTests
    {
        private sealed class Server : IDisposable
        {
            private readonly HttpListener _listener = new HttpListener();
            private int _logins;

            public string Url { get; }
            public int Requests { get; private set; }

            public Server()
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                Url = $"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}";
                probe.Stop();
                _listener.Prefixes.Add(Url + "/");
                _listener.Start();
                _ = Task.Run(ServeAsync);
            }

            private async Task ServeAsync()
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext context;

                    try
                    {
                        context = await _listener.GetContextAsync();
                    }
                    catch (Exception)
                    {
                        return;
                    }

                    Requests++;
                    var path = context.Request.Url!.AbsolutePath;
                    var cookie = context.Request.Headers["Cookie"] ?? "none";

                    if (path == "/login")
                    {
                        context.Response.AppendHeader("Set-Cookie", $"session=s{++_logins}; Path=/; HttpOnly");
                    }

                    if (path == "/redirect")
                    {
                        context.Response.AppendHeader("Set-Cookie", "session=redirected; Path=/");
                        context.Response.StatusCode = 302;
                        context.Response.AppendHeader("Location", "/data");
                    }
                    else
                    {
                        context.Response.ContentType = "application/json";
                        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { cookie }));
                        context.Response.OutputStream.Write(body, 0, body.Length);
                    }

                    context.Response.Close();
                }
            }

            public void Dispose() => _listener.Close();
        }

        private static string Cookie(string json) => JsonDocument.Parse(json).RootElement.GetProperty("cookie").GetString()!;

        private static async Task<string> CallAsync(HttpClientSettings settings)
        {
            using var response = await new YamlHttpClientFactory(settings).AutoCallAsync(new { });
            return Cookie(await response.Content.ReadAsStringAsync());
        }

        private static HttpClientSettings Get(string url, bool useCookies) => new HttpClientSettings { Method = "GET", Url = url, UseCookies = useCookies };

        [TestMethod]
        public async Task Redirect_LosesTheCookie_ByDefault()
        {
            using var server = new Server();

            Assert.AreEqual("none", await CallAsync(Get(server.Url + "/redirect", false)));
        }

        [TestMethod]
        public async Task Redirect_KeepsTheCookie_WithUseCookies()
        {
            using var server = new Server();

            Assert.AreEqual("session=redirected", await CallAsync(Get(server.Url + "/redirect", true)));
        }

        [TestMethod]
        public async Task SingleCall_NeverKeepsTheCookie_ForTheNextOne()
        {
            using var server = new Server();

            await CallAsync(Get(server.Url + "/login", true));
            var next = await CallAsync(Get(server.Url + "/login", true));

            Assert.AreEqual("none", next);
        }

        [TestMethod]
        public async Task UseCookies_DisablesTheResponseCache()
        {
            using var server = new Server();
            var settings = Get(server.Url + "/data", true);
            settings.Cache = new CacheSettings { Enabled = true, TtlSeconds = 60 };

            await CallAsync(settings);
            await CallAsync(settings);

            Assert.AreEqual(2, server.Requests);
        }

        [TestMethod]
        public void UseCookies_IsReadFromYaml()
        {
            var settings = new YamlHttpClientConfigBuilder().LoadFromString(
                "http_client:\n  a:\n    method: GET\n    url: http://localhost\n    use_cookies: true\n", "a");

            Assert.IsTrue(settings.UseCookies);
        }

#if NET6_0_OR_GREATER
        private static YamlHttpClientConfigBuilder Sets(string url) => new DeserializerBuilder().IgnoreUnmatchedProperties().Build()
            .Deserialize<YamlHttpClientConfigBuilder>($@"
http_client:
  login:
    method: GET
    url: {url}/login
  data:
    method: GET
    url: {url}/data
http_client_set:
  session:
    use_cookies: true
    sequence:
      - http_client: login
      - http_client: data
  dataOnly:
    use_cookies: true
    sequence:
      - http_client: data
  withoutCookies:
    sequence:
      - http_client: login
      - http_client: data
");

        private static async Task<string> RunAsync(string set, YamlHttpClientConfigBuilder config)
        {
            var orchestrator = new YamlHttpOrchestrator(YamlHttpClientFactory.CreateDefaultHandleBars());
            var result = await orchestrator.ExecuteSetAsync(set, config, new { });
            return JsonDocument.Parse(result).RootElement.GetProperty("data").GetProperty("body").GetProperty("cookie").GetString()!;
        }

        [TestMethod]
        public async Task Set_SharesTheCookie_BetweenItsSteps()
        {
            using var server = new Server();

            Assert.AreEqual("session=s1", await RunAsync("session", Sets(server.Url)));
        }

        [TestMethod]
        public async Task Set_NeverSharesTheCookie_BetweenExecutions()
        {
            using var server = new Server();
            var config = Sets(server.Url);

            var first = await RunAsync("session", config);
            var second = await RunAsync("session", config);
            var without = await RunAsync("dataOnly", config);

            Assert.AreEqual("session=s1", first);
            Assert.AreEqual("session=s2", second);
            Assert.AreEqual("none", without);
        }

        [TestMethod]
        public async Task Set_DoesNotKeepCookies_ByDefault()
        {
            using var server = new Server();

            Assert.AreEqual("none", await RunAsync("withoutCookies", Sets(server.Url)));
        }
#endif
    }
}
