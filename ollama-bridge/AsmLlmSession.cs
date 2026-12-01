using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace OllamaBridge;

/// <summary>Result of one chat or generate request.</summary>
public sealed record TurnResult(
    string Text, bool Truncated, int PromptTokens, long PromptNs, int EvalTokens, long EvalNs);

/// <summary>The VM is off, the pipe is missing, or the OS stopped answering.</summary>
public sealed class OsUnavailableException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// Drives the asm-llm OS REPL (02-baremetal-os/kernel.asm) over its serial console:
/// sends user lines, streams the generated text back, and tracks which conversation
/// the OS KV-cache currently holds so follow-up chat turns reuse it.
/// </summary>
public sealed partial class AsmLlmSession(SerialLink link, IOptions<BridgeOptions> options, ILogger<AsmLlmSession> logger)
{
    // Byte sequences printed by kernel.asm (msg_* strings).
    private static readonly byte[] PromptMark = "\nasm-llm> "u8.ToArray();
    private static readonly byte[] ThinkOnAck = "think=1 (Qwen3 reasoning enabled)\n"u8.ToArray();
    private static readonly byte[] ThinkOffAck = "think=0 (direct answer mode)\n"u8.ToArray();
    private static readonly byte[] ClearAck = "[chat] history cleared (ctx=0/"u8.ToArray();
    private static readonly byte[] CtxFullMark = "[chat] context full, resetting KV-cache\n"u8.ToArray();
    private static readonly byte[] MoreNoneMark = "[chat] nothing to continue"u8.ToArray();
    private static readonly byte[] CutMark = "\n[cut at max_tokens"u8.ToArray();
    private static readonly byte[] StatsMark = "\n[asm-llm-os] prefill: "u8.ToArray();
    private static readonly byte[][] EndMarks = [CutMark, StatsMark];
    private static readonly byte[] EnterKey = "\r"u8.ToArray();
    private static readonly byte[] LineEcho = "\n"u8.ToArray();

    private const byte EraseKey = 127;          // DEL: backspace over serial, erases a half-typed line
    private const byte EmbeddedNewlineKey = 0x0B; // Ctrl-K: newline inside a prompt (EMBED_NL_KEY in os_constants.inc)
    private const string CommandGuard = " "; // keeps user text starting with '/' from running as an OS command
    private const long NsPerMs = 1_000_000;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<ChatMessage>? _history;        // conversation in the OS KV-cache, null = unknown
    private bool? _think;
    private bool _inSync;

    public Task<TurnResult> ChatAsync(
        IReadOnlyList<ChatMessage> messages, bool think, int? numPredict, Func<string, Task> onText, CancellationToken requestAborted)
    {
        var convo = messages
            .Where(m => m.Role is "system" or "user" or "assistant")
            .Select(m => new ChatMessage(m.Role, (m.Content ?? "").Trim()))
            .ToList();
        if (convo.Count == 0 || convo[^1].Role != "user")
            throw new ArgumentException("the last message must have role 'user'");
        var prior = convo[..^1];
        var next = ToLine(convo[^1].Content ?? "");

        return RunExclusiveAsync(async ct =>
        {
            await SetThinkAsync(think, ct);
            var line = next;
            if (!HistoryMatches(prior))
            {
                // The OS only accepts user lines, so an unknown history is replayed as one flattened prompt.
                await CommandAsync("/clear", ClearAck, ct);
                if (prior.Count > 0)
                {
                    logger.LogInformation("Chat history is not in the OS KV-cache; replaying {Count} messages as one prompt", convo.Count);
                    line = ToLine(string.Join("\n\n", convo.Select(m => $"{char.ToUpperInvariant(m.Role[0])}{m.Role[1..]}: {m.Content}")));
                }
            }
            _history = null;
            var (result, contextReset) = await AskAsync(line, numPredict, onText, ct);
            if (!contextReset)
                _history = [.. convo, new ChatMessage("assistant", result.Text.Trim())];
            return result;
        }, requestAborted);
    }

    /// <summary>
    /// True when the OS KV-cache already holds <paramref name="prior"/>. Assistant text is compared by
    /// role only, because clients often reformat replies (strip whitespace or think blocks).
    /// </summary>
    private bool HistoryMatches(List<ChatMessage> prior) =>
        _history is not null
        && _history.Count == prior.Count
        && _history.Zip(prior).All(p =>
            p.First.Role == p.Second.Role && (p.First.Role == "assistant" || p.First.Content == p.Second.Content));

    public Task<TurnResult> GenerateAsync(
        string prompt, string? system, bool think, int? numPredict, Func<string, Task> onText, CancellationToken requestAborted)
    {
        var line = ToLine(string.IsNullOrWhiteSpace(system) ? prompt : $"{system.Trim()}  {prompt}");
        return RunExclusiveAsync(async ct =>
        {
            await SetThinkAsync(think, ct);
            await CommandAsync("/clear", ClearAck, ct);
            _history = null;
            return (await AskAsync(line, numPredict, onText, ct)).Result;
        }, requestAborted);
    }

