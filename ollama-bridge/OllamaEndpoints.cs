using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;

namespace OllamaBridge;

public static class OllamaEndpoints
{
    private const string ApiVersion = "0.12.0"; // Ollama release whose API this bridge mirrors
    private const string NdJson = "application/x-ndjson";
    private const string Json = "application/json";
    private const string Assistant = "assistant";

    public static void MapOllamaEndpoints(this WebApplication app)
    {
        app.MapMethods("/", ["GET", "HEAD"], () => Results.Text("Ollama is running"));
        app.MapGet("/api/version", () => new { Version = ApiVersion });
        app.MapGet("/api/tags", (IOptions<BridgeOptions> o) => new { Models = new[] { ModelEntry(o.Value) } });
        app.MapGet("/api/ps", (IOptions<BridgeOptions> o) => new { Models = new[] { ModelEntry(o.Value) } });
        app.MapPost("/api/show", () => new
        {
            Modelfile = "",
            Parameters = "",
            Template = "",
            Details = ModelDetails(),
            ModelInfo = new { },
            Capabilities = new[] { "completion", "thinking" },
        });
        app.MapPost("/api/chat", ChatAsync);
        app.MapPost("/api/generate", GenerateAsync);
    }

    private static object ModelEntry(BridgeOptions o) => new
    {
        Name = o.ModelName,
        Model = o.ModelName,
        ModifiedAt = DateTime.UtcNow.ToString("o"),
        Size = 0,
        Digest = "asm-llm-os",
        Details = ModelDetails(),
    };

    private static object ModelDetails() => new
    {
        Format = "asmbin",
        Family = "qwen3",
        Families = new[] { "qwen3" },
        ParameterSize = "0.6B",
        QuantizationLevel = "Q8_0",
    };

    private static Task ChatAsync(HttpContext http, ChatRequest req, AsmLlmSession session, IOptions<BridgeOptions> o)
    {
        var model = req.Model ?? o.Value.ModelName;
        if (req.Messages is not { Count: > 0 }) // Ollama answers an empty chat with "model loaded"
            return WriteAsync(http, Json, Chunk(model, chat: true, "") with { Done = true, DoneReason = "load" });
        return RunTurnAsync(http, req.Stream ?? true, model, chat: true,
            sink => session.ChatAsync(req.Messages, req.Think ?? false, req.Options?.NumPredict, sink, http.RequestAborted));
    }

    private static Task GenerateAsync(HttpContext http, GenerateRequest req, AsmLlmSession session, IOptions<BridgeOptions> o)
    {
        var model = req.Model ?? o.Value.ModelName;
        if (string.IsNullOrWhiteSpace(req.Prompt))
            return WriteAsync(http, Json, Chunk(model, chat: false, "") with { Done = true, DoneReason = "load" });
        return RunTurnAsync(http, req.Stream ?? true, model, chat: false,
            sink => session.GenerateAsync(req.Prompt, req.System, req.Think ?? false, req.Options?.NumPredict, sink, http.RequestAborted));
    }

    private static async Task RunTurnAsync(
        HttpContext http, bool stream, string model, bool chat, Func<Func<string, Task>, Task<TurnResult>> turn)
    {
        var started = Stopwatch.GetTimestamp();
        TurnResult result;
        try
        {
            result = await turn(stream ? piece => WriteAsync(http, NdJson, Chunk(model, chat, piece)) : _ => Task.CompletedTask);
        }
        catch (ArgumentException e)
        {
            await ErrorAsync(http, StatusCodes.Status400BadRequest, e.Message);
            return;
        }
        catch (OsUnavailableException e)
        {
            await ErrorAsync(http, StatusCodes.Status503ServiceUnavailable, e.Message);
            return;
        }

        var final = Chunk(model, chat, stream ? "" : result.Text) with
        {
            Done = true,
            DoneReason = result.Truncated ? "length" : "stop",
            TotalDuration = (long)Stopwatch.GetElapsedTime(started).TotalNanoseconds,
            LoadDuration = 0,
            PromptEvalCount = result.PromptTokens,
            PromptEvalDuration = result.PromptNs,
            EvalCount = result.EvalTokens,
            EvalDuration = result.EvalNs,
        };
        if (!http.RequestAborted.IsCancellationRequested)
            await WriteAsync(http, stream ? NdJson : Json, final);
    }

    private static OllamaChunk Chunk(string model, bool chat, string text) => new(
        model,
        DateTime.UtcNow.ToString("o"),
        chat ? new ChatMessage(Assistant, text) : null,
        chat ? null : text,
        Done: false);

    private static Task ErrorAsync(HttpContext http, int status, string message)
    {
        if (!http.Response.HasStarted)
            http.Response.StatusCode = status;
        return WriteAsync(http, Json, new { Error = message });
    }

    /// <summary>Writes one JSON value plus a newline and flushes, so NDJSON streams token by token.</summary>
    private static async Task WriteAsync(HttpContext http, string contentType, object value)
    {
        if (!http.Response.HasStarted)
            http.Response.ContentType = contentType;
        var json = http.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        await JsonSerializer.SerializeAsync(http.Response.Body, value, value.GetType(), json, http.RequestAborted);
        await http.Response.WriteAsync("\n", http.RequestAborted);
        await http.Response.Body.FlushAsync(http.RequestAborted);
    }
}
