using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using OpenCodeGoAdapter.Proxy;
using static HostEndToEnd.Scenario;

namespace HostEndToEnd;

internal sealed class TestProvider
{
    internal static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    public string Primary { get; } = Secret();
    public string Spare { get; } = Secret();
    public string Direct { get; } = Secret();
    public string Native { get; } = Secret();
    public string? RemoteSession { get; private set; }
    public string? NativeSession { get; private set; }
    public string? DirectSession { get; private set; }
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);
    public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static readonly byte[] Models = """{ "data": [ {"id":"probe-model"} ] }"""u8.ToArray();
    public static readonly byte[] Json = Encoding.UTF8.GetBytes("""
        { "choices":[{"message":{"content":"Ответ"}}], "usage":{"prompt_tokens":11,"completion_tokens":7} }
        """ + "\r\n");
    public static readonly byte[] Chat = Encoding.UTF8.GetBytes("""
        { "model":"probe-model", "messages":[{"role":"user","content":"Привет"}], "stream":false }
        """ + "\n");
    public static readonly byte[] FollowUp = Encoding.UTF8.GetBytes("""
        {"model":"probe-model","messages":[{"role":"user","content":"Привет"},{"role":"user","content":"Дальше"}],"stream":true}
        """);
    public static readonly byte[] Other = Encoding.UTF8.GetBytes("""
        {"model":"probe-model","messages":[{"role":"user","content":"Другой текст"}]}
        """);
    public static readonly byte[] Events = Encoding.UTF8.GetBytes(
        """data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call-test","type":"function","function":{"name":"probe","arguments":"{"}}]}}]}""" + "\r\n\r\n" +
        """data: {"choices":[{"index":0,"delta":{"content":"Живой поток"}}]}""" + "\n\n" +
        """data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"}"}}]}}]}""" + "\n\n" +
        """data: {"choices":[],"usage":{"prompt_tokens":13,"completion_tokens":5}}""" + "\n\ndata: [DONE]\n\n");
    // The client must see a complete tool delta and only the first byte of Ж before the producer continues.
    public static readonly int Split = Events.AsSpan().IndexOf("Ж"u8) + 1;

    public ExceptionDispatchInfo? Failure { get; private set; }

    public async Task HandleAsync(HttpContext context)
    {
        try { await RespondAsync(context); }
        catch (InvalidOperationException error)
        {
            Failure = ExceptionDispatchInfo.Capture(error);
            throw;
        }
    }

    private async Task RespondAsync(HttpContext context)
    {
        var number = Interlocked.Increment(ref _calls);
        var request = context.Request;
        var response = context.Response;
        var token = context.RequestAborted;
        Check(number <= 7 && request.IsHttps && request.Host.Host == TestTls.Provider, "provider destination");
        Check(request.Headers.Authorization == "Bearer " + (number switch
        {
            1 or 2 => Primary, 3 or 4 => Spare, 5 => Direct, _ => Native
        }), "provider key isolation");
        Check(!request.Headers.Keys.Any(HostProtocol.IsReserved) && !request.Headers.ContainsKey("x-interaction-id") &&
            !request.Headers.ContainsKey("x-opencode-session-id") && !request.Headers.ContainsKey("x-test-private"),
            "hop headers");
        response.Headers["X-Adapter-Debug"] = "discard";
        response.Headers[HostProtocol.SourceHeader] = "host"; // A provider cannot forge the relay's source.
        response.Headers["x-ratelimit-remaining-requests"] = "9";
        response.ContentType = "application/json";
        if (number == 1)
        {
            Check(request.Method == "GET" && request.Path == "/test/v1/models" &&
                !request.Headers.ContainsKey("x-opencode-session"), "models request");
            await response.Body.WriteAsync(Models, token);
            return;
        }
        Check(request.Method == "POST" && request.Path == "/test/v1/chat/completions" &&
            request.ContentType?.StartsWith("application/json", StringComparison.Ordinal) == true, "chat request");
        using var received = new MemoryStream();
        await request.Body.CopyToAsync(received, token);
        var expected = number switch { 4 => FollowUp, 7 => Other, _ => Chat };
        Check(received.ToArray().SequenceEqual(expected), "chat body bytes");
        var session = request.Headers["x-opencode-session"].ToString();
        Check(Guid.TryParseExact(session, "D", out _), "session GUID");
        if (number == 2)
        {
            RemoteSession = session;
            response.StatusCode = 429;
            response.Headers.RetryAfter = "120";
            await response.WriteAsync("discard-retry", token);
            return;
        }
        if (number is 3 or 4) Check(session == RemoteSession, "retry and Copilot session");
        if (number == 5) DirectSession = session;
        if (number == 6) NativeSession = session;
        if (number == 7) Check(session == NativeSession, "native session continuity");
        if (number != 4)
        {
            await response.Body.WriteAsync(Json, token);
            return;
        }
        Check(Split > 1 && request.Headers.Accept == "text/event-stream", "SSE negotiation");
        response.ContentType = "text/event-stream; charset=utf-8";
        await response.Body.WriteAsync(Events.AsMemory(0, Split), token);
        await response.Body.FlushAsync(token);
        await Resume.Task.WaitAsync(TimeSpan.FromSeconds(12), token);
        await response.Body.WriteAsync(Events.AsMemory(Split), token);
    }
}
