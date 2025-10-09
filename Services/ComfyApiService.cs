using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ComfyBlazorDemo.Models;
using Microsoft.Extensions.Logging;

namespace ComfyBlazorDemo.Services;

/// <summary>
/// Service for integrating with the ComfyUI API.
/// Handles HTTP requests (POST /prompt, GET /history) and WebSocket communication (/ws).
/// </summary>
/// <remarks>
/// This service demonstrates the complete ComfyUI API integration pattern:
/// 1. Load workflow.json template from disk
/// 2. Modify prompt text and seed values
/// 3. Submit workflow to ComfyUI via POST /prompt
/// 4. Monitor execution progress via WebSocket /ws
/// 5. Retrieve generated images via GET /history/{prompt_id}
/// </remarks>
public class ComfyApiService : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ComfyApiService> _logger;
    private readonly string _baseUrl;
    private readonly string _clientId;
    private ClientWebSocket? _webSocket;
    private CancellationTokenSource? _webSocketCts;
    private JsonObject? _currentWorkflow;

    /// <summary>
    /// Event raised when execution status changes (e.g., "Starting...", "Processing KSampler...", "Complete").
    /// Subscribe to this event to update UI with current status.
    /// Status messages now use human-readable node titles from workflow metadata.
    /// </summary>
    public event Action<string>? OnStatusUpdate;

    /// <summary>
    /// Event raised during long-running operations with progress information.
    /// Parameters: (currentValue, maxValue) - e.g., (5, 20) means 5 out of 20 steps complete.
    /// </summary>
    public event Action<int, int>? OnProgressUpdate;

    /// <summary>
    /// Event raised when an error occurs during execution.
    /// Parameter: error message string
    /// </summary>
    public event Action<string>? OnError;

    public ComfyApiService(HttpClient httpClient, IConfiguration configuration, ILogger<ComfyApiService> logger)
    {
        _httpClient = httpClient;
        _configuration = configuration;
        _logger = logger;

        // Load ComfyUI configuration from appsettings.json
        _baseUrl = _configuration["ComfyUI:BaseUrl"]
            ?? throw new InvalidOperationException("ComfyUI:BaseUrl not configured in appsettings.json");
        _clientId = _configuration["ComfyUI:ClientId"] ?? "blazor-demo-client";

        // Configure HttpClient base address for all API calls
        _httpClient.BaseAddress = new Uri(_baseUrl);

        _logger.LogInformation("ComfyApiService initialized with BaseUrl={BaseUrl}, ClientId={ClientId}", _baseUrl, _clientId);
    }

    /// <summary>
    /// Loads the workflow.json file from disk and parses it as a JSON object.
    /// The workflow template contains the complete ComfyUI node graph structure.
    /// </summary>
    /// <param name="workflowPath">Absolute path to workflow.json file</param>
    /// <returns>JsonObject representing the workflow structure</returns>
    /// <remarks>
    /// The workflow.json contains nodes like:
    /// - Node "3": KSampler (seed generation)
    /// - Node "6": CLIPTextEncode (positive prompt)
    /// - Node "7": CLIPTextEncode (negative prompt)
    /// - Node "10": PreviewImage (output)
    /// </remarks>
    private async Task<JsonObject> LoadWorkflowAsync(string workflowPath)
    {
        _logger.LogDebug("Loading workflow from path: {WorkflowPath}", workflowPath);

        if (!File.Exists(workflowPath))
        {
            _logger.LogError("Workflow file not found at path: {WorkflowPath}", workflowPath);
            throw new FileNotFoundException($"Workflow file not found at: {workflowPath}");
        }

        var json = await File.ReadAllTextAsync(workflowPath);
        var workflow = JsonNode.Parse(json)?.AsObject();

        if (workflow == null)
        {
            _logger.LogError("Failed to parse workflow.json as valid JSON object from path: {WorkflowPath}", workflowPath);
            throw new InvalidOperationException("Failed to parse workflow.json as valid JSON object");
        }

        _logger.LogInformation("Successfully loaded workflow with {NodeCount} nodes from {WorkflowPath}", workflow.Count, workflowPath);
        return workflow;
    }

    /// <summary>
    /// Finds a node in the workflow by its class type.
    /// </summary>
    /// <param name="workflow">The workflow JSON object to search</param>
    /// <param name="classType">The class_type to search for (e.g., "KSampler", "CLIPTextEncode")</param>
    /// <returns>The first node key that matches the class type, or null if not found</returns>
    private string? FindNodeByClassType(JsonObject workflow, string classType)
    {
        foreach (var kvp in workflow)
        {
            var node = kvp.Value?.AsObject();
            if (node?["class_type"]?.ToString() == classType)
            {
                _logger.LogDebug("Found node {NodeKey} with class_type {ClassType}", kvp.Key, classType);
                return kvp.Key;
            }
        }

        _logger.LogWarning("No node found with class_type {ClassType}", classType);
        return null;
    }

    /// <summary>
    /// Finds a node in the workflow by its title in the _meta field.
    /// </summary>
    /// <param name="workflow">The workflow JSON object to search</param>
    /// <param name="title">The title to search for (e.g., "KSampler", "CLIP Text Encode (Prompt)")</param>
    /// <returns>The first node key that matches the title, or null if not found</returns>
    private string? FindNodeByTitle(JsonObject workflow, string title)
    {
        foreach (var kvp in workflow)
        {
            var node = kvp.Value?.AsObject();
            var nodeTitle = node?["_meta"]?.AsObject()?["title"]?.ToString();
            if (nodeTitle == title)
            {
                _logger.LogDebug("Found node {NodeKey} with title {Title}", kvp.Key, title);
                return kvp.Key;
            }
        }

        _logger.LogWarning("No node found with title {Title}", title);
        return null;
    }

    /// <summary>
    /// Finds all nodes in the workflow by their class type.
    /// </summary>
    /// <param name="workflow">The workflow JSON object to search</param>
    /// <param name="classType">The class_type to search for</param>
    /// <returns>List of node keys that match the class type</returns>
    private List<string> FindAllNodesByClassType(JsonObject workflow, string classType)
    {
        var nodes = new List<string>();

        foreach (var kvp in workflow)
        {
            var node = kvp.Value?.AsObject();
            if (node?["class_type"]?.ToString() == classType)
            {
                nodes.Add(kvp.Key);
            }
        }

        _logger.LogDebug("Found {NodeCount} nodes with class_type {ClassType}: [{NodeKeys}]",
            nodes.Count, classType, string.Join(", ", nodes));
        return nodes;
    }

    /// <summary>
    /// Finds the positive CLIPTextEncode node by analyzing connections.
    /// The positive prompt node typically connects to the KSampler's "positive" input.
    /// </summary>
    /// <param name="workflow">The workflow JSON object to search</param>
    /// <returns>The node key for the positive CLIPTextEncode node, or null if not found</returns>
    private string? FindPositivePromptNode(JsonObject workflow)
    {
        // First, find the KSampler node
        var ksamplerNodeKey = FindNodeByClassType(workflow, "KSampler");
        if (ksamplerNodeKey == null)
        {
            _logger.LogWarning("Cannot find positive prompt node: KSampler node not found");
            return null;
        }

        // Get the positive input connection from KSampler
        var ksamplerNode = workflow[ksamplerNodeKey]?.AsObject();
        var inputs = ksamplerNode?["inputs"]?.AsObject();
        var positiveConnection = inputs?["positive"]?.AsArray();

        if (positiveConnection != null && positiveConnection.Count >= 1)
        {
            var positiveNodeKey = positiveConnection[0]?.ToString();
            if (positiveNodeKey != null)
            {
                // Verify it's a CLIPTextEncode node
                var positiveNode = workflow[positiveNodeKey]?.AsObject();
                if (positiveNode?["class_type"]?.ToString() == "CLIPTextEncode")
                {
                    _logger.LogDebug("Found positive CLIPTextEncode node {NodeKey} connected to KSampler", positiveNodeKey);
                    return positiveNodeKey;
                }
            }
        }

        _logger.LogWarning("Cannot determine positive CLIPTextEncode node from KSampler connections");
        return null;
    }

    /// <summary>
    /// Finds the negative CLIPTextEncode node by analyzing connections.
    /// The negative prompt node typically connects to the KSampler's "negative" input.
    /// </summary>
    /// <param name="workflow">The workflow JSON object to search</param>
    /// <returns>The node key for the negative CLIPTextEncode node, or null if not found</returns>
    private string? FindNegativePromptNode(JsonObject workflow)
    {
        // First, find the KSampler node
        var ksamplerNodeKey = FindNodeByClassType(workflow, "KSampler");
        if (ksamplerNodeKey == null)
        {
            _logger.LogWarning("Cannot find negative prompt node: KSampler node not found");
            return null;
        }

        // Get the negative input connection from KSampler
        var ksamplerNode = workflow[ksamplerNodeKey]?.AsObject();
        var inputs = ksamplerNode?["inputs"]?.AsObject();
        var negativeConnection = inputs?["negative"]?.AsArray();

        if (negativeConnection != null && negativeConnection.Count >= 1)
        {
            var negativeNodeKey = negativeConnection[0]?.ToString();
            if (negativeNodeKey != null)
            {
                // Verify it's a CLIPTextEncode node
                var negativeNode = workflow[negativeNodeKey]?.AsObject();
                if (negativeNode?["class_type"]?.ToString() == "CLIPTextEncode")
                {
                    _logger.LogDebug("Found negative CLIPTextEncode node {NodeKey} connected to KSampler", negativeNodeKey);
                    return negativeNodeKey;
                }
            }
        }

        _logger.LogWarning("Cannot determine negative CLIPTextEncode node from KSampler connections");
        return null;
    }

    /// <summary>
    /// Gets the human-readable title for a node by its ID from the workflow metadata.
    /// Falls back to class_type if title is not available, or "Node {nodeId}" as final fallback.
    /// </summary>
    /// <param name="nodeId">The node ID (key) to look up</param>
    /// <returns>Human-readable node title, class type, or formatted node ID</returns>
    /// <remarks>
    /// Node metadata structure in workflow:
    /// {
    ///   "3": {
    ///     "inputs": {...},
    ///     "class_type": "KSampler",
    ///     "_meta": {
    ///       "title": "KSampler"
    ///     }
    ///   }
    /// }
    /// </remarks>
    private string GetNodeTitle(string nodeId)
    {
        if (_currentWorkflow == null)
        {
            _logger.LogDebug("Workflow not loaded, cannot lookup title for node {NodeId}", nodeId);
            return $"Node {nodeId}";
        }

        try
        {
            var node = _currentWorkflow[nodeId]?.AsObject();
            if (node == null)
            {
                _logger.LogDebug("Node {NodeId} not found in workflow", nodeId);
                return $"Node {nodeId}";
            }

            // Try to get title from _meta field
            var meta = node["_meta"]?.AsObject();
            var title = meta?["title"]?.ToString();
            if (!string.IsNullOrWhiteSpace(title))
            {
                return title;
            }

            // Fallback to class_type
            var classType = node["class_type"]?.ToString();
            if (!string.IsNullOrWhiteSpace(classType))
            {
                return classType;
            }

            // Final fallback
            return $"Node {nodeId}";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error getting title for node {NodeId}", nodeId);
            return $"Node {nodeId}";
        }
    }

    /// <summary>
    /// Replaces the prompt text in the workflow's positive CLIPTextEncode node.
    /// Uses dynamic lookup to find the correct node based on connections to KSampler.
    /// </summary>
    /// <param name="workflow">The workflow JSON object to modify</param>
    /// <param name="promptText">The user's prompt text to inject into the workflow</param>
    /// <remarks>
    /// ComfyUI workflows use CLIPTextEncode nodes to process text prompts into embeddings.
    /// This method automatically finds the positive prompt node by analyzing the connection
    /// from the KSampler node's "positive" input.
    /// The node structure is: workflow[nodeKey]["inputs"]["text"]
    /// 
    /// Example node structure:
    /// {
    ///   "6": {
    ///     "inputs": {
    ///       "text": "a beautiful landscape",
    ///       "clip": ["4", 1]
    ///     },
    ///     "class_type": "CLIPTextEncode"
    ///   }
    /// }
    /// </remarks>
    private void ReplacePromptText(JsonObject workflow, string promptText)
    {
        _logger.LogDebug("Dynamically finding positive CLIPTextEncode node for prompt: {PromptText}", promptText);

        // Find the positive prompt node dynamically
        var nodeKey = FindPositivePromptNode(workflow);
        if (nodeKey == null)
        {
            _logger.LogError("Could not find positive CLIPTextEncode node in workflow");
            throw new InvalidOperationException("Could not find positive CLIPTextEncode node in workflow");
        }

        _logger.LogDebug("Found positive CLIPTextEncode node {NodeKey}, replacing prompt text", nodeKey);

        // Navigate to the positive CLIPTextEncode node
        var node = workflow[nodeKey]?.AsObject();
        if (node == null)
        {
            _logger.LogError("Workflow missing node {NodeKey} (CLIPTextEncode for positive prompt)", nodeKey);
            throw new InvalidOperationException($"Workflow missing node '{nodeKey}' (CLIPTextEncode for positive prompt)");
        }

        var inputs = node["inputs"]?.AsObject();
        if (inputs == null)
        {
            _logger.LogError("Node {NodeKey} missing 'inputs' object", nodeKey);
            throw new InvalidOperationException($"Node '{nodeKey}' missing 'inputs' object");
        }

        // Replace the text value with user's prompt
        inputs["text"] = promptText;
        _logger.LogDebug("Successfully replaced prompt text in node {NodeKey}", nodeKey);
    }

    /// <summary>
    /// Generates a new random seed and replaces it in the workflow's KSampler node.
    /// Uses dynamic lookup to find the KSampler node by class type.
    /// </summary>
    /// <param name="workflow">The workflow JSON object to modify</param>
    /// <remarks>
    /// ComfyUI uses KSampler nodes for image generation with controllable randomness via seeds.
    /// This method automatically finds the KSampler node by searching for class_type "KSampler".
    /// The node structure is: workflow[nodeKey]["inputs"]["seed"]
    /// 
    /// Seeds are large 64-bit integers (e.g., 368137258284196) that ensure reproducibility.
    /// Using Random.Shared.NextInt64() generates a cryptographically random seed value
    /// in the range [0, 999999999999999] which matches ComfyUI's expected seed range.
    /// 
    /// Example node structure:
    /// {
    ///   "3": {
    ///     "inputs": {
    ///       "seed": 368137258284196,
    ///       "steps": 8,
    ///       "cfg": 4,
    ///       "sampler_name": "dpmpp_sde",
    ///       "scheduler": "karras",
    ///       "denoise": 1,
    ///       "model": ["4", 0],
    ///       "positive": ["6", 0],
    ///       "negative": ["7", 0],
    ///       "latent_image": ["5", 0]
    ///     },
    ///     "class_type": "KSampler"
    ///   }
    /// }
    /// </remarks>
    private void GenerateAndReplaceSeed(JsonObject workflow)
    {
        _logger.LogDebug("Dynamically finding KSampler node for seed generation");

        // Find the KSampler node dynamically
        var nodeKey = FindNodeByClassType(workflow, "KSampler");
        if (nodeKey == null)
        {
            _logger.LogError("Could not find KSampler node in workflow");
            throw new InvalidOperationException("Could not find KSampler node in workflow");
        }

        _logger.LogDebug("Found KSampler node {NodeKey}, generating new seed", nodeKey);

        // Navigate to the KSampler node
        var node = workflow[nodeKey]?.AsObject();
        if (node == null)
        {
            _logger.LogError("Workflow missing node {NodeKey} (KSampler)", nodeKey);
            throw new InvalidOperationException($"Workflow missing node '{nodeKey}' (KSampler)");
        }

        var inputs = node["inputs"]?.AsObject();
        if (inputs == null)
        {
            _logger.LogError("Node {NodeKey} missing 'inputs' object", nodeKey);
            throw new InvalidOperationException($"Node '{nodeKey}' missing 'inputs' object");
        }

        // Generate a random seed in ComfyUI's expected range
        // Using Random.Shared for thread-safe random number generation (.NET 6+)
        long newSeed = Random.Shared.NextInt64(0, 999999999999999);

        // Replace the seed value
        inputs["seed"] = newSeed;
        _logger.LogDebug("Generated new seed {Seed} for node {NodeKey}", newSeed, nodeKey);
    }

    /// <summary>
    /// Submits a workflow to ComfyUI for execution and returns the prompt_id for tracking.
    /// This is the main entry point for generating images with ComfyUI.
    /// Uses dynamic node lookup based on metadata instead of hardcoded node keys.
    /// </summary>
    /// <param name="workflowPath">Absolute path to the workflow.json template file</param>
    /// <param name="userPrompt">The text prompt from the user (e.g., "a beautiful sunset over mountains")</param>
    /// <returns>The prompt_id string used to track this workflow execution</returns>
    /// <remarks>
    /// COMFYUI POST /PROMPT ENDPOINT INTEGRATION:
    /// 
    /// Request Format:
    /// POST http://127.0.0.1:8188/prompt
    /// Content-Type: application/json
    /// 
    /// {
    ///   "prompt": {
    ///     "3": { "inputs": {...}, "class_type": "KSampler" },
    ///     "6": { "inputs": {...}, "class_type": "CLIPTextEncode" },
    ///     ...
    ///   },
    ///   "client_id": "blazor-demo-client"
    /// }
    /// 
    /// Success Response (200 OK):
    /// {
    ///   "prompt_id": "550e8400-e29b-41d4-a716-446655440000",
    ///   "number": 42
    /// }
    /// - prompt_id: Unique identifier for tracking this workflow execution
    /// - number: Position in the execution queue
    /// 
    /// Error Response (400 Bad Request):
    /// {
    ///   "error": "Validation failed",
    ///   "node_errors": {
    ///     "3": {
    ///       "errors": [
    ///         { "type": "required", "message": "Required input is missing" }
    ///       ],
    ///       "dependent_outputs": ["10"],
    ///       "class_type": "KSampler"
    ///     }
    ///   }
    /// }
    /// 
    /// WORKFLOW EXECUTION FLOW:
    /// 1. Load workflow.json template from disk
    /// 2. Dynamically find and replace prompt text in positive CLIPTextEncode node
    /// 3. Dynamically find and generate new seed in KSampler node
    /// 4. Wrap workflow in PromptRequest with client_id
    /// 5. Serialize to JSON and POST to /prompt endpoint
    /// 6. Parse response to extract prompt_id
    /// 7. Return prompt_id for use with WebSocket monitoring and history retrieval
    /// 
    /// ERROR HANDLING:
    /// - FileNotFoundException: workflow.json not found at specified path
    /// - InvalidOperationException: JSON parsing or node structure issues
    /// - HttpRequestException: Network/connection issues with ComfyUI server
    /// - JsonException: Invalid response JSON from server
    /// - Validation errors are wrapped in detailed exception messages
    /// </remarks>
    public async Task<string> SubmitPromptAsync(
        string workflowPath,
        string userPrompt)
    {
        _logger.LogInformation("Starting prompt submission with dynamic node lookup - WorkflowPath={WorkflowPath}, Prompt={UserPrompt}",
            workflowPath, userPrompt);

        try
        {
            // Step 1: Load the workflow template from disk
            var workflow = await LoadWorkflowAsync(workflowPath);

            // Store the workflow for node title lookups in WebSocket messages
            _currentWorkflow = workflow;

            // Step 2: Replace the prompt text with user input (using dynamic lookup)
            ReplacePromptText(workflow, userPrompt);

            // Step 3: Generate and replace the seed for randomization (using dynamic lookup)
            GenerateAndReplaceSeed(workflow);

            // Step 4: Create the request payload with prompt and client_id
            // ComfyUI expects: { "prompt": { workflow_nodes }, "client_id": "..." }
            var request = new PromptRequest
            {
                Prompt = workflow,
                ClientId = _clientId
            };

            // Step 5: Serialize the request to JSON
            var jsonContent = JsonSerializer.Serialize(request, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = false
            });
            var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

            _logger.LogDebug("Serialized workflow request with {NodeCount} nodes, ClientId={ClientId}", workflow.Count, _clientId);

            // Step 6: POST to /prompt endpoint
            _logger.LogDebug("Posting prompt to ComfyUI endpoint: {Endpoint}", "/prompt");
            var response = await _httpClient.PostAsync("/prompt", content);

            // Step 7: Read and parse the response
            var responseJson = await response.Content.ReadAsStringAsync();
            _logger.LogDebug("Received response from ComfyUI with status {StatusCode}", response.StatusCode);

            // Check for validation errors (400 Bad Request)
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("ComfyUI request failed with status {StatusCode}", response.StatusCode);

                // Try to parse error response for detailed error information
                try
                {
                    var errorResponse = JsonSerializer.Deserialize<JsonObject>(responseJson);
                    var errorMessage = errorResponse?["error"]?.ToString() ?? "Unknown error";
                    var nodeErrors = errorResponse?["node_errors"]?.ToJsonString() ?? "No node error details";

                    _logger.LogError("ComfyUI validation error: {ErrorMessage}, NodeErrors: {NodeErrors}", errorMessage, nodeErrors);

                    throw new HttpRequestException(
                        $"ComfyUI validation failed: {errorMessage}\n" +
                        $"HTTP Status: {response.StatusCode}\n" +
                        $"Node Errors: {nodeErrors}");
                }
                catch (JsonException)
                {
                    // If error response is not JSON, use raw response
                    _logger.LogError("ComfyUI error response is not valid JSON. Raw response: {ResponseJson}", responseJson);
                    throw new HttpRequestException(
                        $"ComfyUI request failed with status {response.StatusCode}: {responseJson}");
                }
            }

            // Step 8: Parse success response to extract prompt_id
            var promptResponse = JsonSerializer.Deserialize<PromptResponse>(responseJson, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (promptResponse?.PromptId == null)
            {
                _logger.LogError("ComfyUI response missing prompt_id. Response: {ResponseJson}", responseJson);
                throw new InvalidOperationException(
                    $"ComfyUI response missing prompt_id. Response: {responseJson}");
            }

            _logger.LogInformation("Successfully submitted prompt to ComfyUI. PromptId={PromptId}, QueueNumber={QueueNumber}",
                promptResponse.PromptId, promptResponse.Number);

            // Return the prompt_id for tracking execution via WebSocket and history
            return promptResponse.PromptId;
        }
        catch (FileNotFoundException ex)
        {
            // Workflow file not found
            _logger.LogError(ex, "Workflow file not found");
            OnError?.Invoke($"Workflow file not found: {ex.Message}");
            throw;
        }
        catch (HttpRequestException ex)
        {
            // Network or HTTP error
            _logger.LogError(ex, "Failed to submit prompt to ComfyUI");
            OnError?.Invoke($"Failed to submit prompt to ComfyUI: {ex.Message}");
            throw;
        }
        catch (JsonException ex)
        {
            // JSON parsing error
            _logger.LogError(ex, "Failed to parse ComfyUI response");
            OnError?.Invoke($"Failed to parse ComfyUI response: {ex.Message}");
            throw;
        }
        catch (InvalidOperationException ex)
        {
            // Workflow structure or response structure error
            _logger.LogError(ex, "Workflow processing error");
            OnError?.Invoke($"Workflow processing error: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Connects to the ComfyUI WebSocket endpoint and starts listening for execution messages.
    /// This enables real-time monitoring of workflow execution progress.
    /// </summary>
    /// <param name="cancellationToken">Token to cancel the WebSocket connection and listening loop</param>
    /// <returns>Task that completes when the WebSocket connection is established and listening begins</returns>
    /// <remarks>
    /// COMFYUI WEBSOCKET /WS ENDPOINT INTEGRATION:
    /// 
    /// Connection URL:
    /// ws://127.0.0.1:8188/ws?clientId={clientId}
    /// 
    /// The clientId parameter associates this WebSocket connection with workflow submissions.
    /// When you POST /prompt with a client_id, ComfyUI sends execution messages for that
    /// workflow to all WebSocket connections with the matching clientId.
    /// 
    /// WEBSOCKET LIFECYCLE:
    /// 1. Create ClientWebSocket instance
    /// 2. Connect to ws://{baseUrl}/ws?clientId={clientId}
    /// 3. Start background task to continuously listen for messages
    /// 4. Parse incoming JSON messages and raise appropriate events
    /// 5. Handle disconnections and cleanup
    /// 
    /// MESSAGE FLOW:
    /// The WebSocket sends JSON messages with the structure:
    /// {
    ///   "type": "message_type",
    ///   "data": { ... message-specific data ... }
    /// }
    /// 
    /// Key message types handled:
    /// - execution_start: Workflow execution begins (includes prompt_id)
    /// - executing: Node execution update (includes node id, prompt_id)
    /// - progress: Progress during long operations (includes value, max)
    /// - executed: Node completed with output (includes node, output data)
    /// - execution_success: All nodes completed successfully
    /// - execution_error: Error occurred during execution
    /// - status: System status updates (queue info, etc.)
    /// 
    /// USAGE PATTERN:
    /// 1. Call ConnectWebSocketAsync() before or after submitting a prompt
    /// 2. Subscribe to OnStatusUpdate and OnProgressUpdate events
    /// 3. Events will fire as execution progresses
    /// 4. WebSocket remains connected for multiple workflow executions
    /// 5. Dispose the service or cancel the token to disconnect
    /// 
    /// ERROR HANDLING:
    /// - Connection failures raise OnError event
    /// - Disconnections during listening are logged
    /// - Cancellation stops the listening loop gracefully
    /// </remarks>
    public async Task ConnectWebSocketAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Initiating WebSocket connection to ComfyUI");

        try
        {
            // Clean up existing WebSocket if present
            if (_webSocket != null)
            {
                _logger.LogDebug("Cleaning up existing WebSocket connection (State={State})", _webSocket.State);
                if (_webSocket.State == WebSocketState.Open || _webSocket.State == WebSocketState.Connecting)
                {
                    await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Reconnecting", CancellationToken.None);
                }
                _webSocket.Dispose();
            }

            // Create new WebSocket instance
            _webSocket = new ClientWebSocket();

            // Construct WebSocket URL with clientId parameter
            // Example: ws://127.0.0.1:8188/ws?clientId=blazor-demo-client
            var wsUrl = new Uri(_baseUrl.Replace("http://", "ws://").Replace("https://", "wss://") + $"/ws?clientId={_clientId}");

            // Connect to ComfyUI WebSocket endpoint
            _logger.LogDebug("Connecting to WebSocket URL: {WsUrl}", wsUrl);
            OnStatusUpdate?.Invoke("Connecting to ComfyUI WebSocket...");
            await _webSocket.ConnectAsync(wsUrl, cancellationToken);
            OnStatusUpdate?.Invoke("WebSocket connected");
            _logger.LogInformation("Successfully connected to ComfyUI WebSocket");

            // Create cancellation token source for the listening loop
            _webSocketCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            // Start background task to listen for messages
            _logger.LogDebug("Starting WebSocket message listening loop");
            _ = Task.Run(() => ListenForMessagesAsync(_webSocketCts.Token), _webSocketCts.Token);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to connect to ComfyUI WebSocket");
            OnError?.Invoke($"Failed to connect to WebSocket: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Continuously listens for WebSocket messages and processes them.
    /// This method runs as a background task and should not be called directly.
    /// </summary>
    /// <param name="cancellationToken">Token to stop the listening loop</param>
    /// <remarks>
    /// WEBSOCKET MESSAGE RECEIVING PATTERN:
    /// 
    /// ClientWebSocket.ReceiveAsync() reads data in chunks into a buffer.
    /// Messages may be fragmented across multiple receive operations.
    /// 
    /// The receive loop:
    /// 1. Allocate a buffer (e.g., 4KB ArraySegment&lt;byte&gt;)
    /// 2. Call ReceiveAsync() to read a chunk
    /// 3. Check result.EndOfMessage to see if message is complete
    /// 4. If fragmented, accumulate chunks until EndOfMessage is true
    /// 5. Convert complete message bytes to UTF-8 string
    /// 6. Parse JSON and dispatch to message handler
    /// 7. Repeat until cancellation or connection closes
    /// 
    /// MESSAGE HANDLING:
    /// Once a complete JSON message is received, it's parsed to extract the "type" field.
    /// Based on the type, the appropriate event is raised with relevant data.
    /// 
    /// CLEANUP:
    /// When cancelled or the connection closes, the loop exits and the method completes.
    /// The Dispose() method ensures proper cleanup of WebSocket resources.
    /// </remarks>
    private async Task ListenForMessagesAsync(CancellationToken cancellationToken)
    {
        var buffer = new ArraySegment<byte>(new byte[4096]);
        var messageBuilder = new StringBuilder();

        _logger.LogDebug("WebSocket message listening loop started");

        try
        {
            while (_webSocket != null &&
                   _webSocket.State == WebSocketState.Open &&
                   !cancellationToken.IsCancellationRequested)
            {
                // Receive message chunk
                var result = await _webSocket.ReceiveAsync(buffer, cancellationToken);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    // Server initiated close
                    _logger.LogInformation("WebSocket connection closed by server with status {CloseStatus}: {CloseDescription}",
                        result.CloseStatus, result.CloseStatusDescription);
                    OnStatusUpdate?.Invoke("WebSocket connection closed by server");
                    break;
                }

                // Append chunk to message builder
                messageBuilder.Append(Encoding.UTF8.GetString(buffer.Array!, 0, result.Count));

                // Check if this is the end of the message
                if (result.EndOfMessage)
                {
                    // Complete message received, process it
                    var message = messageBuilder.ToString();
                    messageBuilder.Clear();

                    _logger.LogDebug("Received complete WebSocket message ({MessageLength} characters)", message.Length);

                    // Parse and handle the message
                    await HandleWebSocketMessageAsync(message);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal cancellation, no error
            _logger.LogInformation("WebSocket listening stopped due to cancellation");
            OnStatusUpdate?.Invoke("WebSocket listening stopped");
        }
        catch (Exception ex)
        {
            // Unexpected error during listening
            _logger.LogError(ex, "Unexpected error in WebSocket listening loop");
            OnError?.Invoke($"WebSocket error: {ex.Message}");
        }

        _logger.LogDebug("WebSocket message listening loop ended");
    }

    /// <summary>
    /// Parses a WebSocket message and raises appropriate events based on message type.
    /// </summary>
    /// <param name="messageJson">Raw JSON string from WebSocket</param>
    /// <remarks>
    /// COMFYUI WEBSOCKET MESSAGE TYPES:
    /// 
    /// Each message has the structure:
    /// {
    ///   "type": "message_type",
    ///   "data": { ... }
    /// }
    /// 
    /// MESSAGE TYPE DETAILS:
    /// 
    /// 1. execution_start
    ///    - Sent when workflow execution begins
    ///    - data: { "prompt_id": "uuid" }
    ///    - Indicates the workflow has left the queue and started processing
    /// 
    /// 2. executing
    ///    - Sent when a specific node is being executed
    ///    - data: { "node": "3", "prompt_id": "uuid" }
    ///    - The "node" field is the node key (e.g., "3" for KSampler)
    ///    - When "node" is null, it means execution finished for this workflow
    /// 
    /// 3. progress
    ///    - Sent during long-running operations (e.g., sampling steps)
    ///    - data: { "value": 5, "max": 20, "prompt_id": "uuid", "node": "3" }
    ///    - Shows current step (value) out of total steps (max)
    /// 
    /// 4. executed
    ///    - Sent when a node completes and produces output
    ///    - data: { "node": "10", "prompt_id": "uuid", "output": { "images": [...] } }
    ///    - Contains output data like generated image information
    /// 
    /// 5. execution_success
    ///    - Sent when all nodes complete successfully
    ///    - data: { "prompt_id": "uuid", "timestamp": 1234567890 }
    /// 
    /// 6. execution_error
    ///    - Sent when an error occurs during execution
    ///    - data: { "prompt_id": "uuid", "node_id": "3", "exception_message": "...", ... }
    /// 
    /// 7. status
    ///    - Periodic system status updates
    ///    - data: { "status": { "exec_info": { "queue_remaining": 2 } } }
    ///    - Shows queue depth and system state
    /// 
    /// 8. execution_cached
    ///    - Sent when cached results are used instead of re-executing nodes
    ///    - data: { "nodes": ["3", "6"], "prompt_id": "uuid" }
    /// 
    /// EVENT MAPPING:
    /// - execution_start, executing → OnStatusUpdate("Processing...")
    /// - progress → OnProgressUpdate(value, max)
    /// - execution_success → OnStatusUpdate("Complete!")
    /// - execution_error → OnError(message)
    /// 
    /// For demo purposes, we focus on the most important messages for UI feedback.
    /// </remarks>
    private async Task HandleWebSocketMessageAsync(string messageJson)
    {
        _logger.LogInformation("WebSocket message received: {MessageJson}", messageJson);
        try
        {
            // Parse the message JSON
            var message = JsonSerializer.Deserialize<WebSocketMessage>(messageJson, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (message?.Type == null)
            {
                _logger.LogWarning("Received malformed WebSocket message (missing type field)");
                return; // Ignore malformed messages
            }

            _logger.LogDebug("Processing WebSocket message of type: {MessageType}", message.Type);

            // Handle message based on type
            switch (message.Type)
            {
                case "execution_start":
                    // Workflow execution has started
                    var startData = message.Data.Deserialize<ExecutionStartData>();
                    _logger.LogInformation("Workflow execution started with PromptId={PromptId}", startData?.PromptId);
                    OnStatusUpdate?.Invoke($"Execution started (ID: {startData?.PromptId?[..8]})");
                    break;

                case "executing":
                    // A specific node is being executed
                    var execData = message.Data.Deserialize<ExecutingData>();
                    if (execData?.Node != null)
                    {
                        var nodeTitle = GetNodeTitle(execData.Node);
                        _logger.LogDebug("Executing node {NodeId} ({NodeTitle}) for PromptId={PromptId}", execData.Node, nodeTitle, execData.PromptId);
                        OnStatusUpdate?.Invoke($"Processing {nodeTitle}...");
                    }
                    else
                    {
                        // node is null when execution finishes
                        _logger.LogDebug("Execution finishing for PromptId={PromptId}", execData?.PromptId);
                        OnStatusUpdate?.Invoke("Execution finishing...");
                    }
                    break;

                case "progress":
                case "progress_state":
                    // Progress update during long-running operation
                    var progressData = message.Data.Deserialize<ProgressData>();
                    if (progressData != null)
                    {
                        _logger.LogDebug("Progress update: {Value}/{Max} for node {NodeId}",
                            progressData.Value, progressData.Max, progressData.Node);
                        OnProgressUpdate?.Invoke(progressData.Value, progressData.Max);
                        OnStatusUpdate?.Invoke($"Progress: {progressData.Value}/{progressData.Max}");
                    }
                    break;

                case "executed":
                    // Node completed with output
                    var executedData = message.Data.Deserialize<ExecutedData>();
                    if (executedData?.Node != null)
                    {
                        var nodeTitle = GetNodeTitle(executedData.Node);
                        _logger.LogDebug("Node {NodeId} ({NodeTitle}) completed execution", executedData.Node, nodeTitle);
                        OnStatusUpdate?.Invoke($"{nodeTitle} completed");
                    }
                    break;

                case "execution_success":
                    // All nodes completed successfully
                    var successData = message.Data.Deserialize<ExecutionSuccessData>();
                    _logger.LogInformation("Workflow execution completed successfully for PromptId={PromptId}", successData?.PromptId);
                    OnStatusUpdate?.Invoke("✅ Generation complete!");
                    break;

                case "execution_error":
                    // Error occurred during execution
                    var errorData = message.Data.Deserialize<ExecutionErrorData>();
                    var errorNodeTitle = errorData?.NodeId != null ? GetNodeTitle(errorData.NodeId) : "unknown node";
                    var errorMsg = $"Execution error in {errorNodeTitle}: {errorData?.ExceptionMessage}";
                    _logger.LogError("Execution error - PromptId={PromptId}, NodeId={NodeId} ({NodeTitle}), Message={ErrorMessage}",
                        errorData?.PromptId, errorData?.NodeId, errorNodeTitle, errorData?.ExceptionMessage);
                    OnError?.Invoke(errorMsg);
                    OnStatusUpdate?.Invoke($"❌ {errorMsg}");
                    break;

                case "status":
                    // System status update
                    var statusData = message.Data.Deserialize<StatusData>();
                    var queueRemaining = statusData?.Status?.ExecInfo?.QueueRemaining ?? 0;
                    if (queueRemaining > 0)
                    {
                        _logger.LogDebug("ComfyUI queue status: {QueueRemaining} items remaining", queueRemaining);
                        OnStatusUpdate?.Invoke($"Queue: {queueRemaining} items remaining");
                    }
                    break;

                case "execution_cached":
                    // Cached results being used
                    _logger.LogDebug("Using cached results for execution");
                    OnStatusUpdate?.Invoke("Using cached results for some nodes");
                    break;

                default:
                    // Unknown message type, log for debugging but don't raise error
                    _logger.LogWarning("Received unknown WebSocket message type: {MessageType}", message.Type);
                    Console.WriteLine($"Unknown WebSocket message type: {message.Type}");
                    break;
            }
        }
        catch (JsonException ex)
        {
            // Failed to parse message, log but continue listening
            _logger.LogWarning(ex, "Failed to parse WebSocket message JSON");
            Console.WriteLine($"Failed to parse WebSocket message: {ex.Message}");
        }
        catch (Exception ex)
        {
            // Unexpected error during message handling
            _logger.LogError(ex, "Unexpected error handling WebSocket message");
            OnError?.Invoke($"Error handling WebSocket message: {ex.Message}");
        }

        await Task.CompletedTask;
    }

    /// <summary>
    /// Retrieves the execution history for a specific prompt from ComfyUI.
    /// </summary>
    /// <param name="promptId">The prompt_id returned from SubmitPromptAsync</param>
    /// <returns>HistoryResponse containing execution details and output information</returns>
    /// <remarks>
    /// The GET /history/{prompt_id} endpoint returns detailed information about the workflow execution,
    /// including output nodes, generated images, and execution metadata.
    /// 
    /// Response structure:
    /// {
    ///   "{prompt_id}": {
    ///     "prompt": [...],  // Original workflow structure
    ///     "outputs": {
    ///       "10": {  // Output node ID
    ///         "images": [
    ///           {
    ///             "filename": "ComfyUI_00001_.png",
    ///             "subfolder": "",
    ///             "type": "output"
    ///           }
    ///         ]
    ///       }
    ///     },
    ///     "status": {
    ///       "status_str": "success",
    ///       "completed": true,
    ///       "messages": [...]
    ///     }
    ///   }
    /// }
    /// 
    /// Use this method after receiving the execution_success WebSocket message to retrieve
    /// the generated image filenames and metadata.
    /// </remarks>
    public async Task<PromptHistory?> GetHistoryAsync(string promptId)
    {
        _logger.LogInformation("Retrieving execution history for PromptId={PromptId}", promptId);

        try
        {
            OnStatusUpdate?.Invoke($"Retrieving history for prompt {promptId}...");

            // GET /history/{prompt_id}
            _logger.LogDebug("Sending GET request to /history/{PromptId}", promptId);
            var response = await _httpClient.GetAsync($"/history/{promptId}");

            if (!response.IsSuccessStatusCode)
            {
                var error = $"Failed to retrieve history. Status: {response.StatusCode}";
                _logger.LogError("Failed to retrieve history with status {StatusCode} for PromptId={PromptId}",
                    response.StatusCode, promptId);
                OnError?.Invoke(error);
                throw new HttpRequestException(error);
            }

            var json = await response.Content.ReadAsStringAsync();
            _logger.LogDebug("Received history response ({ResponseLength} characters)", json.Length);

            // The response is a dictionary with prompt_id as key
            var historyDict = JsonSerializer.Deserialize<Dictionary<string, PromptHistory>>(json);

            if (historyDict == null || !historyDict.ContainsKey(promptId))
            {
                _logger.LogWarning("History not found in response for PromptId={PromptId}", promptId);
                OnError?.Invoke($"History not found for prompt_id: {promptId}");
                return null;
            }

            _logger.LogInformation("Successfully retrieved history for PromptId={PromptId}", promptId);
            OnStatusUpdate?.Invoke("✅ History retrieved successfully");
            return historyDict[promptId];
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Network error retrieving history for PromptId={PromptId}", promptId);
            OnError?.Invoke($"Network error retrieving history: {ex.Message}");
            throw;
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to parse history response for PromptId={PromptId}", promptId);
            OnError?.Invoke($"Failed to parse history response: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Retrieves the generated image data from ComfyUI's output directory.
    /// </summary>
    /// <param name="filename">The image filename from the history response</param>
    /// <param name="subfolder">Optional subfolder path (usually empty for output images)</param>
    /// <param name="type">Directory type: "output" (default), "input", or "temp"</param>
    /// <returns>Byte array containing the image data (PNG format)</returns>
    /// <remarks>
    /// ComfyUI stores generated images in its output directory and provides access via the /view endpoint.
    /// 
    /// Endpoint: GET /view?filename={filename}&amp;type={type}&amp;subfolder={subfolder}
    /// 
    /// Parameters:
    /// - filename: Image filename from history response (e.g., "ComfyUI_00001_.png")
    /// - type: Directory type, defaults to "output" for generated images
    /// - subfolder: Optional subfolder path, usually empty for workflow outputs
    /// 
    /// The endpoint returns the raw image bytes with appropriate Content-Type header.
    /// Use this method after GetHistoryAsync to download the actual image file.
    /// 
    /// Example usage:
    /// var history = await GetHistoryAsync(promptId);
    /// var imageOutput = history.Outputs["10"].Images[0];  // First image from output node 10
    /// var imageBytes = await GetImageAsync(imageOutput.Filename, imageOutput.Subfolder, imageOutput.Type);
    /// 
    /// The image bytes can then be:
    /// - Converted to base64 for display in HTML: Convert.ToBase64String(imageBytes)
    /// - Saved to disk: File.WriteAllBytes(path, imageBytes)
    /// - Streamed to the client
    /// </remarks>
    public async Task<byte[]> GetImageAsync(string filename, string subfolder = "", string type = "output")
    {
        _logger.LogInformation("Retrieving image: Filename={Filename}, Type={Type}, Subfolder={Subfolder}",
            filename, type, subfolder);

        try
        {
            OnStatusUpdate?.Invoke($"Retrieving image: {filename}...");

            // Construct /view endpoint URL with query parameters
            var query = $"?filename={Uri.EscapeDataString(filename)}&type={Uri.EscapeDataString(type)}";

            if (!string.IsNullOrEmpty(subfolder))
            {
                query += $"&subfolder={Uri.EscapeDataString(subfolder)}";
            }

            _logger.LogDebug("Sending GET request to /view{Query}", query);
            var response = await _httpClient.GetAsync($"/view{query}");

            if (!response.IsSuccessStatusCode)
            {
                var error = $"Failed to retrieve image. Status: {response.StatusCode}";
                _logger.LogError("Failed to retrieve image with status {StatusCode} for Filename={Filename}",
                    response.StatusCode, filename);
                OnError?.Invoke(error);
                throw new HttpRequestException(error);
            }

            var imageBytes = await response.Content.ReadAsByteArrayAsync();

            _logger.LogInformation("Successfully retrieved image: Filename={Filename}, Size={SizeKB} KB",
                filename, imageBytes.Length / 1024);
            OnStatusUpdate?.Invoke($"✅ Image retrieved ({imageBytes.Length / 1024} KB)");
            return imageBytes;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Network error retrieving image: Filename={Filename}", filename);
            OnError?.Invoke($"Network error retrieving image: {ex.Message}");
            throw;
        }
    }

    public void Dispose()
    {
        _logger.LogDebug("Disposing ComfyApiService and cleaning up WebSocket resources");

        // Clean up WebSocket resources
        _webSocketCts?.Cancel();
        _webSocketCts?.Dispose();
        _webSocket?.Dispose();

        _logger.LogInformation("ComfyApiService disposed");
    }
}
