namespace OllamaBridge;

/// <summary>Settings bound from the "Bridge" section of appsettings.json.</summary>
public sealed class BridgeOptions
{
    public const string Section = "Bridge";

    /// <summary>
    /// Serial link to the asm-llm OS: "pipe:NAME" for a VMware named pipe (\\.\pipe\NAME),
    /// or "tcp:HOST:PORT" for a QEMU/Proxmox serial socket.
    /// </summary>
    public string Transport { get; set; } = "pipe:asmllm";

    /// <summary>Model name reported to Ollama clients.</summary>
    public string ModelName { get; set; } = "qwen3:0.6b";

    /// <summary>Longest line the OS reads (LINE_BUF_SIZE - 1 in 02-baremetal-os/os_constants.inc).</summary>
    public int MaxLineBytes { get; set; } = 8191;

    /// <summary>Bytes sent before waiting for their echo; stays below the 16-byte UART RX FIFO.</summary>
    public int EchoChunkBytes { get; set; } = 8;

    /// <summary>How many times a reply cut at the OS max_tokens is continued with /more.</summary>
    public int MaxContinuations { get; set; } = 16;

    /// <summary>Upper bound for one request (sync + prefill + full generation).</summary>
    public int RequestTimeoutSeconds { get; set; } = 900;

    /// <summary>How long to wait for the VM's pipe or socket before answering 503.</summary>
    public int ConnectTimeoutSeconds { get; set; } = 5;

    /// <summary>How long one sync attempt waits for the OS to acknowledge a command.</summary>
    public int CommandAttemptSeconds { get; set; } = 3;
}
