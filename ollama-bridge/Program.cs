using System.Text.Json;
using System.Text.Json.Serialization;
using OllamaBridge;

// Ollama-compatible HTTP API for the bare-metal asm-llm OS (02-baremetal-os),
// talking to the VM over its COM1 serial console.
var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<BridgeOptions>(builder.Configuration.GetSection(BridgeOptions.Section));
builder.Services.AddSingleton<SerialLink>();
builder.Services.AddSingleton<AsmLlmSession>();
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

// Browser-based UIs call the API from their own origin, like Ollama's OLLAMA_ORIGINS.
var corsOrigins = builder.Configuration.GetSection($"{BridgeOptions.Section}:CorsOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
{
    if (corsOrigins.Length == 0 || corsOrigins.Contains("*"))
        p.AllowAnyOrigin();
    else
        p.WithOrigins(corsOrigins);
    p.AllowAnyHeader().AllowAnyMethod();
}));

var app = builder.Build();
app.Use((ctx, next) =>
{
    // Ollama accepts JSON bodies without a Content-Type header (e.g. plain `curl -d`).
    if (HttpMethods.IsPost(ctx.Request.Method) && !ctx.Request.HasJsonContentType())
        ctx.Request.ContentType = "application/json";
    // Chrome Private Network Access: a page on another site may call localhost only with this opt-in.
    if (ctx.Request.Headers.ContainsKey("Access-Control-Request-Private-Network"))
        ctx.Response.Headers["Access-Control-Allow-Private-Network"] = "true";
    return next(ctx);
});
app.UseRouting(); // after the fix-up: routing rejects non-JSON bodies with 415
app.UseCors();
app.MapOllamaEndpoints();
app.Run();