    private async Task<TurnResult> RunExclusiveAsync(Func<CancellationToken, Task<TurnResult>> turn, CancellationToken requestAborted)
    {
        await _gate.WaitAsync(requestAborted);
        try
        {
            // Not linked to requestAborted: once a line is sent the OS must be read back to its prompt.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(options.Value.RequestTimeoutSeconds));
            try
            {
                if (await link.EnsureConnectedAsync(timeout.Token))
                    _inSync = false;
                if (!_inSync)
                    await ResyncAsync(timeout.Token);
                return await turn(timeout.Token);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException or System.Net.Sockets.SocketException)
            {
                _inSync = false;
                _history = null;
                if (e is not OperationCanceledException)
                    await link.ResetAsync();
                logger.LogWarning(e, "asm-llm OS is not answering on {Transport}", options.Value.Transport);
                throw new OsUnavailableException($"asm-llm OS is not reachable on {options.Value.Transport}: {e.Message}", e);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Brings the REPL to a known state after connecting or after an error: waits until the OS
    /// stops printing (it may still be generating), erases any half-typed line, then runs /nothink.
    /// </summary>
    private async Task ResyncAsync(CancellationToken ct)
    {
        var o = options.Value;
        while (true)
        {
            await WaitForQuietAsync(TimeSpan.FromSeconds(o.CommandAttemptSeconds), ct);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(TimeSpan.FromSeconds(o.CommandAttemptSeconds));
            try
            {
                await link.WriteAsync(Enumerable.Repeat(EraseKey, o.EchoChunkBytes).ToArray(), attempt.Token);
                await CommandAsync("/nothink", ThinkOffAck, attempt.Token);
                break;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                logger.LogInformation("Waiting for the asm-llm> prompt...");
            }
        }
        _think = false;
        _inSync = true;
        logger.LogInformation("asm-llm OS is at its prompt");
    }

    private async Task WaitForQuietAsync(TimeSpan quiet, CancellationToken ct)
    {
        while (true)
        {
            link.Consume(link.Pending.Length);
            using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
            window.CancelAfter(quiet);
            try
            {
                await link.FillAsync(window.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task SetThinkAsync(bool think, CancellationToken ct)
    {
        if (_think == think)
            return;
        await CommandAsync(think ? "/think" : "/nothink", think ? ThinkOnAck : ThinkOffAck, ct);
        _think = think;
    }

    private async Task CommandAsync(string command, byte[] ack, CancellationToken ct)
    {
        await SendLineAsync(command, ct);
        await link.ReadUntilAsync(ack, ct);
        await link.ReadUntilAsync(PromptMark, ct);
    }

    /// <summary>Types a line, waiting for each chunk's echo so the UART FIFO never overflows.</summary>
    private async Task SendLineAsync(string line, CancellationToken ct)
    {
        var echo = Encoding.UTF8.GetBytes(line);
        var wire = echo.Select(b => b == (byte)'\n' ? EmbeddedNewlineKey : b).ToArray(); // the OS echoes it back as '\n'
        var chunk = options.Value.EchoChunkBytes;
        for (var i = 0; i < wire.Length; i += chunk)
        {
            var n = Math.Min(chunk, wire.Length - i);
            await link.WriteAsync(wire.AsMemory(i, n), ct);
            await link.ReadUntilAsync(echo.AsMemory(i, n), ct);
        }
        await link.WriteAsync(EnterKey, ct);
        await link.ReadUntilAsync(LineEcho, ct);
    }

    private async Task<(TurnResult Result, bool ContextReset)> AskAsync(
        string line, int? numPredict, Func<string, Task> onText, CancellationToken ct)
    {
        var text = new StringBuilder();
        var clientGone = false;
        async Task EmitAsync(string piece)
        {
            if (piece.Length == 0)
                return;
            text.Append(piece);
            if (clientGone)
                return;
            try
            {
                await onText(piece);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
                clientGone = true; // keep reading: the OS cannot be interrupted mid-reply
            }
        }

        await SendLineAsync(line, ct);
        var part = await ReadReplyAsync(EmitAsync, ct);
        var (promptTokens, promptNs) = (part.PromptTokens, part.PromptNs);
        var (evalTokens, evalNs, contextReset) = (part.EvalTokens, part.EvalNs, part.ContextReset);

        // The OS stops at its max_tokens (128 by default); /more continues the same reply.
        for (var n = 0;
             part.Cut && n < options.Value.MaxContinuations && !(numPredict > 0 && evalTokens >= numPredict);
             n++)
        {
            await SendLineAsync("/more", ct);
            part = await ReadReplyAsync(EmitAsync, ct);
            evalTokens += part.EvalTokens;
            evalNs += part.EvalNs;
            contextReset |= part.ContextReset;
        }
        return (new TurnResult(text.ToString(), part.Cut, promptTokens, promptNs, evalTokens, evalNs), contextReset);
    }

    private sealed record ReplyPart(bool Cut, bool ContextReset, int PromptTokens, long PromptNs, int EvalTokens, long EvalNs);

    /// <summary>Streams generated bytes until the OS prints its stats, then reads up to the next prompt.</summary>
    private async Task<ReplyPart> ReadReplyAsync(Func<string, Task> emit, CancellationToken ct)
    {
        var decoder = Encoding.UTF8.GetDecoder();
        var atStart = true;
        var contextReset = false;
        while (true)
        {
            if (atStart)
            {
                if (link.Pending.StartsWith(CtxFullMark))
                {
                    link.Consume(CtxFullMark.Length);
                    contextReset = true;
                    logger.LogWarning("OS context window was full; it dropped the conversation history");
                    continue;
                }
                if (link.Pending.StartsWith(MoreNoneMark))
                {
                    await link.ReadUntilAsync(PromptMark, ct);
                    return new ReplyPart(false, contextReset, 0, 0, 0, 0);
                }
                if (CtxFullMark.AsSpan().StartsWith(link.Pending) || MoreNoneMark.AsSpan().StartsWith(link.Pending))
                {
                    await link.FillAsync(ct);
                    continue;
                }
                atStart = false;
            }

            var end = FirstEndMark(link.Pending);
            var safe = end >= 0 ? end : link.Pending.Length - PartialEndMark(link.Pending);
            await emit(Decode(decoder, link.Pending[..safe], flush: end >= 0));
            link.Consume(safe);
            if (end >= 0)
                break;
            await link.FillAsync(ct);
        }

        var tail = Encoding.UTF8.GetString(await link.ReadUntilAsync(PromptMark, ct));
        var prefill = PrefillStats().Match(tail);
        var decode = DecodeStats().Match(tail);
        return new ReplyPart(
            tail.StartsWith("\n[cut at max_tokens", StringComparison.Ordinal),
            contextReset,
            ParseInt(prefill), ParseNs(prefill),
            ParseInt(decode), ParseNs(decode));
    }

    private static string Decode(Decoder decoder, ReadOnlySpan<byte> bytes, bool flush)
    {
        var chars = new char[decoder.GetCharCount(bytes, flush)];
        var n = decoder.GetChars(bytes, chars, flush);
        return new string(chars, 0, n);
    }

    private static int FirstEndMark(ReadOnlySpan<byte> s)
    {
        var first = -1;
        foreach (var mark in EndMarks)
        {
            var i = s.IndexOf(mark);
            if (i >= 0 && (first < 0 || i < first))
                first = i;
        }
        return first;
    }

    /// <summary>Length of the longest tail of <paramref name="s"/> that could still grow into an end marker.</summary>
    private static int PartialEndMark(ReadOnlySpan<byte> s)
    {
        var best = 0;
        foreach (var mark in EndMarks)
        {
            for (var k = Math.Min(mark.Length - 1, s.Length); k > best; k--)
            {
                if (s[^k..].SequenceEqual(mark.AsSpan(0, k)))
                {
                    best = k;
                    break;
                }
            }
        }
        return best;
    }

    /// <summary>Makes text safe for the OS line reader: one line, no control bytes, not a command, fits the buffer.</summary>
    private string ToLine(string text)
    {
        var chars = text.ReplaceLineEndings("\n").Select(c => c != '\n' && char.IsControl(c) ? ' ' : c).ToArray();
        var line = new string(chars).Trim();
        if (line.Length == 0)
            throw new ArgumentException("prompt is empty");

        var bytes = Encoding.UTF8.GetBytes(line);
        var max = options.Value.MaxLineBytes - Encoding.UTF8.GetByteCount(CommandGuard);
        if (bytes.Length > max)
        {
            var start = bytes.Length - max;
            while ((bytes[start] & 0xC0) == 0x80) // skip UTF-8 continuation bytes
                start++;
            logger.LogWarning("Prompt is {Bytes} bytes; the OS reads {Max}, keeping the end", bytes.Length, max);
            line = Encoding.UTF8.GetString(bytes, start, bytes.Length - start).TrimStart();
        }
        return line.StartsWith('/') || line is "exit" ? CommandGuard + line : line;
    }

    private static int ParseInt(Match m) => m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;

    private static long ParseNs(Match m) =>
        m.Success ? (long)(double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) * NsPerMs) : 0;

    [GeneratedRegex(@"prefill: (\d+) tok in ([\d.]+) ms")]
    private static partial Regex PrefillStats();

    [GeneratedRegex(@"decode : (\d+) tok in ([\d.]+) ms")]
    private static partial Regex DecodeStats();
}
