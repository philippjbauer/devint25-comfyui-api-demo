using System.Text.Json.Serialization;
using System.Text.Json.Nodes;

namespace ComfyBlazorDemo.Models;

/// <summary>
/// Request model for submitting a prompt to ComfyUI
/// Contains the workflow definition with prompt_id as the key
/// </summary>
public class PromptRequest
{
    /// <summary>
    /// Optional client_id to associate with this prompt for WebSocket filtering
    /// </summary>
    [JsonPropertyName("client_id")]
    public string? ClientId { get; set; }

    /// <summary>
    /// The workflow definition - a JsonObject containing node configurations
    /// Each node is keyed by its node ID (e.g., "3", "6", "10")
    /// </summary>
    [JsonPropertyName("prompt")]
    public JsonObject Prompt { get; set; } = new();
}

/// <summary>
/// Response from POST /prompt endpoint when prompt is successfully queued
/// Example: { "prompt_id": "550e8400-e29b-41d4-a716-446655440000", "number": 1 }
/// </summary>
public class PromptResponse
{
    /// <summary>
    /// Unique identifier for this prompt execution
    /// Used to track progress via WebSocket and retrieve results from /history
    /// </summary>
    [JsonPropertyName("prompt_id")]
    public string PromptId { get; set; } = string.Empty;

    /// <summary>
    /// Position in the execution queue (1 = next to execute)
    /// </summary>
    [JsonPropertyName("number")]
    public int Number { get; set; }

    /// <summary>
    /// Error message if prompt validation failed
    /// </summary>
    [JsonPropertyName("error")]
    public string? Error { get; set; }

    /// <summary>
    /// Detailed node-specific errors if validation failed
    /// </summary>
    [JsonPropertyName("node_errors")]
    public Dictionary<string, object>? NodeErrors { get; set; }
}

/// <summary>
/// Response from GET /history/{prompt_id} endpoint
/// Contains complete execution history and output information
/// </summary>
public class HistoryResponse
{
    /// <summary>
    /// Dictionary keyed by prompt_id containing execution details
    /// </summary>
    [JsonPropertyName("history")]
    public Dictionary<string, PromptHistory>? History { get; set; }
}

/// <summary>
/// Detailed execution history for a single prompt
/// </summary>
public class PromptHistory
{
    /// <summary>
    /// The original prompt/workflow that was executed
    /// </summary>
    [JsonPropertyName("prompt")]
    public List<object>? Prompt { get; set; }

    /// <summary>
    /// Output data from executed nodes
    /// Keyed by node ID (e.g., "10" for PreviewImage node)
    /// </summary>
    [JsonPropertyName("outputs")]
    public Dictionary<string, NodeOutput>? Outputs { get; set; }

    /// <summary>
    /// Status information about the execution
    /// </summary>
    [JsonPropertyName("status")]
    public HistoryStatus? Status { get; set; }
}

/// <summary>
/// Output data from a single node execution
/// </summary>
public class NodeOutput
{
    /// <summary>
    /// Array of generated images with metadata
    /// </summary>
    [JsonPropertyName("images")]
    public List<ImageOutput>? Images { get; set; }
}

/// <summary>
/// Information about a generated image
/// </summary>
public class ImageOutput
{
    /// <summary>
    /// Filename of the generated image in ComfyUI's output directory
    /// Use this with /view endpoint to retrieve the actual image
    /// </summary>
    [JsonPropertyName("filename")]
    public string Filename { get; set; } = string.Empty;

    /// <summary>
    /// Subfolder within the output directory (if any)
    /// </summary>
    [JsonPropertyName("subfolder")]
    public string? Subfolder { get; set; }

    /// <summary>
    /// Type of output directory (typically "output", "input", or "temp")
    /// </summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = "output";
}

/// <summary>
/// Status information from execution history
/// </summary>
public class HistoryStatus
{
    /// <summary>
    /// Whether the execution completed successfully
    /// </summary>
    [JsonPropertyName("completed")]
    public bool Completed { get; set; }

    /// <summary>
    /// List of messages or errors during execution
    /// </summary>
    [JsonPropertyName("messages")]
    public List<List<object>>? Messages { get; set; }
}

/// <summary>
/// Base WebSocket message structure from ComfyUI
/// All WebSocket messages follow the pattern: { "type": "message_type", "data": {...} }
/// </summary>
public class WebSocketMessage
{
    /// <summary>
    /// Message type indicating the kind of event
    /// Common types: status, execution_start, executing, progress, executed, execution_success, execution_error
    /// </summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    /// <summary>
    /// Message-specific data payload
    /// Structure varies by message type
    /// Using JsonElement to allow flexible deserialization based on message type
    /// </summary>
    [JsonPropertyName("data")]
    public System.Text.Json.JsonElement Data { get; set; }
}

