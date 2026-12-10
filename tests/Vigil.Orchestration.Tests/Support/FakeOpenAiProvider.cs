using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Vigil.Orchestration.Tests.Support;

/// <summary>
/// A local OpenAI-compatible endpoint (<c>/v1/chat/completions</c>) for tests of the worker's live client pipeline. It
/// answers every call with one assistant message and fixed usage, and sends the response headers a LiteLLM proxy in
/// front of Azure OpenAI sends (the served model forwarded with the <c>llm_provider-</c> prefix, the gateway's cost and
/// call id), unless <see cref="Headers"/> is emptied.
/// </summary>
public sealed class FakeOpenAiProvider : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpListener _listener = new();
    private readonly Task _loop;
    private readonly Func<string> _content;

    public FakeOpenAiProvider(Func<string> content)
    {
        _content = content;
        Port = FreePort();
        _listener.Prefixes.Add($"http://localhost:{Port}/");
        _listener.Start();
        _loop = Task.Run(ServeAsync);
    }

    public int Port { get; }

    public Uri Endpoint => new($"http://localhost:{Port}/v1");

    /// <summary>The model the body reports (LiteLLM: the alias the client asked for; OpenAI: the dated build).</summary>
    public string BodyModel { get; init; } = "gpt5_series/gpt-5-chat";

    public Dictionary<string, string> Headers { get; init; } = new()
    {
        ["llm_provider-x-ms-served-model"] = "gpt-chat-latest-2026-05-05",
        ["x-litellm-response-cost"] = "0.0105",
        ["x-litellm-call-id"] = "call-0001",
    };

    /// <summary>Usage of every response: 1,200 input tokens of which 1,000 cached; 300 output tokens of which 100 reasoning.</summary>
    public object Usage { get; init; } = new
    {
        prompt_tokens = 1200,
        completion_tokens = 300,
        total_tokens = 1500,
        prompt_tokens_details = new { cached_tokens = 1000 },
        completion_tokens_details = new { reasoning_tokens = 100 },
    };

    public ConcurrentQueue<string> Requests { get; } = new();

    public async ValueTask DisposeAsync()
    {
        _listener.Stop();
        _listener.Close();
        try
        {
            await _loop;
        }
        catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
        {
        }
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
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
            {
                Requests.Enqueue(await reader.ReadToEndAsync());
            }

            var body = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
            {
                ["id"] = $"chatcmpl-{Requests.Count}",
                ["object"] = "chat.completion",
                ["created"] = 1764950000,
                ["model"] = BodyModel,
                ["choices"] = new[] { new { index = 0, message = new { role = "assistant", content = _content() }, finish_reason = "stop" } },
                ["usage"] = Usage,
            }, Json);
            foreach (var (name, value) in Headers)
            {
                context.Response.Headers[name] = value;
            }

            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = body.Length;
            await context.Response.OutputStream.WriteAsync(body);
            context.Response.Close();
        }
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }
}
