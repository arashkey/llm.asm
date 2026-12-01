namespace OllamaBridge;

// Subset of the Ollama REST API (https://github.com/ollama/ollama/blob/main/docs/api.md).
// JSON names are snake_case via the naming policy set in Program.cs; unknown fields are ignored.

public sealed record ChatMessage(string Role, string? Content);

public sealed record ModelOptions(int? NumPredict);

public sealed record ChatRequest(string? Model, List<ChatMessage>? Messages, bool? Stream, bool? Think, ModelOptions? Options);

public sealed record GenerateRequest(string? Model, string? Prompt, string? System, bool? Stream, bool? Think, ModelOptions? Options);

/// <summary>One NDJSON line of /api/chat (Message set) or /api/generate (Response set).</summary>
public sealed record OllamaChunk(
    string Model,
    string CreatedAt,
    ChatMessage? Message,
    string? Response,
    bool Done,
    string? DoneReason = null,
    long? TotalDuration = null,
    long? LoadDuration = null,
    int? PromptEvalCount = null,
    long? PromptEvalDuration = null,
    int? EvalCount = null,
    long? EvalDuration = null);