/// <summary>
/// WebSocket message data for execution_start event
/// Sent when a prompt begins execution
/// Example: { "type": "execution_start", "data": { "prompt_id": "..." } }
/// </summary>
public class ExecutionStartData
{
    [JsonPropertyName("prompt_id")]
    public string PromptId { get; set; } = string.Empty;
}

/// <summary>
/// WebSocket message data for executing event
/// Sent when a specific node starts executing
/// Example: { "type": "executing", "data": { "node": "3", "prompt_id": "..." } }
/// </summary>
public class ExecutingData
{
    /// <summary>
    /// ID of the node currently executing (e.g., "3" for KSampler, "6" for CLIPTextEncode)
    /// null when execution completes
    /// </summary>
    [JsonPropertyName("node")]
    public string? Node { get; set; }

    [JsonPropertyName("prompt_id")]
    public string PromptId { get; set; } = string.Empty;
}

/// <summary>
/// WebSocket message data for progress event
/// Sent during long-running operations to show progress
/// Example: { "type": "progress", "data": { "value": 5, "max": 8, "prompt_id": "...", "node": "3" } }
/// </summary>
public class ProgressData
{
    /// <summary>
    /// Current progress value
    /// </summary>
    [JsonPropertyName("value")]
    public int Value { get; set; }

    /// <summary>
    /// Maximum progress value (typically total steps)
    /// </summary>
    [JsonPropertyName("max")]
    public int Max { get; set; }

    [JsonPropertyName("prompt_id")]
    public string? PromptId { get; set; }

    [JsonPropertyName("node")]
    public string? Node { get; set; }
}

/// <summary>
/// WebSocket message data for executed event
/// Sent when a node completes execution
/// Example: { "type": "executed", "data": { "node": "10", "prompt_id": "...", "output": {...} } }
/// </summary>
public class ExecutedData
{
    [JsonPropertyName("node")]
    public string Node { get; set; } = string.Empty;

    [JsonPropertyName("prompt_id")]
    public string PromptId { get; set; } = string.Empty;

    /// <summary>
    /// Output data from the node (structure varies by node type)
    /// </summary>
    [JsonPropertyName("output")]
    public Dictionary<string, object>? Output { get; set; }
}

/// <summary>
/// WebSocket message data for execution_success event
/// Sent when all nodes complete successfully
/// Example: { "type": "execution_success", "data": { "prompt_id": "...", "timestamp": 1234567890 } }
/// </summary>
public class ExecutionSuccessData
{
    [JsonPropertyName("prompt_id")]
    public string PromptId { get; set; } = string.Empty;

    [JsonPropertyName("timestamp")]
    public long Timestamp { get; set; }
}

/// <summary>
/// WebSocket message data for execution_error event
/// Sent when an error occurs during execution
/// </summary>
public class ExecutionErrorData
{
    [JsonPropertyName("prompt_id")]
    public string PromptId { get; set; } = string.Empty;

    [JsonPropertyName("node_id")]
    public string? NodeId { get; set; }

    [JsonPropertyName("node_type")]
    public string? NodeType { get; set; }

    [JsonPropertyName("exception_message")]
    public string? ExceptionMessage { get; set; }

    [JsonPropertyName("exception_type")]
    public string? ExceptionType { get; set; }

    [JsonPropertyName("traceback")]
    public List<string>? Traceback { get; set; }
}

/// <summary>
/// WebSocket message data for status event
/// Provides overall system status including queue information
/// </summary>
public class StatusData
{
    [JsonPropertyName("status")]
    public StatusInfo? Status { get; set; }
}

/// <summary>
/// Detailed status information from status messages
/// </summary>
public class StatusInfo
{
    [JsonPropertyName("exec_info")]
    public ExecInfo? ExecInfo { get; set; }
}

/// <summary>
/// Execution queue information
/// </summary>
public class ExecInfo
{
    /// <summary>
    /// Number of prompts remaining in the queue
    /// </summary>
    [JsonPropertyName("queue_remaining")]
    public int QueueRemaining { get; set; }
}

/// <summary>
/// Execution status enum for tracking current state
/// </summary>
public enum ExecutionStatus
{
    Idle,
    Queued,
    Starting,
    Executing,
    Success,
    Error,
    Cancelled
}
