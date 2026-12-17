/*
 *  ZAssistant, the personal LLM Assistant.
 *  Copyright (C) 2026 by Sergey V. Zhdanovskih.
 *
 *  Licensed under the GNU General Public License (GPL) v3.
 *  See LICENSE file in the project root for full license information.
 */

using System;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using ZLMKit.MCP;

namespace ZLMKit.Tests;

/// <summary>
/// Contour integration tests of the MCPServer HTTP (Streamable) transport.
/// </summary>
[TestFixture]
public class MCPServerHttpTests
{
    private sealed class TestContext : IRuntimeContext
    {
        public string DefaultTimeFormat { get { return "yyyy-MM-dd HH:mm:ss"; } }
        public bool MemoryEnabled { get { return false; } }
        public bool ProfileEnabled { get { return false; } }
        public bool TasksEnabled { get { return false; } }
        public bool FTSEnabled { get { return false; } }
        public IMCPServer MCPServer { get { return null; } }
        public T Get<T>() where T : class { return null; }
    }

    private MCPServer fServer;
    private int fPort;
    private HttpClient fHttp;

    [OneTimeSetUp]
    public async Task SetupAsync()
    {
        fServer = new MCPServer();
        fServer.Context = new TestContext();
        fServer.InitFeatures(false);

        // Take a free port from the OS and release it for HttpListener
        using (var socket = new TcpListener(System.Net.IPAddress.Loopback, 0)) {
            socket.Start();
            fPort = ((System.Net.IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
        }

        await fServer.StartAsync("127.0.0.1", fPort, false, "*", false);
        fHttp = new HttpClient();
    }

    [OneTimeTearDown]
    public async Task TeardownAsync()
    {
        fHttp?.Dispose();
        if (fServer != null) await fServer.StopAsync();
    }

    private async Task<(System.Net.HttpStatusCode Status, bool HasSession, string Body)> PostAsync(string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await fHttp.PostAsync($"http://127.0.0.1:{fPort}/mcp/", content);
        string body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, response.Headers.Contains("Mcp-Session-Id"), body);
    }

    [Test]
    public async Task Initialize_Handshake()
    {
        var (status, _, body) = await PostAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2024-11-05\",\"capabilities\":{},\"clientInfo\":{\"name\":\"t\",\"version\":\"0\"}}}");

        Assert.AreEqual(System.Net.HttpStatusCode.OK, status);
        Assert.IsTrue(body.Contains("\"protocolVersion\":\"2024-11-05\""), body);
        Assert.IsTrue(body.Contains("\"serverInfo\""), body);
    }

    [Test]
    public async Task Ping_EmptyResult()
    {
        var (status, _, body) = await PostAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"ping\"}");

        Assert.AreEqual(System.Net.HttpStatusCode.OK, status);
        Assert.IsTrue(body.Contains("\"result\":{}"), body);
    }

    [Test]
    public async Task Notification_NoResponse()
    {
        var (status, _, body) = await PostAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");

        Assert.AreEqual(System.Net.HttpStatusCode.NoContent, status);
        Assert.IsEmpty(body);
    }

    [Test]
    public async Task ToolsList_RegisteredAgentTools()
    {
        var (status, _, body) = await PostAsync("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/list\"}");

        Assert.AreEqual(System.Net.HttpStatusCode.OK, status);
        Assert.IsTrue(body.Contains("\"get_current_time\""), body);
        Assert.IsTrue(body.Contains("\"expression_calculator\""), body);
        Assert.IsTrue(body.Contains("\"new_uid\""), body);
    }

    [Test]
    public async Task ToolsCall_CurrentTime()
    {
        var (status, _, body) = await PostAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"get_current_time\",\"arguments\":{}}}");

        Assert.AreEqual(System.Net.HttpStatusCode.OK, status);
        Assert.IsTrue(body.Contains("\"isError\":false"), body);
    }

    [Test]
    public async Task ToolsCall_UnknownTool_InvalidParams()
    {
        var (status, _, body) = await PostAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"tools/call\",\"params\":{\"name\":\"no_such_tool\",\"arguments\":{}}}");

        Assert.AreEqual(System.Net.HttpStatusCode.OK, status);
        Assert.IsTrue(body.Contains("-32602"), "unknown tool must be Invalid Params, got: " + body);
        Assert.IsFalse(body.Contains("\"isError\""), body);
    }

    [Test]
    public async Task ToolsCall_ArgsWithInitializeWord_NotTreatedAsInitialize()
    {
        // Regression [m3]: tool arguments containing the literal "initialize" string
        // must not be misinterpreted as an initialization request. The arguments JSON
        // below deliberately contains the raw substring "initialize".
        var (status, hasSession, body) = await PostAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":{\"name\":\"new_uid\",\"arguments\":{\"query\":\"say \\\"initialize\\\" now\"}}}");

        Assert.AreEqual(System.Net.HttpStatusCode.OK, status);
        Assert.IsFalse(hasSession, "tools/call must not be treated as initialize (no Mcp-Session-Id header)");
        Assert.IsTrue(body.Contains("\"isError\""), body);
    }
}


