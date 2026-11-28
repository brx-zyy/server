using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Net.Http.Json;
using Spacebar.Sdk.Core;
using Spacebar.Tests.Abstractions;
using Spacebar.Tests.Extensions;
using Spacebar.Tests.Fixtures;
using Xunit.Microsoft.DependencyInjection.Abstracts;

namespace Spacebar.Tests.Tests;

public class EmbedSsrfTests(ITestOutputHelper testOutputHelper, TestFixture fixture)
    : TestBed<TestFixture>(testOutputHelper, fixture), IAsyncLifetime {
    private readonly UserAbstraction _users = fixture.GetRequiredService<UserAbstraction>(testOutputHelper);
    private AuthenticatedSpacebarClient _client = null!;
    private string _channelId = null!;

    public async ValueTask InitializeAsync() {
        _client = await _users.GetSharedUser();
        var guild = await _client.CreateGuild(new() { Name = "SSRF isolated test guild" });
        var channel = await _client.GetGuild(guild.Id).CreateChannelAsync(new() {
            Name = "ssrf-test",
            Type = 0
        });
        _channelId = channel.Id;
    }

    [Fact]
    public async Task AuthenticatedUserMessageCanTriggerLoopbackEmbedFetch() {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var requests = new List<string>();

        var serverTask = Task.Run(async () => {
            for (var i = 0; i < 2; i++) {
                using var client = await listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync();
                if (requestLine is null) throw new InvalidOperationException("Missing HTTP request line");
                requests.Add(requestLine);
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }

                var method = requestLine.Split(' ')[0];
                const string html = "<html><head><meta property=\"og:title\" content=\"SPACEBAR_LOOPBACK_MARKER_7f31a9\"/><meta property=\"og:description\" content=\"controlled local test\"/></head><body>local test</body></html>";
                var body = method == "HEAD" ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(html);
                var headers = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\n" +
                    "Content-Type: text/html; charset=utf-8\r\n" +
                    $"Content-Length: {Encoding.UTF8.GetByteCount(html)}\r\n" +
                    "Connection: close\r\n\r\n");
                await stream.WriteAsync(headers);
                if (body.Length > 0) await stream.WriteAsync(body);
                await stream.FlushAsync();
            }
        });

        var url = $"http://127.0.0.1:{port}/spacebar-ssrf-marker";
        await Assert.HttpSuccess(await _client.ApiHttpClient.PostAsJsonAsync(
            $"channels/{_channelId}/messages",
            new JsonObject { ["content"] = url },
            cancellationToken: TestContext.Current.CancellationToken));

        await serverTask.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Contains(requests, x => x.StartsWith("HEAD ", StringComparison.Ordinal));
        Assert.Contains(requests, x => x.StartsWith("GET ", StringComparison.Ordinal));
        testOutputHelper.WriteLine("Authenticated message API triggered loopback requests: " + string.Join(" | ", requests));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