/// <summary>
/// Contour tests of the HTTP hardening [M9]: bearer token and CORS policy.
/// </summary>
[TestFixture]
public class MCPServerHttpHardeningTests
{
    private sealed class TestContext : IRuntimeContext
    {
        public string DefaultTimeFormat { get { return "yyyy-MM-dd HH:mm:ss"; } }
        public bool MemoryEnabled { get { return false; } }
        public bool ProfileEnabled { get { return false; } }
        public bool TasksEnabled { get { return false; } }
        public bool FTSEnabled { get { return false; } }
        public IMCPServer MCPServer { get { return null; } }
        public T Get<T>() where T : class { return null; }
    }

    private MCPServer fAuthServer;
    private int fAuthPort;
    private MCPServer fCorsServer;
    private int fCorsPort;
    private HttpClient fHttp;

    [OneTimeSetUp]
    public async Task SetupAsync()
    {
        fAuthServer = new MCPServer();
        fAuthServer.Context = new TestContext();
        fAuthServer.InitFeatures(false);
        fAuthPort = TakeFreePort();
        await fAuthServer.StartAsync("127.0.0.1", fAuthPort, false, "*", false, "s3cret");

        fCorsServer = new MCPServer();
        fCorsServer.Context = new TestContext();
        fCorsServer.InitFeatures(false);
        fCorsPort = TakeFreePort();
        await fCorsServer.StartAsync("127.0.0.1", fCorsPort, true, "http://allowed.example", false);

        fHttp = new HttpClient();
    }

    [OneTimeTearDown]
    public async Task TeardownAsync()
    {
        fHttp?.Dispose();
        if (fAuthServer != null) await fAuthServer.StopAsync();
        if (fCorsServer != null) await fCorsServer.StopAsync();
    }

    private static int TakeFreePort()
    {
        using var socket = new TcpListener(System.Net.IPAddress.Loopback, 0);
        socket.Start();
        int port = ((System.Net.IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        return port;
    }

    private async Task<System.Net.HttpStatusCode> PostRawAsync(int port, string url, string json, string authHeader)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        if (authHeader != null) request.Headers.TryAddWithoutValidation("Authorization", authHeader);
        using var response = await fHttp.SendAsync(request);
        return response.StatusCode;
    }

    [Test]
    public async Task Auth_NoToken_Unauthorized()
    {
        string url = $"http://127.0.0.1:{fAuthPort}/mcp/";
        Assert.AreEqual(System.Net.HttpStatusCode.Unauthorized,
            await PostRawAsync(fAuthPort, url, "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}", null));
    }

    [Test]
    public async Task Auth_WrongToken_Unauthorized()
    {
        string url = $"http://127.0.0.1:{fAuthPort}/mcp/";
        Assert.AreEqual(System.Net.HttpStatusCode.Unauthorized,
            await PostRawAsync(fAuthPort, url, "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}", "Bearer wrong"));
    }

    [Test]
    public async Task Auth_CorrectToken_Accepted()
    {
        string url = $"http://127.0.0.1:{fAuthPort}/mcp/";
        Assert.AreEqual(System.Net.HttpStatusCode.OK,
            await PostRawAsync(fAuthPort, url, "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}", "Bearer s3cret"));
    }

    private async Task<bool> HasCorsHeaderAsync(string origin)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{fCorsPort}/mcp/") {
            Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}", Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("Origin", origin);
        using var response = await fHttp.SendAsync(request);
        return response.Headers.Contains("Access-Control-Allow-Origin");
    }

    [Test]
    public async Task Cors_AllowedOrigin_Echoed()
    {
        Assert.IsTrue(await HasCorsHeaderAsync("http://allowed.example"));
    }

    [Test]
    public async Task Cors_DisallowedOrigin_NotAllowed()
    {
        Assert.IsFalse(await HasCorsHeaderAsync("http://evil.example"));
    }

    [Test]
    public async Task Cors_NoOriginHeader_NoWildcard()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{fCorsPort}/mcp/") {
            Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}", Encoding.UTF8, "application/json")
        };
        using var response = await fHttp.SendAsync(request);
        Assert.IsFalse(response.Headers.Contains("Access-Control-Allow-Origin"), "no wildcard fallback without Origin");
    }
}
